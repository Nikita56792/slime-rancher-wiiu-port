#!/usr/bin/env python3
"""Build complete Wii U Managed DLLs + BCL RPLs + 100% Full-AOT Game RPLs for Slime Rancher 1.2.2.

Steps:
  1. Run tools/slime-compat/build.sh to produce Wii U-patched game DLLs:
       Assembly-CSharp.dll, Assembly-CSharp-firstpass.dll, Assembly-UnityScript.dll, Logger.dll
  2. Prepare exact Wii U Managed folder (aotbuild/managed-shipped/):
       - 5 Cuphead BCL DLLs (mscorlib, System, System.Core, System.Xml, Mono.Security)
         stamped with Slime Rancher 1.2.2 MVIDs, versions, and public-key tokens
       - 3 Cuphead Unity DLLs (UnityEngine, UnityEngine.UI, UnityEngine.Networking) as-is
       - 4 patched Slime Rancher game DLLs
  3. Prepare Wii U BCL/Unity RPLs (aotbuild/rpls/):
       - Expand Cuphead mscorlib_dll.rpl to 4096 trampolines of each type
       - Copy Cuphead BCL5 + Unity3 RPLs and restamp GUIDs/tokens/versions to Slime Rancher 1.2.2
  4. Full-AOT compile all 4 Slime Rancher game DLLs via Docker `subnautica-mono-debug`
     + `subnautica-wiiu-sprint/aotbuild/mono89/ghs-abi-build/mono-cross89` (GHS ABI, BE Int64, VTable+40)
  5. Package all 4 .s files into Wii U *_dll.rpl via `subnautica-wiiu-sprint/tools/mono-pack/package.py`
"""
import os
import re
import shutil
import struct
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SUB = Path(os.environ.get("WIIU_MONO_TOOLCHAIN_DIR", str(ROOT / "deps/mono-toolchain")))
CUP = Path(os.environ.get("WIIU_DONOR_DIR", str(ROOT / "deps/unity565-wiiu-donor")))
SLIME_MGD = Path(os.environ.get("SLIME_PC_DATA", str(ROOT / "deps/SlimeRancher_Data"))) / "Managed"
VENV_PY = ROOT / ".venv/bin/python"

sys.path.insert(0, str(ROOT))
from build_stub import parse_rpl, rebuild  # noqa: E402

# Slime Rancher 1.2.2 exact MVIDs (verified by dnfile audit)
SLIME_MVIDS = {
    "mscorlib": "2D51870E-9FEA-4649-8399-7EE538059CC1",
    "System": "59F51C63-90B0-4F34-9A45-DB292A8AF8E3",
    "System.Core": "C39821BF-487A-44DD-A981-21D6C75C8DE3",
    "System.Xml": "7ED30E8D-F654-4EE7-BFE6-45479F19056C",
    "Mono.Security": "DF4F2705-87D2-4F10-9095-C46D2B28F5E5",
    "Assembly-CSharp": "90AFA105-7511-4B87-AB5F-CAED38CC3435",
    "Assembly-CSharp-firstpass": "9BC0691C-9798-4829-9816-573280F6F28B",
    "Assembly-UnityScript": "10F14FCA-5FA4-4549-A41B-9974AAC2772E",
    "Logger": "78764C3D-5BE7-43E2-98D9-2DA27C663653",
}

CUP_MVIDS = {
    "mscorlib": "A1ACDC86-02F1-4BC0-9C46-2D86A312DC52",
    "System": "E8C0D388-7291-4F77-9157-93E227E77FDF",
    "System.Core": "1CC34F9E-EEC9-47E2-B3BA-9655F3FA003B",
    "System.Xml": "EBFCC52E-16A7-4AF7-90E7-D8BC969806C6",
    "Mono.Security": "E46060F7-569D-4008-92D4-4DC730C49BB1",
}

GUID_MAP = {CUP_MVIDS[k]: SLIME_MVIDS[k] for k in CUP_MVIDS}

VERSIONS = {
    "mscorlib": (2, 0, 0, 0),
    "System": (2, 0, 0, 0),
    "System.Core": (3, 5, 0, 0),
    "System.Xml": (2, 0, 0, 0),
    "Mono.Security": (2, 0, 0, 0),
    "UnityEngine": (0, 0, 0, 0),
    "UnityEngine.UI": (1, 0, 0, 0),
    "UnityEngine.Networking": (1, 0, 0, 0),
    "Assembly-CSharp": (0, 0, 0, 0),
    "Assembly-CSharp-firstpass": (0, 0, 0, 0),
    "Assembly-UnityScript": (0, 0, 0, 0),
    "Logger": (1, 0, 0, 0),
}

BCL5 = ["mscorlib", "System", "System.Core", "System.Xml", "Mono.Security"]
UNITY3 = ["UnityEngine", "UnityEngine.UI", "UnityEngine.Networking"]
GAME4 = ["Logger", "Assembly-UnityScript", "Assembly-CSharp-firstpass", "Assembly-CSharp"]

TOKEN_OLD = b"7cec85d7bea7798e"
TOKEN_NEW = b"b77a5c561934e089"


def mvid_raw(guid: str) -> bytes:
    p = guid.split("-")
    return struct.pack("<IHH", int(p[0], 16), int(p[1], 16), int(p[2], 16)) + bytes.fromhex(p[3] + p[4])


def rpl_name(asm: str) -> str:
    return asm.replace(".", "_") + "_dll.rpl"


def restamp_rpl(path: Path, guid_map: dict, tokens: bool, versions: dict):
    data = path.read_bytes()
    ehdr, secs = parse_rpl(data)
    changed = False
    for s in secs:
        if not s["content"]:
            continue
        c = s["content"]
        for old, new in guid_map.items():
            if old.encode() in c:
                c = c.replace(old.encode(), new.encode())
                changed = True
        if tokens and TOKEN_OLD in c:
            c = c.replace(TOKEN_OLD, TOKEN_NEW)
            changed = True
        s["content"] = c
    if not changed:
        return
    di = next((i for i, s in enumerate(secs) if s["hdr"][3] == 0x10000000), None)
    if di is not None:
        d = bytearray(secs[di]["content"])
        m = re.search(
            rb"([A-Za-z0-9._-]{1,64})\x00([0-9A-F]{8}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{12})\x00",
            bytes(d),
        )
        if m:
            di_off = m.start(1) - 4
            count, = struct.unpack(">I", bytes(d[di_off : di_off + 4]))
            if 1 <= count <= 32:
                cur = di_off + 4
                for _ in range(count):
                    def read_str(cur):
                        end = bytes(d).index(b"\0", cur)
                        return bytes(d[cur:end]), end + 1
                    nm, cur = read_str(cur)
                    _gd, cur = read_str(cur)
                    _tk, cur = read_str(cur)
                    _ex, cur = read_str(cur)
                    tail = ((cur - 1) + 8) & ~7
                    name = nm.decode()
                    old = struct.unpack(">5I", bytes(d[tail : tail + 20]))
                    if name in versions:
                        maj, mn, bd, rv = versions[name]
                        new = (old[0], maj, mn, bd, rv)
                        if new != old:
                            struct.pack_into(">5I", d, tail, *new)
                    cur = tail + 20
                secs[di]["content"] = bytes(d)
    path.write_bytes(rebuild(ehdr, secs))


def main():
    aot_ver = sys.argv[1] if len(sys.argv) > 1 else "v1"
    patch_dir = ROOT / f"aotbuild/managed-raw-{aot_ver}"
    shipped_mgd = ROOT / f"aotbuild/managed-shipped-{aot_ver}"
    rpl_out = ROOT / f"aotbuild/rpls-{aot_ver}"
    s_out = ROOT / f"aotbuild/mono89-{aot_ver}"

    for d in (shipped_mgd, rpl_out, s_out):
        if d.exists():
            shutil.rmtree(d)
        d.mkdir(parents=True)

    # 1. Patch all 4 game DLLs with RewriteSlimeWiiU.cs
    print(f"=== [1/5] Patching Slime Rancher game DLLs ({aot_ver}) ===", flush=True)
    subprocess.run(["bash", str(ROOT / "tools/slime-compat/build.sh"), str(patch_dir)], check=True)

    # 2. Assemble shipped Managed directory (stamped Cuphead BCL5 + Cuphead Unity3 + patched Game4)
    print("=== [2/5] Assembling Wii U shipped Managed DLLs ===", flush=True)
    cup_mgd = CUP / "content/Data/Managed"
    for asm in BCL5:
        out_dll = shipped_mgd / f"{asm}.dll"
        cmd = [
            str(VENV_PY),
            str(ROOT / "patch_dll_identity.py"),
            str(cup_mgd / f"{asm}.dll"),
            str(out_dll),
            "--mvid", mvid_raw(SLIME_MVIDS[asm]).hex(),
            "--version", ".".join(map(str, VERSIONS[asm])),
        ]
        if asm != "Mono.Security":
            cmd.append("--null-key")
        subprocess.run(cmd, check=True, capture_output=True)
        print(f"  stamped {asm}.dll -> {SLIME_MVIDS[asm]}", flush=True)

    for asm in UNITY3:
        shutil.copy2(cup_mgd / f"{asm}.dll", shipped_mgd / f"{asm}.dll")
        print(f"  copied Cuphead {asm}.dll", flush=True)

    for asm in GAME4:
        shutil.copy2(patch_dir / f"{asm}.dll", shipped_mgd / f"{asm}.dll")
        print(f"  copied patched {asm}.dll", flush=True)

    # 3. Prepare expanded & restamped BCL5 + Unity3 RPLs
    print("=== [3/5] Preparing Wii U BCL5 + Unity3 RPLs (4096 trampolines) ===", flush=True)
    subprocess.run([
        str(VENV_PY),
        str(SUB / "tools/mono-pack/expand_mscorlib_trampolines.py"),
        str(CUP / "code/mscorlib_dll.rpl"),
        str(rpl_out / "mscorlib_dll.rpl"),
    ], check=True)
    for asm in BCL5 + UNITY3:
        if asm != "mscorlib":
            shutil.copy2(CUP / "code" / rpl_name(asm), rpl_out / rpl_name(asm))
    for asm in BCL5 + UNITY3:
        restamp_rpl(rpl_out / rpl_name(asm), GUID_MAP, tokens=True, versions=VERSIONS)
    print(f"  restamped {len(BCL5) + len(UNITY3)} BCL/Unity RPLs", flush=True)

    # 4. Full-AOT compile all 4 game DLLs using Subnautica's GHS-ABI mono-cross89 in Docker
    print("=== [4/5] Full-AOT compiling all 4 game DLLs (PPC GHS ABI) ===", flush=True)
    env = os.environ.copy()
    env["PATH"] = "/opt/homebrew/bin:/usr/local/bin:/Applications/Docker.app/Contents/Resources/bin:" + env.get("PATH", "")
    cross_dir = SUB / "aotbuild/mono89"
    for asm in GAME4:
        dll_name = f"{asm}.dll"
        work_dll = s_out / dll_name
        shutil.copy2(shipped_mgd / dll_name, work_dll)
        s_file = s_out / f"{dll_name}.s"
        log_file = s_out / f"{dll_name}.log"
        cmd = [
            "docker", "run", "--rm", "--platform", "linux/arm64", "--memory=4g", "--ulimit", "core=0",
            "--mount", f"type=bind,src={cross_dir},dst=/cross89,readonly",
            "--mount", f"type=bind,src={shipped_mgd},dst=/managed,readonly",
            "--mount", f"type=bind,src={s_out},dst=/out",
            "-e", "MONO_PATH=/managed", "-e", "MONO_NO_TLS=1",
            "subnautica-mono-debug",
            "timeout", "180", "qemu-i386", "-L", "/i386",
            "/cross89/ghs-abi-build/mono-cross89",
            "-O=peephole,branch,inline,cfold,consprop,copyprop,deadce,linears,intrins,loop,leaf",
            "--aot=full,asmonly,print-skipped,stats",
            f"/out/{dll_name}",
        ]
        print(f"  AOT compiling {dll_name}...", flush=True)
        with log_file.open("w") as lf:
            r = subprocess.run(cmd, env=env, stdout=lf, stderr=subprocess.STDOUT)
        log_txt = log_file.read_text(errors="replace")
        for line in log_txt.splitlines():
            if any(k in line for k in ("Compiled ", "AOT skip", "Output file:", "ERROR", "FATAL")):
                print("    " + line, flush=True)
        if r.returncode != 0 or not s_file.is_file() or s_file.stat().st_size == 0:
            print(log_txt[-2000:], file=sys.stderr)
            raise RuntimeError(f"AOT failed for {dll_name} (rc={r.returncode})")

    # 5. Package all 4 .s files into Wii U *_dll.rpl via package.py
    print("=== [5/5] Packaging 4 AOT .s assemblies into Wii U *_dll.rpl ===", flush=True)
    for asm in GAME4:
        s_file = s_out / f"{asm}.dll.s"
        mod_name = asm.replace(".", "_").replace("-", "_")
        pack_dir = s_out / f"pack_{mod_name}"
        subprocess.run([
            sys.executable,
            str(SUB / "tools/mono-pack/package.py"),
            str(s_file),
            mod_name,
            str(pack_dir),
        ], check=True)
        built_rpl = pack_dir / f"{mod_name}.rpl"
        dst_rpl = rpl_out / rpl_name(asm)
        shutil.copy2(built_rpl, dst_rpl)
        print(f"  -> {dst_rpl.name} ({dst_rpl.stat().st_size / 1048576:.2f} MB)", flush=True)

    # Also update stable symlinks/latest pointers
    for link_name, target in [("managed-latest", shipped_mgd), ("rpls-latest", rpl_out)]:
        lp = ROOT / "aotbuild" / link_name
        if lp.is_symlink() or lp.exists():
            lp.unlink()
        lp.symlink_to(target.name)

    print(f"\nDONE! All Managed DLLs in {shipped_mgd} and all RPLs in {rpl_out}", flush=True)


if __name__ == "__main__":
    main()
