#!/usr/bin/env python3
"""Stage-deduplicated CafeGLSL batch compiler for ALL Slime Rancher 1.2.2 shaders.

Uses Subnautica's proven MRT-enabled CafeGLSL batch probe RPX + glslcompiler_mrt.rpl
inside Cemu, with isolated `slvs_*` / `slps_*` tags so Subnautica's `v2vs_*`/`v2ps_*`
caches are untouched. Validates R600 KCache->CFILE conversion on every compiled stage.
"""
import argparse
import json
import re
import shutil
import subprocess
import sys
import time
import os
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SUB_CEMU_DEBUG = Path(os.environ.get("WIIU_CAFEGLSL_TOOLS_DIR", str(ROOT / "deps/cafeglsl-tools")))
sys.path.insert(0, str(SUB_CEMU_DEBUG))
from wiiu_shader_pipeline import convert_r600_kcache_to_cfile


def stage_complete(directory: Path, tag: str, stage: str) -> bool:
    ext = "vs" if stage == "VS" else "ps"
    bin_p = directory / f"{tag}.{ext}.bin"
    txt_p = directory / f"{tag}.{ext}.txt"
    if not (bin_p.is_file() and bin_p.stat().st_size > 0 and txt_p.is_file()):
        return False
    data = txt_p.read_text(errors="replace")
    if f"{stage}_REG " not in data or "initial_values=" not in data or "loop_vars=" not in data:
        return False
    header = next((l for l in data.splitlines() if l.startswith(f"{stage} size=")), "")
    fields = {k: int(v) for k, v in re.findall(r"(size|blocks|uniforms|initial_values|loop_vars|samplers|attribs)=(\d+)", header)}
    if fields.get("size") != bin_p.stat().st_size:
        return False
    for key, kind in (("blocks", "BLOCK"), ("uniforms", "UNIFORM"), ("initial_values", "INITIAL"), ("loop_vars", "LOOP"), ("samplers", "SAMPLER")):
        if key not in fields or len(re.findall(rf"^{stage}_{kind} \d+ ", data, re.M)) != fields[key]:
            return False
    if stage == "VS" and ("attribs" not in fields or len(re.findall(r"^VS_ATTRIB \d+ ", data, re.M)) != fields["attribs"]):
        return False
    return True


def stop_cemu(proc) -> None:
    if proc.poll() is not None:
        return
    proc.terminate()
    try:
        proc.wait(timeout=6)
    except subprocess.TimeoutExpired:
        proc.kill()
        proc.wait(timeout=5)


def run_cemu_batch(cemu: Path, rpx: Path, sd_root: Path, log_path: Path, rows: list[tuple[str, str, str]], timeout: int):
    summary = sd_root / "batch-summary.tsv"
    summary.write_text("")
    with (sd_root / "batch.tsv").open("w") as f:
        for tag, vs_f, ps_f in rows:
            f.write(f"{tag}\t{vs_f}\t{ps_f}\n")
    if log_path.exists():
        log_path.unlink()
    proc = subprocess.Popen([str(cemu), "-g", str(rpx)], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    deadline = time.monotonic() + timeout
    state = "timeout"
    while time.monotonic() < deadline:
        if log_path.exists():
            txt = log_path.read_text(errors="replace")
            if "CafeGLSL batch complete:" in txt:
                state = "complete"
                break
            if "The title terminated the process by calling coreinit.exit" in txt:
                state = "fatal_exit"
                break
            if "Error: signal " in txt:
                state = "fatal_signal"
                break
        if proc.poll() is not None:
            state = "exited"
            break
        time.sleep(0.15)
    stop_cemu(proc)
    txt = log_path.read_text(errors="replace") if log_path.exists() else ""
    starts = re.findall(r"CafeGLSL START (\S+)", txt)
    done = {
        m.group(1): (m.group(2) == "1", m.group(3) == "1", int(m.group(4)), int(m.group(5)))
        for m in re.finditer(r"CafeGLSL DONE (\S+) ([01]) ([01]) (\d+) (\d+)", txt)
    }
    return state, (starts[-1] if starts else None), done


def sync_stage(sd_res: Path, out_dir: Path, tag: str, stage: str) -> bool:
    ext = "vs" if stage == "VS" else "ps"
    if not stage_complete(sd_res, tag, stage):
        return False
    shutil.copy2(sd_res / f"{tag}.{ext}.bin", out_dir / f"{tag}.{ext}.bin")
    shutil.copy2(sd_res / f"{tag}.{ext}.txt", out_dir / f"{tag}.{ext}.txt")
    return True


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--pp-dir", type=Path, default=ROOT / "aotbuild/shader-port/slime-dx11/pp_glsl")
    ap.add_argument("--out-dir", type=Path, default=ROOT / "aotbuild/shader-port/slime-wiiu")
    ap.add_argument("--rpx", type=Path, default=SUB_CEMU_DEBUG / "cafeglsl_batch_probe/build-make/cafeglsl_probe.rpx")
    ap.add_argument("--sdcard", type=Path, default=Path.home() / "Library/Application Support/Cemu/sdcard")
    ap.add_argument("--cemu", type=Path, default=Path("/Applications/Cemu.app/Contents/MacOS/Cemu"))
    ap.add_argument("--chunk-size", type=int, default=80)
    ap.add_argument("--timeout", type=int, default=90)
    args = ap.parse_args()

    out_stages = args.out_dir / "stages"
    out_stages.mkdir(parents=True, exist_ok=True)
    sd_root = args.sdcard / "subnautica_glsl"
    sd_src = sd_root / "batch_sources"
    sd_res = sd_root / "batch_results"
    sd_src.mkdir(parents=True, exist_ok=True)
    sd_res.mkdir(parents=True, exist_ok=True)
    log_path = Path.home() / "Library/Application Support/Cemu/log.txt"

    vs_files = sorted(args.pp_dir.glob("slvs_*.vert"))
    ps_files = sorted(args.pp_dir.glob("slps_*.frag"))
    print(f"Found {len(vs_files)} unique VS and {len(ps_files)} unique PS in {args.pp_dir}", flush=True)

    queue = []
    reused = 0
    for p in vs_files:
        tag = p.stem
        if stage_complete(out_stages, tag, "VS"):
            reused += 1
            continue
        if sync_stage(sd_res, out_stages, tag, "VS"):
            reused += 1
            continue
        shutil.copy2(p, sd_src / p.name)
        queue.append(("VS", tag, p.name, "-"))

    for p in ps_files:
        tag = p.stem
        if stage_complete(out_stages, tag, "PS"):
            reused += 1
            continue
        if sync_stage(sd_res, out_stages, tag, "PS"):
            reused += 1
            continue
        shutil.copy2(p, sd_src / p.name)
        queue.append(("PS", tag, "-", p.name))

    print(f"Reused: {reused}, Pending to compile via CafeGLSL MRT: {len(queue)}", flush=True)

    compile_fail = {}
    fatal_stages = {}
    compiled_now = 0
    t0 = time.monotonic()
    report_path = args.out_dir / "compile-report.json"

    def write_report():
        vs_ok = sum(1 for p in vs_files if stage_complete(out_stages, p.stem, "VS"))
        ps_ok = sum(1 for p in ps_files if stage_complete(out_stages, p.stem, "PS"))
        rep = {
            "unique_vs": len(vs_files),
            "vs_ok": vs_ok,
            "unique_ps": len(ps_files),
            "ps_ok": ps_ok,
            "compiled_in_this_run": compiled_now,
            "compile_fail_count": len(compile_fail),
            "fatal_stage_count": len(fatal_stages),
            "compile_fail": compile_fail,
            "fatal_stages": fatal_stages,
            "elapsed_sec": round(time.monotonic() - t0, 1),
        }
        report_path.write_text(json.dumps(rep, indent=2) + "\n")
        return rep

    pending = list(queue)
    while pending:
        chunk = pending[: args.chunk_size]
        del pending[: len(chunk)]
        attempts = list(chunk)
        while attempts:
            rows = [(tag, vf, pf) for _, tag, vf, pf in attempts]
            state, last_started, done = run_cemu_batch(args.cemu, args.rpx, sd_root, log_path, rows, args.timeout)
            finished_tags = set()
            for st, tag, vf, pf in attempts:
                if sync_stage(sd_res, out_stages, tag, st):
                    finished_tags.add(tag)
                    compiled_now += 1
                elif tag in done:
                    ok_flag = done[tag][0] if st == "VS" else done[tag][1]
                    if not ok_flag:
                        compile_fail[tag] = "compile_error"
                        finished_tags.add(tag)

            remaining = [item for item in attempts if item[1] not in finished_tags]
            if state == "complete":
                for st, tag, _, _ in remaining:
                    compile_fail[tag] = "no_output_on_complete"
                attempts = []
            else:
                suspect = None
                if last_started and any(x[1] == last_started for x in remaining):
                    suspect = next(x for x in remaining if x[1] == last_started)
                elif remaining:
                    suspect = remaining[0]
                if suspect is not None:
                    if len(attempts) > 1:
                        s_st, s_tag, s_vf, s_pf = suspect
                        s_state, _, s_done = run_cemu_batch(args.cemu, args.rpx, sd_root, log_path, [(s_tag, s_vf, s_pf)], 20)
                        if sync_stage(sd_res, out_stages, s_tag, s_st):
                            compiled_now += 1
                        elif s_tag in s_done:
                            compile_fail[s_tag] = "compile_error_solo"
                        else:
                            fatal_stages[s_tag] = s_state
                    else:
                        fatal_stages[suspect[1]] = state
                    remaining = [x for x in remaining if x[1] != suspect[1]]
                attempts = remaining

        rep = write_report()
        print(
            f"[{rep['elapsed_sec']:6.1f}s] VS={rep['vs_ok']}/{rep['unique_vs']} PS={rep['ps_ok']}/{rep['unique_ps']} "
            f"fail={rep['compile_fail_count']} fatal={rep['fatal_stage_count']} left={len(pending)}",
            flush=True,
        )

    # Validate R600 KCache->CFILE across all compiled stages
    r600_ok = 0
    r600_err = []
    for p in sorted(out_stages.glob("*.bin")):
        try:
            convert_r600_kcache_to_cfile(p.read_bytes())
            r600_ok += 1
        except Exception as e:
            r600_err.append((p.name, str(e)))
    rep = write_report()
    rep["r600_cfile_verified"] = r600_ok
    rep["r600_cfile_errors"] = r600_err[:20]
    report_path.write_text(json.dumps(rep, indent=2) + "\n")
    print(f"DONE! {json.dumps({k: v for k, v in rep.items() if k not in ('compile_fail', 'fatal_stages')}, indent=2)}", flush=True)


if __name__ == "__main__":
    main()
