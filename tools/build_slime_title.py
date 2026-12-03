#!/usr/bin/env python3
"""Assemble the complete Slime Rancher Wii U title tree (title/) and install into Cemu
(Title ID 0005000021000002, product code WUP-P-SLIM).

Combines:
  - code/Unity-master.rpx   <- PhysX BucketPruner-patched 5.6.5p4 engine (from Subnautica port)
  - code/*_dll.rpl          <- 8 restamped/expanded Cuphead BCL/Unity RPLs + 4 Full-AOT Slime RPLs
  - code/slime_wiiu.rpl     <- native Cafe OS SD/OSReport telemetry plugin
  - content/Data/*          <- converted 5.6.5p4/target=36 assets (from aotbuild/converted-content/Data)
  - content/Data/Managed/*  <- shipped Wii U Managed DLLs (aotbuild/managed-latest)
  - meta/* + code/app.xml + code/cos.xml (via pack_title.py, with tuned max_codesize)
"""
import argparse
import re
import shutil
import subprocess
import sys
import os
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SUB = Path(os.environ.get("WIIU_MONO_TOOLCHAIN_DIR", str(ROOT / "deps/mono-toolchain")))
CUP = Path(os.environ.get("WIIU_DONOR_DIR", str(ROOT / "deps/unity565-wiiu-donor")))
TITLE = ROOT / "title"
TITLE_ID = "0005000021000002"
CEMU_INSTALL = Path.home() / "Library/Application Support/Cemu/mlc01/usr/title/00050000/21000002"


def copy_fast(src: Path, dst: Path):
    dst.parent.mkdir(parents=True, exist_ok=True)
    if dst.exists():
        dst.unlink()
    try:
        subprocess.run(["cp", "-cp", str(src), str(dst)], check=True, stderr=subprocess.DEVNULL)
    except subprocess.CalledProcessError:
        shutil.copy2(src, dst)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--content-dir", type=Path, default=ROOT / "aotbuild/converted-content/Data")
    ap.add_argument("--managed-dir", type=Path, default=ROOT / "aotbuild/managed-latest")
    ap.add_argument("--rpls-dir", type=Path, default=ROOT / "aotbuild/rpls-latest")
    ap.add_argument("--native-dir", type=Path, default=ROOT / "aotbuild/native-plugins")
    ap.add_argument("--max-codesize-hex", default="09400000", help="148 MB code ceiling (134.84 MB text+load => +13.16 MB code headroom, 849 MB real Wii U MEM2)")
    ap.add_argument("--skip-pack", action="store_true")
    ap.add_argument("--code-only", action="store_true", help="Only sync code/ + Managed DLLs into title/ and Cemu")
    args = ap.parse_args()

    managed_dir = args.managed_dir.resolve()
    rpls_dir = args.rpls_dir.resolve()

    if args.code_only:
        for target_root in [TITLE, CEMU_INSTALL]:
            if not target_root.is_dir():
                continue
            rpx_src = args.native_dir / ("Unity-master-cemu.rpx" if target_root == CEMU_INSTALL else "Unity-master.rpx")
            if rpx_src.is_file():
                copy_fast(rpx_src, target_root / "code/Unity-master.rpx")
            for rpl in sorted(rpls_dir.glob("*_dll.rpl")):
                copy_fast(rpl, target_root / "code" / rpl.name)
            for rpl in sorted(args.native_dir.glob("*.rpl")):
                copy_fast(rpl, target_root / "code" / rpl.name)
            for dll in sorted(managed_dir.glob("*.dll")):
                copy_fast(dll, target_root / "content/Data/Managed" / dll.name)
            print(f"[sync] Updated code/ + Managed in {target_root} (rpx={rpx_src.name})", flush=True)
        return

    if TITLE.exists():
        shutil.rmtree(TITLE)
    (TITLE / "code").mkdir(parents=True)
    (TITLE / "content/Data").mkdir(parents=True)
    (TITLE / "meta").mkdir(parents=True)

    # 1. Copy patched Unity-master.rpx (prefer our Slime-specific stock-BVH + IsDRCBufferDisabled RPX)
    patched_rpx = args.native_dir / "Unity-master.rpx"
    if not patched_rpx.is_file():
        patched_rpx = SUB / "aotbuild/native-plugins/Unity-master.rpx"
    if not patched_rpx.is_file():
        patched_rpx = CUP / "code/Unity-master.rpx"
    copy_fast(patched_rpx, TITLE / "code/Unity-master.rpx")
    print(f"[build] Installed {patched_rpx} ({patched_rpx.stat().st_size / 1048576:.2f} MB)", flush=True)

    # 2. Copy all 12 Mono AOT RPLs + native slime_wiiu.rpl
    rpl_bytes = 0
    for rpl in sorted(rpls_dir.glob("*_dll.rpl")):
        copy_fast(rpl, TITLE / "code" / rpl.name)
        rpl_bytes += rpl.stat().st_size
    for rpl in sorted(args.native_dir.glob("*.rpl")):
        copy_fast(rpl, TITLE / "code" / rpl.name)
        rpl_bytes += rpl.stat().st_size
    print(f"[build] Installed {len(list((TITLE / 'code').glob('*.rpl')))} RPLs ({rpl_bytes / 1048576:.2f} MB total)", flush=True)

    # 3. Copy converted Wii U content/Data (APFS COW clone)
    assert args.content_dir.is_dir(), f"Missing converted content: {args.content_dir}"
    for p in sorted(args.content_dir.rglob("*")):
        if not p.is_file() or p.name.endswith((".tmp", ".DS_Store")):
            continue
        rel = p.relative_to(args.content_dir)
        copy_fast(p, TITLE / "content/Data" / rel)
    print(f"[build] Cloned converted Data tree from {args.content_dir}", flush=True)

    # 4. Install Wii U Managed DLLs
    mgd_dst = TITLE / "content/Data/Managed"
    if mgd_dst.exists():
        shutil.rmtree(mgd_dst)
    mgd_dst.mkdir(parents=True)
    for dll in sorted(managed_dir.glob("*.dll")):
        copy_fast(dll, mgd_dst / dll.name)
    print(f"[build] Installed {len(list(mgd_dst.glob('*.dll')))} Managed DLLs", flush=True)

    # 5. Copy meta + app.xml + cos.xml from Cuphead template and pack into Cemu
    if args.skip_pack:
        print(f"[build] --skip-pack: tree ready at {TITLE}", flush=True)
        return

    subprocess.run([
        sys.executable, str(ROOT / "pack/pack_title.py"),
        "--input", str(TITLE),
        "--title-id", TITLE_ID,
        "--product-code", "WUP-P-SLIM",
        "--title-name", "Slime Rancher",
        "--cemu-mlc", "--force",
    ], check=True)

    # Tune cos.xml max_codesize and meta.xml display name in both title/ and Cemu install
    for root_dir in [TITLE, CEMU_INSTALL]:
        cos_p = root_dir / "code/cos.xml"
        if cos_p.is_file():
            txt = cos_p.read_text()
            txt2 = re.sub(
                r"<max_codesize([^>]*)>[0-9a-fA-F]+</max_codesize>",
                rf"<max_codesize\1>{args.max_codesize_hex}</max_codesize>",
                txt,
            )
            cos_p.write_text(txt2)
        meta_p = root_dir / "meta/meta.xml"
        if meta_p.is_file():
            mtxt = meta_p.read_text()
            mtxt = re.sub(r"<(short|long)name_([a-z]+)([^>]*)>[^<]*</\1name_\2>", r"<\1name_\2\3>Slime Rancher</\1name_\2>", mtxt)
            mtxt = re.sub(r"<publisher_([a-z]+)([^>]*)>[^<]*</publisher_\1>", r"<publisher_\1\2>Monomi Park</publisher_\1>", mtxt)
            meta_p.write_text(mtxt)
    cemu_rpx = args.native_dir / "Unity-master-cemu.rpx"
    if cemu_rpx.is_file() and CEMU_INSTALL.is_dir():
        copy_fast(cemu_rpx, CEMU_INSTALL / "code/Unity-master.rpx")
    print(f"[build] DONE! Installed Slime Rancher Wii U ({TITLE_ID}) into Cemu ({CEMU_INSTALL}) with max_codesize=0x{args.max_codesize_hex}", flush=True)


if __name__ == "__main__":
    main()
