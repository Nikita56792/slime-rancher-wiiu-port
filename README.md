# slime-rancher-wiiu-port

Clean-room porting wrapper, native PowerPC/Espresso Core 2 SIMD RPL plugin, and Unity 2017.1 → 5.6.5p4 asset, shader, PVS, and GCADPCM toolchain for running **Slime Rancher v1.2.2** on retail **Nintendo Wii U** hardware.

- **Gameplay Video:** [Slime Rancher Wii U port (YouTube)](https://www.youtube.com/watch?v=jZNtVjceTlU)

---

## Gameplay Video

[![Slime Rancher Wii U port](https://img.youtube.com/vi/jZNtVjceTlU/maxresdefault.jpg)](https://www.youtube.com/watch?v=jZNtVjceTlU)

Watch on YouTube: [https://www.youtube.com/watch?v=jZNtVjceTlU](https://www.youtube.com/watch?v=jZNtVjceTlU)

---

## 1. Scope & Legal Boundary

This repository contains **only** original clean-room source code, build/conversion scripts, a custom GLSL CAS shader, and engineering documentation:

- **Included**:
  - `tools/native-plugins/`: C/PowerPC source for `slime_wiiu.rpl` (Core 2 Paired Singles SIMD spatial culler, native 4-bone spring solver, zero-stall hardware profiler).
  - `tools/slime-compat/`: Mono.Cecil IL rewriter (`RewriteSlimeWiiU.cs`) and runtime compatibility/optimization wrapper (`SlimeWiiUHelper.cs`).
  - `tools/*.py`, `tools/*.c`, `tools/*.cpp`, `tools/*.sh`: offline asset, mesh, collider, PVS, shader, GCADPCM audio, RPX binary patch, Full-AOT orchestration, and WUP packaging/verification scripts.
  - `shaders/amdcas/luma_cas.frag`: single-pass luma-only 5-tap AMD FidelityFX CAS fragment shader targeting Wii U Latte (TeraScale 2).
  - `docs/`: technical reference documentation (Russian/English).
- **Not included (must be supplied by the user)**:
  - **No Slime Rancher game code, managed DLLs, or game assets** — requires the user's own legal PC copy of **Slime Rancher v1.2.2** (`Unity 2017.1.3f1`, `SlimeRancher_Data/`).
  - **No Nintendo SDK binaries, no Wii U Unity `Unity-master.rpx`, no BCL/Unity `.rpl` modules** — requires an unpacked retail Unity `5.6.5p4` (`cafe_master_WiiU`) donor title.
  - **No Wii U encryption keys** — WUP packaging reads the Wii U Common Key at packaging time from the user's own console `otp.bin` (`[0xE0:0xF0]`) without logging or storing it.
  - **No prebuilt WUP packages or saves**.

Target environment: retail Nintendo Wii U running homebrew CFW with signature patches enabled (Aroma `01_sigpatches.rpx`, Tiramisu, or Mocha).

---

## 2. Architecture Overview

### Target Hardware Constraints (Stock Retail Wii U)

| Subsystem | Specification | Port Budget / Mapping |
|---|---|---|
| CPU (IBM Espresso) | 3× PowerPC 750CL @ 1.24 GHz, in-order, 2-way superscalar, Paired Singles SIMD | Core 1 (2 MB L2): Unity Main / Mono AOT / PhysX; Core 2 (512 KB L2): `AxTunnel` (prio 1) + `SlimeSpatialC2` SIMD worker (prio 20); Core 0 (512 KB L2): GX2 worker + Cafe OS + optional ring logger (prio 28) |
| GPU (AMD Latte) | 550 MHz TeraScale 2 (320 VLIW5 ALUs, 16 TMUs, 8 ROPs) | Target ≤ 280–350 draw calls/frame, Early-Z/Hi-Z enabled (`KILL_ENABLE=0`), zero `GrabPass` |
| MEM1 (eDRAM) | 32 MB on-die | TV/DRC color + depth + Hi-Z + single reusable DRS RenderTarget (`0 MB` at 720p, `4.5–5.7 MB` at 576p/648p) |
| MEM2 (DDR3) | 1 GB app pool (~849 MB usable under Aroma), 12.8 GB/s shared bus | `cos.xml max_codesize = 0x09400000` (148 MB; covers 134.84 MB RPX + 13 RPLs), `Rsv ≈ 535–555 MB` |
| Audio DSP (AX) | Dedicated 120 MHz DSP | 100% `GCADPCM` hardware voices (`FMOD_HARDWARE`), near-0% CPU audio load |

### Porting Layers

1. **Managed Compatibility & Full-AOT (`Unity 2017.1.3f1 → 5.6.5p4`)**:
   - `RewriteSlimeWiiU.cs` rewrites all four game assemblies (`Assembly-CSharp.dll`, `Assembly-CSharp-firstpass.dll`, `Assembly-UnityScript.dll`, `Logger.dll`) via Mono.Cecil: maps missing 2017.1 APIs (`InvalidDataException → IOException`, `UnityEngine.Analytics` stub, `ScreenCapture` no-op), strips PC-only plugins (Steam, Discord, GifRecorder, `System.Web.Services`/`MantisConnect`, native/XInput managers), redirects `/$SAVE` `File.Copy`/`File.Move` to `FileStream` copies plus explicit `SaveCommand.FlushQuota()`, and devirtualizes generic virtual/interface calls to avoid PPC IMT traps.
   - `build_slime_aot.py` expands `mscorlib_dll.rpl` to `4096` specific / `4096` rgctx / `4096` imt trampolines, stamps MVIDs/versions/public-key tokens across the 8 BCL/Unity modules (`patch_dll_identity.py`, `build_stub.py`), and compiles **50,719 / 50,719 methods (100%)** in Full-AOT PPC GHS ABI.
   - `SlimeWiiUHelper.cs` is compiled and cloned into `Assembly-CSharp.dll` under strict Mono AOT v67 constraints (no `try/catch/finally/foreach/using/lock`, no direct cross-helper calls). It provides `WiiUInControlDevice` (GamePad + Pro Controller), software `vp_Utility.LockCursor`, `WiiUInputFieldGate` (prevents spurious SWKBD popups), `WiiUFastTween` (zero-GC replacement for `iTween`), `WiiUFastLocalization` (single-pass `O(N)` replacement for regex parsing), scalar `RubberBoneEffect`, adaptive `30–40 Hz` physics (`Time.maximumDeltaTime = 0.035f`), zero-`FindObjectsOfType` spatial cullers, VSync-safe cold-boot splash presentation (`v46`), and safe 4-stage world-load / pause-only Boehm GC management (`+410–680 KB/s → +123 KB/s` allocation rate, preserving full MEM2 margin across reloads).

2. **Native C/PowerPC Core 2 SIMD Plugin (`slime_wiiu.rpl`, 39 exports)**:
   - Built with devkitPPC (`-mcpu=750 -meabi -mhard-float -O2 -Wa,-m750cl`) and `wut`.
   - `SlimeSpatialC2` runs on Core 2 (priority 20) over pinned `GCHandle` arrays (`WiiU_SpatialSetBulk` / `WiiU_SpatialPollAll`, 1 bulk P/Invoke per tick), computing distance/frustum/hysteresis masks for up to 512 actors using Espresso Paired Singles inline assembly (`psq_l`, `ps_sub`, `ps_mul`, `ps_madd`, `ps_sum0` with `"b"` base-register constraints to avoid `r0` DSI faults), `frsqrte` + 2 Newton-Raphson steps (`ppc_rsqrtf`), and `dcbt` 32-byte cache-line prefetch.
   - `WiiU_RubberBoneStep4` moves 4-bone slime spring-damper math to native hard-float PowerPC C.
   - Hardware `OSGetSystemTime()` phase profiler (`F / U1 / U2 / R / W`, GC deltas, PVS stats) and lock-free Core 0 ring-buffer SD logger (`SlimeLogWriter`). Building with `--no-log` (`-DWIIU_NO_LOG`) strips all `FS*` and `OSReport` imports while keeping all 39 exports intact for retail builds.

3. **Offline World Geometry, VBO, and Dual-Volume WPVS v2**:
   - `merge_static_meshes.py` merges `level3` static terrain, rocks, Desert/Oasis, `Recolorizer`, `GrassLOD`, `RuinArchLOD`, per-upgrade and per-time-window meshes, reducing **24,434 submeshes → 2,686 batches** (`-21,748` draw calls; `MainMenu` `342 → 63`). Step 7 pruning deletes **70,436** orphaned `GameObject`/`MeshFilter`/`MeshRenderer` records.
   - Static meshes in `level3` and 779 prefab meshes in `sharedassets2`/`sharedassets3` are compressed to 4-byte-aligned `Float16` attributes and reordered with Tom Forsyth vertex-cache optimization. `PlayerSettings.gpuSkinning` is forced `False` to eliminate GX2 StreamOut MEM2 flushes (`-27%` render passes, `-28.6%` barriers).
   - `optimize_level3_world.py` primitivizes convex prop colliders (`SphereCollider`/`BoxCollider`, leaving concave terrain/cliffs untouched), assigns visual-only layers for native `Camera.layerCullDistances`, and bakes **Dual-Volume WPVS v2** (`StreamingAssets/wiiu_pvs.bin`, `4,029 KB`, **12,742 cells**: Main World `80×14×81` + Glass Desert `19×11×49`, covering `2,455 / 2,455` batches, culling `>32%` of batches at ~0.001 ms/frame).

4. **GX2 Shaders, Early-Z, and Single-RT Luma AMD CAS (`720p → 576p`)**:
   - `extract_slime_shaders.py` + `dxbc_rdef.py` + `hlslcc_cli.cpp` + `compile_slime_wiiu_shaders.py` translate and compile **3,786 GX2 CAFE shaders** (`2,821` PS + `965` VS, `0` R600 errors).
   - Automated Latte optimization passes unroll all ShaderForge `while(true)` fBM loops (47 PS + 19 VS), cut `SR/Paintlight/Triplanar Topper` from `25–31 → 5–12` TEX fetches with distance fades, restore hardware Early-Z/Hi-Z (`KILL_ENABLE = 0`) by removing dead `discard` instructions, remove `gl_FrontFacing` (unsupported on r600/Latte), synthesize orthonormal tangents for batched decal surfaces, and eliminate all `GrabPass` calls.
   - `shaders/amdcas/luma_cas.frag` implements a single-pass luma-only 5-tap AMD FidelityFX CAS upscaler (~11 VLIW5 bundles) driven by `WiiUAMDCAS` and a dedicated Display 0 onscreen blitter (`WiiUCasPresentBlit`) with a single MEM1 RenderTarget across 3 DRS tiers: native `1280×720` (0 MB RT, CAS bypassed) → `1152×648` (`CAS 0.70`) → `1024×576` floor (`CAS 0.78`).

5. **AX DSP Hardware Audio (`583/583` GCADPCM) & RPX Audio Patch**:
   - `gcadpcm_enc.c` and `convert_slime_audio.py` transcode all **583 / 583** `AudioClip` assets into native 4-bit `GCADPCM` inside FSB5 (`mode = 6`, `chunk = 7`, 2-byte stereo interleave, `m_CompressionFormat = 8`, `m_LoadType = 0`, streaming threshold `128 KB`, 432 short 3D SFX downmixed to 24 kHz mono).
   - `patch_slime_rpx.py` applies a 1-instruction binary patch to `Unity-master.rpx` (`0x0465D2AC: 41820008 → 60000000` `nop` in `FMOD::ChannelWiiU::updateMix`) so hardware AX voices mix to both TV and Wii U GamePad DRC simultaneously, and refreshes `SHT_RPL_CRCS`.

6. **Independent Wii U GamePad `MapUI` (DRC Display 1)**:
   - Console `Unity-master.rpx` keeps `IsDRCBufferDisabled = 0` so `cafe::InitRenderTargetsDRC()` initializes Display 1.
   - When GamePad map mode is enabled, `MapUI` is isolated on layer `30`, rendered on demand (`3 Hz` idle / `15 Hz` during touch + 0.6 s inertia) into a native `854×480` RT and blitted to Display 1 via `WiiUDrcBlit`, with dual-space touchscreen zoom/pan controls and `InControl.MouseBindingSource` gated while active so touchscreen taps never leak into TV aiming or vacpack controls.

---

## 3. Repository Layout

```text
.
├── README.md
├── .gitignore
├── build_stub.py                           # Wii U Mono AOT RPL section parser/rebuilder & SHT_RPL_CRCS refresher
├── patch_dll_identity.py                   # .NET PE MVID, Assembly version, and null/ECMA public key stamper
├── shaders/
│   └── amdcas/
│       └── luma_cas.frag                   # Single-pass luma-only 5-tap AMD FidelityFX CAS shader for Latte
├── docs/
│   ├── WIIU_PORT_PROBLEMS_SOLUTIONS_AND_OPTIMIZATIONS.md  # Full problem/solution/optimization catalog (RU)
│   ├── BUILD_UNIVERSAL_WUP_GUIDE.md                       # Universal WUP build & SD deploy manual (RU)
│   ├── WIIU_OPTIMIZATION_GUIDE.md                         # Hardware optimization reference for Wii U Unity ports (RU)
│   ├── CEMU_TO_REAL_WIIU_PERFORMANCE_METHODOLOGY.md       # Cemu-to-retail-Wii-U calibration methodology (RU)
│   └── aot-format-spec.md                                 # Reverse-engineered Mono AOT v67 Wii U RPL binary layout (EN)
└── tools/
    ├── native-plugins/
    │   ├── slime_wiiu.c                    # Core 2 Paired Singles SIMD culler, RubberBoneStep4, profiler, ring logger
    │   ├── exports.def                     # 39 exported RPL symbols
    │   └── build_slime_rpl.sh              # devkitPPC + wut + elf2rpl build script (supports --no-log)
    ├── slime-compat/
    │   ├── RewriteSlimeWiiU.cs             # Mono.Cecil IL rewriter (2017.1 -> 5.6.5p4, Cafe OS, devirtualizer)
    │   ├── SlimeWiiUHelper.cs              # Runtime wrapper (InControl, DRS/CAS, DRC MapUI, cullers, Zero-GC)
    │   └── build.sh                        # Builds RewriteSlimeWiiU.exe + SlimeWiiUHelper.dll and rewrites game DLLs
    ├── build_slime_aot.py                  # Full-AOT PPC build & 8 BCL/Unity RPL restamping orchestrator
    ├── build_slime_title.py                # Assembles title/ (code/, content/Data/, Managed/, meta/)
    ├── compile_slime_wiiu_shaders.py       # Batch GLSL -> Wii U GX2 CAFE binary compiler driver
    ├── convert_slime_assets.py             # Unity 2017.1.3f1 -> 5.6.5p4 (targetPlatform=36) asset/texture/shader converter
    ├── convert_slime_audio.py              # 583/583 AudioClip -> FSB5 GCADPCM hardware AX DSP converter
    ├── dxbc_rdef.py                        # DXBC RDEF constant-buffer & resource binding parser
    ├── extract_slime_shaders.py            # DX11 shader extractor, HLSLcc bridge & Latte R600 optimizer
    ├── gcadpcm_enc.c                       # Clean-room 4-bit Nintendo GCADPCM encoder (FSB5 mode=6)
    ├── hlslcc_cli.cpp                      # CLI frontend for upstream Unity-Technologies/HLSLcc
    ├── ima_adpcm_enc.c                     # Clean-room IMA-ADPCM fallback encoder
    ├── merge_static_meshes.py              # Static batcher (24,434 -> 2,686), Float16/Forsyth VBO, Step 7 Prune
    ├── optimize_level3_world.py            # Convex collider simplifier, layer culling, Dual-Volume WPVS v2 baker
    ├── pack_slime_wiiu_console.py          # Universal WUP packer + independent AES/TMD/H0-H3/FST verifier
    ├── patch_slime_rpx.py                  # Unity-master.rpx patcher (AX DRC audio; optional Cemu BucketPruner)
    ├── test_slime_cemu.sh                  # Automated Cemu boot/telemetry harness (supports SIM_WIIU=1)
    └── wiiu_perf_model.py                  # Calibrated Cemu-to-retail-Wii-U FPS/frame-phase predictor
```

---

## 4. Step-by-Step Porting Pipeline

### Prerequisites

- **User-supplied inputs** (configure via environment variables or place under `deps/`):
  - `SLIME_PC_DATA`: path to your legal PC **Slime Rancher v1.2.2** `SlimeRancher_Data/` directory.
  - `WIIU_DONOR_DIR`: path to an unpacked retail Unity `5.6.5p4` (`cafe_master_WiiU`) donor title (`code/Unity-master.rpx`, `code/*_dll.rpl`, `content/Data/Managed/*`, `meta/`).
  - `WIIU_MONO_TOOLCHAIN_DIR`: Mono 2.6/5.6 cross-AOT PPC GHS ABI compiler + `mono-pack/package.py` + Docker image `subnautica-mono-debug`.
  - `WIIU_CAFEGLSL_TOOLS_DIR`: CafeGLSL batch compiler harness (`cafeglsl_probe.rpx` + Cafe binary blob packer).
  - `NUSPACKER_JAR`: path to `NUSPacker.jar` (Java 11+).
  - `WIIU_PACKAGING_TEMPLATES_DIR`: `app.xml` / `cos.xml` / `meta.xml` XML templates.
  - `otp.bin`: 1024-byte Wii U console OTP dump (used only locally during step 7 to read the global retail Common Key at `0xE0..0xF0`).
- **Host toolchain**:
  - Python 3.11+ venv (`.venv`) with `UnityPy`, `lz4`, `Pillow`, `dnfile`, `cryptography`, `numpy`.
  - Mono (`mcs`, `mono`, `Mono.Cecil.dll`).
  - devkitPro (`devkitPPC`, `wut`, `elf2rpl`, `rplexportgen`, `readrpl`) in `/opt/devkitpro`.
  - C/C++ host compiler (`clang`/`gcc`), `cmake`, and `ffmpeg` (for WAV decoding prior to `gcadpcm_enc`).

```bash
export SLIME_PC_DATA="/path/to/SlimeRancher_Data"
export WIIU_DONOR_DIR="/path/to/unity565-wiiu-donor"
export WIIU_MONO_TOOLCHAIN_DIR="/path/to/mono-toolchain"
export WIIU_CAFEGLSL_TOOLS_DIR="/path/to/cafeglsl-tools"
export NUSPACKER_JAR="/path/to/NUSPacker.jar"
export WIIU_PACKAGING_TEMPLATES_DIR="/path/to/wiiu-packaging"
```

### Step 1 — Build Host Encoders & HLSLcc CLI

```bash
# Clean-room GCADPCM encoder
cc -O3 -std=c11 tools/gcadpcm_enc.c -lm -o tools/gcadpcm_enc

# Build HLSLcc CLI against upstream Unity-Technologies/HLSLcc (commit 3ea1fcd)
git clone --depth 1 https://github.com/Unity-Technologies/HLSLcc.git tools/HLSLcc
cmake -S tools/HLSLcc -B tools/hlslcc_build -DCMAKE_BUILD_TYPE=Release
cmake --build tools/hlslcc_build -j
c++ -O2 -std=c++11 -Itools/HLSLcc/include tools/hlslcc_cli.cpp \
  tools/hlslcc_build/libhlslcc.a -o tools/hlslcc_build/hlslcc_cli
```

### Step 2 — Patch `Unity-master.rpx` (Console vs Cemu)

```bash
# 1. Retail Wii U RPX: stock PhysX SqAABBTree BVH O(log N), DRC buffer ON, AX DSP TV+DRC audio patch
python3 tools/patch_slime_rpx.py \
  --out aotbuild/native-plugins/Unity-master.rpx

# 2. Optional Cemu-only RPX: BucketPruner workaround for Cemu 2.6 PPC recompiler bug (NEVER ship to console)
python3 tools/patch_slime_rpx.py \
  --cemu-bucket-pruner \
  --out aotbuild/native-plugins/Unity-master-cemu.rpx
```

Do **not** pass `--drc-disable` if you want GamePad `MapUI` enabled, and never deploy the `--cemu-bucket-pruner` RPX onto a real Wii U (linear scanning 26,050 colliders slows PhysX by ~10× on Espresso).

### Step 3 — Transcode Audio to Hardware GCADPCM

```bash
.venv/bin/python tools/convert_slime_audio.py --codec gcadpcm
```

### Step 4 — Extract/Compile GX2 Shaders, Convert Assets, Batch World & Bake WPVS v2

```bash
# Copy custom Luma AMD CAS source into shader staging if rebuilding CAS blob
mkdir -p aotbuild/shader-port/amdcas
cp shaders/amdcas/luma_cas.frag aotbuild/shader-port/amdcas/

# Extract DX11 shaders, optimize GLSL for Latte R600, compile 3,786 GX2 CAFE shader blobs
.venv/bin/python tools/extract_slime_shaders.py
.venv/bin/python tools/compile_slime_wiiu_shaders.py

# Convert Unity 2017.1.3f1 assets -> Unity 5.6.5p4 (targetPlatform=36) with straight-alpha mipmaps
.venv/bin/python tools/convert_slime_assets.py

# Static mesh batching (24,434 -> 2,686), Float16 VBO + Tom Forsyth, Step 7 Prune
.venv/bin/python tools/merge_static_meshes.py

# Convex collider primitivization, layer distance culling, Dual-Volume WPVS v2 (wiiu_pvs.bin)
.venv/bin/python tools/optimize_level3_world.py
```

### Step 5 — Build Native Plugin `slime_wiiu_nolog.rpl`

```bash
bash tools/native-plugins/build_slime_rpl.sh --no-log

# Verify zero FS*/OSReport imports and all 39 exports
/opt/devkitpro/tools/bin/readrpl -i aotbuild/native-plugins/slime_wiiu_nolog.rpl
```

For profiling/telemetry builds that write `/vol/external01/slime_wiiu.log` via the Core 0 ring buffer, run `bash tools/native-plugins/build_slime_rpl.sh` without `--no-log`.

### Step 6 — IL Rewrite, Full-AOT Compilation & Title Assembly

```bash
# Rewrite 4 game DLLs, stamp 8 BCL/Unity DLLs+RPLs, Full-AOT compile 50,719 methods
.venv/bin/python tools/build_slime_aot.py

# Assemble title/ (code/ + content/Data/ + Managed/ + app.xml/cos.xml/meta/)
.venv/bin/python tools/build_slime_title.py --max-codesize-hex 09400000
```

### Step 7 — Universal WUP Packaging, Crypto Verification & Deployment

```bash
cp aotbuild/native-plugins/slime_wiiu_nolog.rpl title/code/slime_wiiu.rpl

python3 tools/pack_slime_wiiu_console.py \
  --otp /path/to/otp.bin \
  --exclude-seed-save \
  --stage-dir out/wiiu-console-stage-nolog \
  --nus-out out/SlimeRancher_WiiU_NoLog
```

`pack_slime_wiiu_console.py` enforces a non-personalized ticket (`console_id = 0`, `eshop_acct = 0`, `common_key_idx = 0`), region-free `meta.xml` (`FFFFFFFF`, `drc_use = 1`), and independently decrypts `title.tik` + every `.app` content using `otp.bin[0xE0:0xF0]` to verify TMD SHA-256, H0/H1/H2/H3 hash trees, decrypted FST, and byte-for-byte payload equality (`CRYPTO-VERIFIED PASS!`).

When copying to a FAT32 SD card on macOS for **WUP Installer GX2** or **NUSspli**, strip `._*` AppleDouble files (`dot_clean -m` + `find ... -name '._*' -delete`) and verify SHA-256 checksums across all files before unmounting.

For performance validation from Cemu logs without hardware guesswork:

```bash
python3 tools/wiiu_perf_model.py boot-logs/your-run.txt
```

---

## 5. Measured Hardware Results & Honest Trade-offs

### Retail Wii U Hardware Telemetry (`v42 NoLog`, Stock 550 MHz GPU, 849 MB MEM2)

| Metric | Measured Result |
|---|---|
| `MainMenu` (native `1280×720`) | `30.0 FPS` (`~12.5 ms` work) |
| Ranch (heavy late-game save, Day 87–91) | `29.5–30.1 FPS` (including GamePad `MapUI` active) |
| Moss Blanket / Dry Reef / Glass Desert | `28–30 FPS` (`30.00 FPS` VSync cap, `vSyncCount = 2`) |
| Frame spikes during traversal | `33–55 ms` (zero `FindObjectsOfType` stalls) |
| Boehm GC allocation rate (late-game save) | `+123 KB/s` (down from `+410–680 KB/s`) |
| Shader / FMOD / C# runtime errors | `0 / 0 / 0` |
| Installed WUP size | `~902.4 MB` (`23` `.app` contents, max chunk `857.1 MB` < 4 GB FAT32 limit) |

### Visual & Simulation Trade-offs

To fit a Unity 2017 PC 3D sandbox inside a 1.24 GHz in-order PowerPC CPU, 550 MHz TeraScale 2 GPU, 32 MB MEM1, and 849 MB MEM2 without frame-pacing collapse or OOM:

- **Disabled GPU features**: real-time shadows (`Shadows = NONE`), `SSAOPro`, `Bloom` / `SENaturalBloomAndDirtyLens`, `CameraMotionBlur`, `Antialiasing` / MSAA, HDR, `GrabPass` refraction/blur, `AnisotropicFiltering`, and per-pixel dynamic point-light passes (`pixelLightCount = 0`).
- **Dynamic resolution**: drops from `1280×720` to `1152×648` or `1024×576` (reconstructed via 5-tap luma CAS) when frame work exceeds `26.5 ms`.
- **Simulation & culling**: adaptive `30–40 Hz` physics (`30 Hz` floor, `maxDeltaTime = 0.035s` to prevent 2-tick physics spirals); distant slime/chicken animators and `RubberBoneEffect` sleep past `16–20 m` or behind the camera while physics/AI stay active; world `Canvas`, `ParticleSystem`, and point lights cull at `22–24 m`; `RegionLoader` wake/load bounds are tightened (`WakeSize = 34×48×34`); on late-game saves (`>3,500` actors), distant wild actors outside ranch plots and `>120 m` from the player are skipped on load and respawn normally when entering their biome.

### Why `.wuhb` Is Not Possible

An Aroma `.wuhb` bundle (`wuhbtool`) packages a single homebrew `.rpx` plus a `wut` ROMFS image and cannot load this port:

1. Unity 5.6.5p4 Wii U (`Unity-master.rpx`) dynamically loads **13 separate `.rpl` modules** (`12` Mono Full-AOT `*_dll.rpl` modules + `slime_wiiu.rpl`) from `title/code/` with a combined uncompressed text+load footprint of **134.84 MB**, which requires a title `cos.xml` declaring `max_codesize = 0x09400000` (148 MB).
2. The engine mounts assets from standard Cafe OS `/vol/content/Data` and commits saves via Cafe OS `/$SAVE` quota APIs (`SaveCommand.FlushQuota`), which require an installed title ID (`0005000021000002`) rather than a transient `.wuhb` homebrew mount.

Installing the locally built WUP package via **WUP Installer GX2** or **NUSspli** (with CFW sigpatches) is therefore required.

---

## 6. Recent Runtime Updates (`v45–v46`)

### `v46` — Cold-Boot NaN Deadlock Fix & VSync Splash Presentation
- **`CompanyLogoScene` NaN hang fix (`SlimeWiiUHelper.cs`)**: `SpeedupCompanyLogo()` now sets `splashFadeInWaitTime = 0.01f` instead of `0.0f` and resets `_standaloneStartVSyncFrames = 0`. Setting `0.0f` caused `CompanyLogoScene.Update()` State 5 (`Time.deltaTime / splashFadeInWaitTime`) to evaluate `0.0f / 0.0f = NaN` on real Wii U whenever `vSyncCount = 0` produced a zero-delta frame, permanently stalling the boot sequence.
- **3-frame VSync title splash presentation (`SlimeWiiUHelper.cs`, `RewriteSlimeWiiU.cs`)**: Added `WaitStandaloneStartSplashFrame()`, hooked at `StandaloneStartScreen.Update()` entry, to present 3 VSync-paced frames (`vSyncCount = 1`, `targetFrameRate = 60`) so GX2 reliably scans out the "Slime Rancher" title logo to TV & GamePad before synchronous `FastSyncLoadMainMenu("MainMenu")` begins.

### `v45` — 2nd-Save MEM2 Safety, Onscreen TV CAS & Native 854×480 GamePad Map
- **Safe 4-stage async world load & MEM2 reclamation (`SlimeWiiUHelper.cs`)**: Destroyed `MainMenu` roots one frame before `GC.Collect()` + `Resources.UnloadUnusedAssets()`, delayed post-quit unload by 3 frames, unloaded deferred world SFX on quit/load (warming them after `worldGenerated` settles), and removed the artificial Boehm heap pre-expansion slab to preserve MEM2 margin across reloads and new saves.
- **Dedicated Display 0 onscreen CAS blitter (`SlimeWiiUHelper.cs`, `RewriteSlimeWiiU.cs`)**: Moved CAS upscaling out of `FPSCamera.OnPostRender()` (`Graphics.SetRenderTarget(null)`) into a dedicated TV-only camera (`WiiUCasPresentBlit`), preventing Display 0/Display 1 render-target collisions when GamePad Map mode is active.
- **Native `854×480` GamePad `MapUI` & touch zoom/pan (`SlimeWiiUHelper.cs`)**: Switched `_drcMapRt` to native `854×480` without mutating `_drcMapCam` inside `OnPostRender`, and added dual-space touchscreen hit-testing (`UpdateDrcMapButtons`) for `+` / `-` zoom and directional pan buttons.

---

## Parhelio Links & Support

- **Website:** [parhelio.ru](https://parhelio.ru) (RU/CIS) · [global.parhelio.ru](https://global.parhelio.ru) (Global)
- **Gameplay Video:** [YouTube — Slime Rancher Wii U port](https://www.youtube.com/watch?v=jZNtVjceTlU)
- **Documentation:** [Slime Rancher on Wii U (RU)](https://parhelio.ru/docs/games/slime-rancher/) · [EN](https://parhelio.ru/docs/en/games/slime-rancher/)
- **Parhelio Launcher (All-in-One BYOA):** [parhelio.ru/#launcher](https://parhelio.ru/#launcher) · [GitHub](https://github.com/Nikita56792/parhelio-launcher)
- **Standalone Wii U Builder (GUI & CLI):** [Nikita56792/parhelio-builders](https://github.com/Nikita56792/parhelio-builders)
- **Support / Donate:** [Boosty](https://boosty.to/parhelios/donate) · [ЮMoney](https://yoomoney.ru/to/4100119696403242)
- **Contact:** [help@parhelio.ru](mailto:help@parhelio.ru)

Independent project, not affiliated with Nintendo or original rights holders.

---

## License

Released under the **MIT License** — see [LICENSE](LICENSE).

This software is provided **"AS IS"**, without warranty of any kind, express or implied. In no event shall the authors or copyright holders be liable for any claim, damages, or other liability arising from its use.
