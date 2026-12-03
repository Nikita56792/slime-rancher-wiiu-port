#!/usr/bin/env python3
"""Build optimized Slime Rancher Wii U Unity-master.rpx from stock retail Cuphead Unity-master.rpx:
  1. Keeps native PhysX 3.3 quantized SqAABBTree BVH O(log N) pruner (instead of Subnautica's
     Cemu-only O(N) BucketPruner linear scan over 26,050 level3 colliders on Espresso Core 1!).
     Pass --cemu-bucket-pruner only if building a Cemu-only fallback RPX.
  2. Applies 1-byte .data patch at 0x1027ceee (cafe::StartupConfig::IsDRCBufferDisabled: 0x00 -> 0x01)
     so Unity skips allocating the unused 854x480 DRC Color+Depth24+HiZ RenderTarget (~4-5 MB
     inside fast 32 MB MEM1 eDRAM!) while keeping hardware TV -> GamePad mirroring intact.
  3. Recomputes SHT_RPL_CRCS CRC32 checksums cleanly for Cafe OS / Cemu loader validation.
"""
import argparse
import os
import struct
import zlib
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SRC_RPX = Path(os.environ.get("WIIU_DONOR_DIR", str(ROOT / "deps/unity565-wiiu-donor"))) / "code/Unity-master.rpx"
OUT_RPX = ROOT / "aotbuild/native-plugins/Unity-master.rpx"

DRC_DISABLE_PATCH = (0x1027CEEE, b"\x00", b"\x01", "cafe::StartupConfig.IsDRCBufferDisabled = 1 (~4-5 MB MEM1 eDRAM reclaimed)")
# FMOD::ChannelWiiU::updateMix (0x0465cb70): hardware AX voices (GCADPCM / FMOD_HARDWARE) bypass
# OutputWiiU::dspFinalDRCMix and default ChannelI->mControllerSpeaker (+0xe4) to 0 (TV-only),
# skipping the already-computed DRC AXPBCHMIX at r1+16 via `beq 0x0465d2b4` (0x0465d2ac).
# NOPing this branch routes ALL hardware AX voices to BOTH TV and Wii U GamePad (DRC)!
AX_DRC_MIX_PATCH = (0x0465D2AC, b"\x41\x82\x00\x08", b"\x60\x00\x00\x00", "FMOD::ChannelWiiU::updateMix: enable hardware AX DSP output on GamePad DRC + TV")

BUCKET_PRUNER_PATCHES = [
    (0x03AC083C, b"\x81\x1c\x00\x74", b"\x39\x00\x00\x00", "mPrunerType[0] = eNONE (Cemu BucketPruner)"),
    (0x03AC0844, b"\x80\x1c\x00\x78", b"\x38\x00\x00\x00", "mPrunerType[1] = eNONE (Cemu BucketPruner)"),
    (0x03AC0854, b"\x80\x7c\x00\x74", b"\x38\x60\x00\x00", "createPruner[0](eNONE)"),
    (0x03AC0860, b"\x80\x7c\x00\x78", b"\x38\x60\x00\x00", "createPruner[1](eNONE)"),
]

SHF_RPL_ZLIB = 0x08000000
SHT_RPL_CRCS = 0x80000003


def align_up(val: int, align: int) -> int:
    return val if align <= 1 else (val + align - 1) & ~(align - 1)


def patch_section_bytes(shdrs, payloads, crc_bytes, va_patches):
    by_sec = {}
    for va, old_b, new_b, desc in va_patches:
        found = None
        for i, sh in enumerate(shdrs):
            sh_name, sh_type, sh_flags, sh_addr, sh_offset, sh_size, *_ = sh
            if sh_type != 1 or sh_offset == 0 or sh_size == 0 or sh_addr > va:
                continue
            raw = payloads[i]
            uncomp_len = struct.unpack(">I", raw[:4])[0] if (sh_flags & SHF_RPL_ZLIB) else sh_size
            if sh_addr <= va < sh_addr + uncomp_len:
                found = i
                break
        assert found is not None, f"Could not locate section for VA {va:#x} ({desc})"
        by_sec.setdefault(found, []).append((va, old_b, new_b, desc))

    for idx, plist in by_sec.items():
        sh_flags, sh_addr = shdrs[idx][2], shdrs[idx][3]
        raw = payloads[idx]
        if sh_flags & SHF_RPL_ZLIB:
            uncomp_len = struct.unpack(">I", raw[:4])[0]
            sec_bytes = bytearray(zlib.decompress(raw[4:]))
            assert len(sec_bytes) == uncomp_len
        else:
            sec_bytes = bytearray(raw)

        for va, old_b, new_b, desc in plist:
            off = va - sh_addr
            cur = bytes(sec_bytes[off : off + len(old_b)])
            assert cur == old_b, f"Mismatch at {va:#x} ({desc}): got {cur.hex()}, expected {old_b.hex()}"
            sec_bytes[off : off + len(old_b)] = new_b
            print(f"  [sec {idx}] Patched {va:#x} ({desc}): {old_b.hex()} -> {new_b.hex()}")

        if sh_flags & SHF_RPL_ZLIB:
            new_payload = struct.pack(">I", len(sec_bytes)) + zlib.compress(bytes(sec_bytes), level=6)
        else:
            new_payload = bytes(sec_bytes)
        payloads[idx] = new_payload
        shdrs[idx][5] = len(new_payload)

        new_crc = zlib.crc32(bytes(sec_bytes)) & 0xFFFFFFFF
        old_crc = struct.unpack(">I", crc_bytes[idx * 4 : idx * 4 + 4])[0]
        struct.pack_into(">I", crc_bytes, idx * 4, new_crc)
        print(f"  [sec {idx}] size {len(raw)} -> {len(new_payload)}, CRC32 {old_crc:#010x} -> {new_crc:#010x}")


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--src", type=Path, default=SRC_RPX)
    ap.add_argument("--out", type=Path, default=OUT_RPX)
    ap.add_argument("--drc-disable", action="store_true", help="Disable 854x480 DRC MEM1 RT (breaks independent GamePad Map!)")
    ap.add_argument("--cemu-bucket-pruner", action="store_true", help="Apply Cemu-only O(N) BucketPruner workaround")
    args = ap.parse_args()

    data = bytearray(args.src.read_bytes())
    assert data[:4] == b"\x7fELF", "Not an ELF/RPX file"
    e_shoff = struct.unpack(">I", data[32:36])[0]
    e_shentsize, e_shnum, _ = struct.unpack(">HHH", data[46:52])
    assert e_shentsize == 40

    shdrs = [list(struct.unpack(">10I", data[e_shoff + i * 40 : e_shoff + (i + 1) * 40])) for i in range(e_shnum)]
    crc_idx = next(i for i, sh in enumerate(shdrs) if sh[1] == SHT_RPL_CRCS)
    payloads = [
        bytes(data[sh[4] : sh[4] + sh[5]]) if (sh[4] != 0 and sh[5] != 0) else b""
        for sh in shdrs
    ]
    crc_bytes = bytearray(payloads[crc_idx])

    patches = [AX_DRC_MIX_PATCH]
    if args.drc_disable:
        patches.append(DRC_DISABLE_PATCH)
    if args.cemu_bucket_pruner:
        patches.extend(BUCKET_PRUNER_PATCHES)

    if patches:
        patch_section_bytes(shdrs, payloads, crc_bytes, patches)
    payloads[crc_idx] = bytes(crc_bytes)

    data_sections = sorted((shdrs[i][4], i) for i in range(e_shnum) if shdrs[i][4] != 0 and shdrs[i][5] != 0)
    first_data_off = data_sections[0][0]
    out = bytearray(data[:first_data_off])
    for _, idx in data_sections:
        align = shdrs[idx][8]
        a = max(64, align if align <= 0x10000 else 64)
        pos = align_up(len(out), a)
        if pos > len(out):
            out.extend(b"\x00" * (pos - len(out)))
        shdrs[idx][4] = pos
        shdrs[idx][5] = len(payloads[idx])
        out.extend(payloads[idx])

    for i, sh in enumerate(shdrs):
        struct.pack_into(">10I", out, e_shoff + i * 40, *sh)

    args.out.parent.mkdir(parents=True, exist_ok=True)
    args.out.write_bytes(out)
    print(f"Wrote {args.out} ({len(out)} bytes, SqAABBTree={'OFF(BucketPruner)' if args.cemu_bucket_pruner else 'ON(Native BVH)'}, IsDRCBufferDisabled={1 if args.drc_disable else 0})")


if __name__ == "__main__":
    main()
