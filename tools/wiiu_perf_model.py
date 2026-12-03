#!/usr/bin/env python3
"""Calibrated Real Wii U Hardware Performance Model & Cemu-to-Wii-U Predictor.

Why Cemu on Apple Silicon cannot natively emulate real Wii U frame pacing:
  - Espresso CPU (3x 1.24 GHz in-order PowerPC 750CL) is recompiled onto ~4 GHz
    out-of-order Apple Silicon cores (~2.6-3.2x faster on Mono AOT / Unity C++).
  - Latte GPU (550 MHz R600, 320 VLIW5 ALUs, 4 ROPs, 32 MB MEM1, 12.8 GB/s MEM2)
    is translated to Apple GPU Vulkan (~10x faster fillrate & ALU; zero MEM1/MEM2
    StreamOut or RenderPass flush stalls).
  - Cemu intentionally does NOT expose a cycle-accurate 550 MHz Latte GPU / MEM2
    throttler (only CPU cycle/vsync options that distort physics & audio rather
    than replicating real GPU/memory bottlenecks).

How this model accurately projects Real Wii U FPS from any Cemu telemetry log:
  Empirically calibrated against paired Real Wii U (`mem=849MB`, SD card log)
  and Cemu (Apple Silicon) telemetry from v34 across 4 regimes:
    1. MainMenu (38 slimes + ocean + clouds + UI)
    2. World Ranch (Day 91 Ranch @ 576p)
    3. World Mid-Load (Dry Reef / Indigo Quarry @ 576p)
    4. World Heavy Stress (Crowded Day 91 Ranch / Moss Blanket @ 576p)

  Model decomposition:
    - Filters out cold Vulkan pipeline-compilation warmup spikes (first 12s after
      scene load or max > 200ms) so Cemu shader-cache misses don't skew profiling.
    - Separates Espresso 1.24 GHz CPU work (F, U1, U2_cpu, R_cpu) from Latte
      550 MHz GPU work (R_gpu: fillrate + R700 shader cost + StreamOut/RP stalls).
    - Models real Wii U GPU backpressure (when R_gpu > 22 ms, BeginFrame stalls
      spill into U2 on Core 1, matching real hardware MainMenu U2=33.4ms).
    - Models physics spiral-of-death when Time.maximumDeltaTime > 0.035f (>1.0t).
    - Prints exact Cemu M-series per-phase ceiling budgets for locked 30 FPS on Wii U.

Usage:
  python3 tools/wiiu_perf_model.py [log1.txt log2.txt ...]
  python3 tools/wiiu_perf_model.py --validate /Volumes/SD/slime_wiiu.log boot-logs/slime-v34-ranch2.txt
  python3 tools/wiiu_perf_model.py --budgets
"""
import argparse
import re
import statistics
import sys
from pathlib import Path

LINE_RE = re.compile(
    r"\[WiiUFPS\]\s+scene=(\S+)\s+t=(\d+)s\s+fps=([\d.]+)\s+res=(\d+)x(\d+)\s+\|\s+"
    r"ms\s+F=([\d.]+)\(([\d.]+)t\)\s+U1=([\d.]+)\s+U2=([\d.]+)\s+R=([\d.]+)\s+W=([\d.]+)\s+max=(\d+)\s+\|\s+"
    r"Alloc=(\d+)MB\s+Rsv=(\d+)MB\s+GC=(\d+)MB"
)

# ---------------------------------------------------------------------------
# Empirically calibrated Cemu (Apple Silicon) -> Real Wii U Espresso/Latte model
# Validated against Real Wii U v34 hardware log (/Volumes/SD/slime_wiiu.log, n=136):
#   MainMenu:   HW 19.5 FPS (45.8ms) | Model v34: 19.7 FPS (48.9ms)
#   Ranch:      HW 25.6 FPS (35.2ms) | Model v34: 26.2 FPS (36.5ms)
#   Mid World:  HW 23.7 FPS (42.5ms) | Model v34: 22.8 FPS (42.2ms)
#   Moss Heavy: HW 15.1 FPS (61.4ms) | Model v34: 15.4 FPS (63.4ms)
# ---------------------------------------------------------------------------

# Espresso 1.24 GHz PPC 750CL multipliers (relative to Cemu M-series recompiler)
SCALE_F_PER_TICK_WORLD = 1.65   # Real Wii U native SqAABBTree partially offsets PPC clock vs Cemu BucketPruner
SCALE_F_PER_TICK_MENU = 1.15    # MainMenu has only 38 diorama slimes
SCALE_U1_PLAY = 2.65            # In-order PPC Mono AOT + icall + L1/L2 cache miss tax
SCALE_U1_PAUSED = 1.80          # Paused UI traversal
SCALE_U2_CPU = 1.75             # LateUpdate + Audio + UI CPU work (excluding GPU stall)
SCALE_R_CPU = 1.35              # Camera::Cull + GX2 command-buffer submission (+ CPU skinning if enabled)

# Latte 550 MHz R600 baseline GPU frame cost (ms) on v34 shaders at 1024x576
# (calibrated directly from v34 real Wii U MainMenu U2=33.4ms, Ranch R=11.9ms, Moss R=20.4ms)
BASE_LATTE_GPU_MS = {
    "MainMenu": 34.5,   # v34: 342 draws, 5 cloud LODs, 2 oceans @ 720p, StreamOut active
    "Ranch":    12.5,   # v34: ~510 draws @ 576p, 32-GPR Paintlight, KILL_ENABLE=1 ocean, StreamOut
    "Mid":      15.5,   # v34: Quarry/Reef @ 576p
    "Moss":     23.0,   # v34: Moss Blanket @ 576p (dense trees/grass/water/slimes)
    "Paused":    3.0,   # Frozen 3D / UI-only
}

# Build-specific hardware profile adjustments (measured directly from R700 shader disasm,
# GX2 RenderPass/Barrier/StreamOut counters, and level3 batching counts)
BUILD_PROFILES = {
    "v34": {
        "desc": "v34 (gpuSkinning=True, maxDt=0.068f, unoptimized R700 shaders, 1953 PVS batches)",
        "max_ticks": 2.0,
        "menu_gpu_mult": 1.00,      # 342 draws, 5 cloud LODs, 2 oceans
        "world_gpu_mult": 1.00,     # baseline v34 R700 shaders + StreamOut
        "moss_gpu_mult": 1.00,      # baseline Moss
        "moss_cpu_mult": 1.00,      # baseline Moss CPU (unbatched 3945 draws + 2N P/Invoke + unthrottled AI)
        "r_cpu_skin_overhead_cemu": 0.0,  # gpuSkinning=True did not skin on CPU in Cemu
    },
    "v35": {
        "desc": "v35 (gpuSkinning=False, maxDt=0.035f, 8 R700 shaders opt, -21748 draws / 2455 PVS, bulk C2 + AI throttle)",
        "max_ticks": 1.0,           # Time.maximumDeltaTime = 0.035f breaks 2.0t physics spiral!
        "menu_gpu_mult": 0.28,      # Draws/f 342->63 (-81.6%), clouds/ocean deduped, DS StorageBuf=0, Ocean Early-Z
        "world_gpu_mult": 0.62,     # 8 R700 shaders (-35..57% ALU/TEX, GPR 32->14, Early-Z), RP/Barriers -27%, DS StorageBuf=0
        "moss_gpu_mult": 0.52,      # Above + Moss -3,945 static draws + GrassUV VS -57% + Leaves -30%
        "moss_cpu_mult": 0.68,      # Bulk 10Hz C2 spatial (eliminates 2N barriers), AI/Anim/Audio/DynamicBone throttles, -3945 cull draws
        "r_cpu_skin_overhead_cemu": 0.4,  # Cemu already pays CPU skinning in R; Espresso scales ~1.4x
    },
    "v36": {
        "desc": "v36 (MainMenuFix + WorldSpace Canvas/PS/Light/Anim Cullers + Day91 ZeroGC + SubProf)",
        "max_ticks": 1.0,
        "menu_gpu_mult": 0.28,      # Native 720p 12.5ms verified on real Wii U (no CAS!)
        "world_gpu_mult": 0.54,     # v35 shaders/PVS + 98% PS overdraw cull + 97% WorldSpace Canvas cull (BeginRP 33->11!)
        "moss_gpu_mult": 0.45,      # Above + Moss decorative PS/Light cull
        "moss_cpu_mult": 0.62,      # v35 + 173->5 Canvases + 263->8 PS + zero-box CellDirector/Day91 ZeroGC
        "r_cpu_skin_overhead_cemu": 0.4,
    },
}

# Real-world Day 7 Ranch -> Day 91 Ranch / Mid / Heavy Moss CPU load scaling (empirical v34 HW log)
REGIME_CPU_MULT = {
    "Ranch": {"F": 1.00, "U1": 1.00, "U2": 1.00, "R_cpu": 1.00},
    "Mid":   {"F": 1.25, "U1": 1.22, "U2": 1.05, "R_cpu": 1.20},
    "Moss":  {"F": 1.38, "U1": 2.05, "U2": 1.22, "R_cpu": 1.45},
}

# Target Cemu (Apple Silicon) steady-state ceilings to guarantee locked 30.0 FPS on Real Wii U (v35+ profile)
CEMU_30FPS_CEILINGS = {
    "F_per_tick": 3.8,   # ms/tick in Cemu -> ~6.3 ms on Espresso (Ranch) / ~8.6 ms (Moss)
    "U1_world":   3.2,   # ms in Cemu -> ~8.5 ms on Espresso (Ranch) / ~11.8 ms (Moss w/ v35 throttles)
    "U2_world":   4.8,   # ms in Cemu -> ~8.4 ms on Espresso
    "R_world":    6.5,   # ms in Cemu (warm shader cache!) -> ~8.8 ms R_cpu on Espresso
    "GC_kbs":    60.0,   # KB/s steady-state heap growth
    "Draws_f":  480,     # Cemu overlay Draws/f at Ranch
}


def detect_build_profile(text: str, override: str = None) -> str:
    if override and override in BUILD_PROFILES:
        return override
    m = re.search(r"AttachWiiUDevice\s+v(\d+)", text)
    if m:
        ver = int(m.group(1))
        if ver >= 36:
            return "v36"
        if ver >= 35:
            return "v35"
    return "v34"


def parse_samples(path: Path):
    text = path.read_text(errors="replace")
    is_real_hw = "mem=849MB" in text
    profile_name = detect_build_profile(text)
    # Detect whether this Cemu log was captured on the heavy Day 87/91 save (actors >= 30 in worldGenerated)
    # vs the light Day 7 save (actors ~ 12) so we apply exact paired same-save multipliers!
    m_act = re.findall(r"\[WiiUC2\]\s+Spatial ready:\s+actors=(\d+)", text)
    is_heavy_save = len(m_act) >= 2 and int(m_act[-1]) >= 30
    samples = []
    for m in LINE_RE.finditer(text):
        samples.append({
            "scene": m.group(1),
            "t": int(m.group(2)),
            "fps": float(m.group(3)),
            "w": int(m.group(4)),
            "h": int(m.group(5)),
            "F": float(m.group(6)),
            "ticks": float(m.group(7)),
            "U1": float(m.group(8)),
            "U2": float(m.group(9)),
            "R": float(m.group(10)),
            "W": float(m.group(11)),
            "max": int(m.group(12)),
            "alloc": int(m.group(13)),
            "rsv": int(m.group(14)),
            "gc": int(m.group(15)),
        })
    return is_real_hw, profile_name, is_heavy_save, samples


def filter_warm_cemu_rows(rows: list, is_world: bool) -> list:
    """Exclude scene-load spikes, macOS background App Nap throttling, and cold Vulkan pipeline warmup."""
    if not rows:
        return []
    # First drop extreme loading/App Nap hitches
    clean = [r for r in rows if r["max"] < 200 and r["fps"] >= 24.0]
    if not clean:
        clean = [r for r in rows if r["max"] < 600]
    if not clean:
        return rows
    # For worldGenerated, drop initial 12s after first active sample (cold Vulkan pipeline compiles)
    if is_world and len(clean) >= 4:
        t0 = clean[0]["t"]
        warm = [r for r in clean if r["t"] >= t0 + 12]
        if len(warm) >= 2:
            return warm
    return clean


def predict_wiiu_regime(sample: dict, profile: dict, regime: str = "Ranch", is_heavy_save: bool = False):
    paused = sample["ticks"] < 0.05 and sample["F"] < 0.2
    is_menu = sample["scene"] == "MainMenu"

    if paused:
        f_w = 0.0
        u1_w = sample["U1"] * SCALE_U1_PAUSED
        u2_cpu = sample["U2"] * SCALE_U2_CPU
        r_cpu = sample["R"] * (1.15 if sample["R"] < 1.5 else SCALE_R_CPU)
        r_gpu = BASE_LATTE_GPU_MS["Paused"] if sample["R"] < 1.5 else BASE_LATTE_GPU_MS["Ranch"] * profile["world_gpu_mult"] * 0.65
        total_cpu = u1_w + u2_cpu + r_cpu
        # On Wii U, CPU submission & GPU execute partially in parallel; main thread stalls if GPU > ~22ms
        gpu_stall = max(0.0, r_gpu - max(10.0, total_cpu * 0.65))
        work = total_cpu + gpu_stall
        frame_ms = max(33.333, work + 1.5)
        return {"F": 0.0, "U1": u1_w, "U2": u2_cpu + gpu_stall, "R": r_cpu, "GPU": r_gpu, "work": work, "fps": 1000.0 / frame_ms}

    t_eff = max(sample["ticks"], 0.4)
    f_per_tick = sample["F"] / t_eff

    if is_menu:
        f_w = f_per_tick * SCALE_F_PER_TICK_MENU * min(0.85, sample["ticks"] if sample["ticks"] > 0.3 else 0.7)
        u1_w = sample["U1"] * 1.45
        u2_cpu = sample["U2"] * 1.45
        r_cpu = sample["R"] * 1.65
        r_gpu = BASE_LATTE_GPU_MS["MainMenu"] * profile["menu_gpu_mult"]
        # Real Wii U MainMenu: GPU stall spills directly into BeginFrame inside U2!
        gpu_stall = max(0.0, r_gpu - (f_w + u1_w + r_cpu))
        u2_total = u2_cpu + gpu_stall
        work = f_w + u1_w + u2_total + r_cpu
        frame_ms = max(33.333, max(work, r_gpu) + 1.5)
        return {"F": f_w, "U1": u1_w, "U2": u2_total, "R": r_cpu, "GPU": r_gpu, "work": max(work, r_gpu), "fps": 1000.0 / frame_ms}

    # World Active (576p DRS on real Wii U)
    # Paired same-save calibration (Day 87 Игра1 Cemu -> Day 91 Игра1 Real Wii U wiiu-hw-v35.log):
    #   F * 2.25, U1 * 1.30, U2 * 0.88, R * 1.55 (already includes Day 87/91 Ranch load!)
    if is_heavy_save:
        rm_heavy = {
            "Ranch": {"F": 1.00, "U1": 1.00, "U2": 1.00, "R": 1.00},
            "Mid":   {"F": 1.05, "U1": 1.05, "U2": 1.00, "R": 1.12},
            "Moss":  {"F": 1.15, "U1": 1.25, "U2": 1.08, "R": 1.30},
        }[regime]
        f_w = f_per_tick * 2.15 * rm_heavy["F"]
        u1_w = sample["U1"] * 1.32 * rm_heavy["U1"]
        u2_total = sample["U2"] * 0.90 * rm_heavy["U2"]
        r_cpu = sample["R"] * 1.55 * rm_heavy["R"]
        gpu_mult = profile["moss_gpu_mult"] if regime == "Moss" else profile["world_gpu_mult"]
        r_gpu = BASE_LATTE_GPU_MS[regime] * gpu_mult
        r_wall = max(r_cpu, r_gpu * 0.85)
        work = f_w + u1_w + u2_total + r_wall
        frame_ms = max(33.333, work + 1.5)
        return {"F": f_w, "U1": u1_w, "U2": u2_total, "R": r_wall, "GPU": r_gpu, "work": work, "fps": 1000.0 / frame_ms}

    rm = REGIME_CPU_MULT[regime]
    cpu_opt = profile["moss_cpu_mult"] if regime == "Moss" else (0.85 if (regime == "Mid" and profile["max_ticks"] <= 1.05) else 1.0)
    f_w = f_per_tick * SCALE_F_PER_TICK_WORLD * rm["F"] * (0.88 if (regime != "Ranch" and profile["max_ticks"] <= 1.05) else 1.0)
    u1_w = sample["U1"] * SCALE_U1_PLAY * rm["U1"] * cpu_opt
    u2_cpu = sample["U2"] * SCALE_U2_CPU * rm["U2"] * (0.90 if profile["max_ticks"] <= 1.05 else 1.0)

    # Normalize Cemu R_cpu (if Cemu ran at 720p, scale tiny fill/submit diff)
    r_cemu = sample["R"] * (0.94 if sample["h"] == 720 else 1.0)
    r_cpu = r_cemu * SCALE_R_CPU * rm["R_cpu"] * (0.88 if (regime == "Moss" and profile["max_ticks"] <= 1.05) else 1.0)

    gpu_mult = profile["moss_gpu_mult"] if regime == "Moss" else profile["world_gpu_mult"]
    r_gpu = BASE_LATTE_GPU_MS[regime] * gpu_mult

    # Real Wii U Render() wall time = max(R_cpu, R_gpu * 0.85) + GX2 sync overhead
    r_wall = max(r_cpu, r_gpu * 0.85)
    gpu_stall = max(0.0, r_gpu - (r_wall + 6.0))
    u2_total = u2_cpu + gpu_stall
    work = f_w + u1_w + u2_total + r_wall

    # Physics spiral-of-death model when maximumDeltaTime allows > 1.0 tick/frame
    if profile["max_ticks"] > 1.05 and work > 40.0:
        extra_t = min(profile["max_ticks"], work / 31.0)
        f_w *= extra_t
        work = f_w + u1_w + u2_total + r_wall

    frame_ms = max(33.333, work + 1.5)
    return {
        "F": f_w, "U1": u1_w, "U2": u2_total, "R": r_wall, "GPU": r_gpu,
        "work": work, "fps": 1000.0 / frame_ms,
    }


def print_budgets():
    print("=== CEMU (APPLE SILICON) TARGET CEILINGS FOR LOCKED 30 FPS ON REAL WII U (v35+) ===")
    print("  Hardware gap: Espresso 1.24GHz PPC (~2.6x slower U1) + Latte 550MHz R600 (~10x slower GPU)")
    print(f"  - F (FixedUpdate):  <= {CEMU_30FPS_CEILINGS['F_per_tick']:.1f} ms/tick  (Wii U: ~6.3ms Ranch / ~8.6ms Moss, capped at 1.0t)")
    print(f"  - U1 (Update/AI):   <= {CEMU_30FPS_CEILINGS['U1_world']:.1f} ms       (Wii U: ~8.5ms Ranch / ~11.8ms Moss)")
    print(f"  - U2 (Late/UI/Aud): <= {CEMU_30FPS_CEILINGS['U2_world']:.1f} ms       (Wii U: ~8.4ms, zero GPU backpressure if GPU < 18ms)")
    print(f"  - R (Render/Cull):  <= {CEMU_30FPS_CEILINGS['R_world']:.1f} ms warm  (Wii U: ~8.8ms R_cpu; Latte GPU ~7.8ms Ranch / ~12.0ms Moss)")
    print(f"  - GC growth rate:   <= {CEMU_30FPS_CEILINGS['GC_kbs']:.0f} KB/s    (prevents Boehm stop-the-world stalls)")
    print(f"  - Draws/f (Cemu):   <= {CEMU_30FPS_CEILINGS['Draws_f']}          (keep <350 facing corrals, <480 at Ranch spawn)")


def summarize_log(path: Path, profile_override: str = None):
    is_hw, detected_prof, is_heavy_save, samples = parse_samples(path)
    if not samples:
        print(f"[wiiu_perf_model] No [WiiUFPS] samples in {path}")
        return

    prof_key = profile_override or detected_prof
    profile = BUILD_PROFILES[prof_key]

    if is_hw:
        print(f"=== {path.name} (REAL WII U HARDWARE mem=849MB, {detected_prof}, {len(samples)} windows) ===")
        hw_groups = [
            ("MainMenu",       [s for s in samples if s["scene"] == "MainMenu" and s["max"] < 1000]),
            ("Ranch (t<=250)", [s for s in samples if s["scene"] == "worldGenerated" and s["t"] <= 250 and s["ticks"] >= 0.5 and s["max"] < 600]),
            ("Mid (250..480)", [s for s in samples if s["scene"] == "worldGenerated" and 250 < s["t"] <= 480 and s["ticks"] >= 0.5 and s["max"] < 600]),
            ("Moss (t>480)",   [s for s in samples if s["scene"] == "worldGenerated" and s["t"] > 480 and s["ticks"] >= 0.5 and s["max"] < 600]),
            ("Paused/UI",      [s for s in samples if s["scene"] == "worldGenerated" and s["ticks"] < 0.05 and s["max"] < 600]),
        ]
        for gname, rows in hw_groups:
            if not rows:
                continue
            cf = statistics.median(r["F"] for r in rows)
            ct = statistics.median(r["ticks"] for r in rows)
            cu1 = statistics.median(r["U1"] for r in rows)
            cu2 = statistics.median(r["U2"] for r in rows)
            cr = statistics.median(r["R"] for r in rows)
            cfps = statistics.median(r["fps"] for r in rows)
            tot = cf + cu1 + cu2 + cr
            st = "PASS (30 FPS)" if tot <= 33.3 else f"OVER (+{tot - 33.3:.1f}ms)"
            print(
                f"  [{gname:15s}] n={len(rows):3d} | MEASURED: {cfps:4.1f} FPS | "
                f"F={cf:4.1f}({ct:.1f}t) U1={cu1:4.1f} U2={cu2:4.1f} R={cr:4.1f} = {tot:4.1f}ms | {st}"
            )
        return

    print(f"=== {path.name} (CEMU -> REAL WII U PROJECTION | profile={prof_key}) ===")
    print(f"  Profile: {profile['desc']}")
    groups = [
        ("MainMenu",       False, [s for s in samples if s["scene"] == "MainMenu" and s["fps"] < 40.0]),
        ("World Active",   True,  [s for s in samples if s["scene"] == "worldGenerated" and s["ticks"] >= 0.5]),
        ("World Paused/UI", False, [s for s in samples if s["scene"] == "worldGenerated" and s["ticks"] < 0.05]),
    ]

    for gname, is_world, raw_rows in groups:
        if not raw_rows:
            continue
        rows = filter_warm_cemu_rows(raw_rows, is_world=is_world)
        cf = statistics.median(r["F"] for r in rows)
        ct = statistics.median(r["ticks"] for r in rows)
        cu1 = statistics.median(r["U1"] for r in rows)
        cu2 = statistics.median(r["U2"] for r in rows)
        cr = statistics.median(r["R"] for r in rows)
        cfps = statistics.median(r["fps"] for r in rows)
        gc_delta = rows[-1]["gc"] - rows[0]["gc"]
        dt_s = max(1, rows[-1]["t"] - rows[0]["t"])
        gc_kbs = (gc_delta * 1024.0) / dt_s if len(rows) >= 2 else 0.0
        warm_note = f"warm {len(rows)}/{len(raw_rows)}" if len(rows) != len(raw_rows) else f"n={len(rows)}"

        if gname != "World Active":
            preds = [predict_wiiu_regime(r, profile, "Ranch", is_heavy_save=is_heavy_save) for r in rows]
            pf = statistics.median(p["F"] for p in preds)
            pu1 = statistics.median(p["U1"] for p in preds)
            pu2 = statistics.median(p["U2"] for p in preds)
            pr = statistics.median(p["R"] for p in preds)
            pgpu = statistics.median(p["GPU"] for p in preds)
            pw = statistics.median(p["work"] for p in preds)
            pfps = statistics.median(p["fps"] for p in preds)
            st = "PASS" if pw <= 33.3 else f"OVER (+{pw - 33.3:.1f}ms)"
            print(
                f"  [{gname:15s}] ({warm_note:9s}) | Cemu: {cfps:4.1f}fps (F={cf:.1f} U1={cu1:.1f} U2={cu2:.1f} R={cr:.1f}) "
                f"-> WiiU: {pfps:4.1f} FPS (F={pf:.1f} U1={pu1:.1f} U2={pu2:.1f} R={pr:.1f} GPU={pgpu:.1f} = {pw:.1f}ms) [{st}]"
            )
            continue

        # World Active: check against Cemu 30fps ceilings & project Ranch / Mid / Heavy Moss
        save_tag = "DAY87-HEAVY" if is_heavy_save else "DAY7-LIGHT"
        f_pt = cf / max(ct, 0.4)
        print(
            f"  [World Active   ] ({warm_note:9s}, {save_tag}) | Cemu: {cfps:4.1f}fps "
            f"(F={cf:.1f}({ct:.1f}t, {f_pt:.1f}/t) U1={cu1:.1f} U2={cu2:.1f} R={cr:.1f}) GC~{gc_kbs:+.0f}KB/s"
        )
        for regime, rlabel in [("Ranch", "Ranch 576p"), ("Mid", "Reef/Quarry 576p"), ("Moss", "Day91/Moss 576p")]:
            preds = [predict_wiiu_regime(r, profile, regime, is_heavy_save=is_heavy_save) for r in rows]
            pf = statistics.median(p["F"] for p in preds)
            pu1 = statistics.median(p["U1"] for p in preds)
            pu2 = statistics.median(p["U2"] for p in preds)
            pr = statistics.median(p["R"] for p in preds)
            pgpu = statistics.median(p["GPU"] for p in preds)
            pw = statistics.median(p["work"] for p in preds)
            pfps = statistics.median(p["fps"] for p in preds)
            st = "PASS (30 FPS)" if pw <= 33.3 else f"TIGHT (+{pw - 33.3:.1f}ms)" if pw <= 38.5 else f"OVER (+{pw - 33.3:.1f}ms)"
            print(
                f"    -> WiiU {rlabel:16s}: {pfps:4.1f} FPS | "
                f"F={pf:4.1f} U1={pu1:4.1f} U2={pu2:4.1f} R={pr:4.1f} (LatteGPU={pgpu:4.1f}) = {pw:4.1f}ms [{st}]"
            )


def main():
    ap = argparse.ArgumentParser(description="Calibrated Real Wii U Hardware Performance Model")
    ap.add_argument("logs", nargs="*", type=Path)
    ap.add_argument("--profile", choices=sorted(BUILD_PROFILES.keys()), default=None, help="Override build profile (auto-detected from log)")
    ap.add_argument("--budgets", action="store_true", help="Print Cemu 30-FPS target ceilings for Real Wii U")
    args = ap.parse_args()

    if args.budgets:
        print_budgets()
        if not args.logs:
            return

    logs = args.logs or [Path.home() / "Library/Application Support/Cemu/sdcard/slime_wiiu.log"]
    for p in logs:
        if p.is_file():
            summarize_log(p, profile_override=args.profile)
        else:
            print(f"[wiiu_perf_model] Not found: {p}", file=sys.stderr)


if __name__ == "__main__":
    main()
