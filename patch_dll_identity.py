#!/usr/bin/env python3
"""Stamp an alternative identity onto a .NET assembly: MVID, Assembly version,
and public key. The key blob may SHRINK safely — blobs live in a stream with
per-blob length prefixes; leftover bytes become unreferenced heap slack.

Usage:
  python3 patch_dll_identity.py <in.dll> <out.dll> [--mvid HEX16]
      [--version MAJ.MIN.BLD.REV] [--null-key] [--key-blob HEX]

--null-key writes the Mono 16-byte null public key
(00 00 00 00 00 00 00 00 04 00 00 00 00 00 00 00), whose SHA-1 token is
b77a5c561934e089 (equal to the ECMA key token by design).
"""
import struct
import sys
from pathlib import Path

import dnfile

NULL_KEY = bytes.fromhex("00000000000000000400000000000000")


def blob_size(buf, off):
    """ECMA-335 blob length prefix decode -> (len, header_bytes)."""
    b = buf[off]
    if b < 0x80:
        return b, 1
    if b < 0xC0:
        return ((b & 0x3F) << 8) | buf[off + 1], 2
    return ((b & 0x1F) << 24) | (buf[off + 1] << 16) | (buf[off + 2] << 8) | buf[off + 3], 4


def blob_prefix(n):
    if n < 0x80:
        return bytes([n])
    if n < 0x4000:
        return bytes([0x80 | (n >> 8), n & 0xFF])
    raise ValueError("blob too large")


def main():
    args = sys.argv[1:]
    src, dst = Path(args[0]), Path(args[1])
    mvid = ver = key_blob = None
    null_key = False
    i = 2
    while i < len(args):
        a = args[i]
        if a == "--mvid":
            mvid = bytes.fromhex(args[i + 1]); i += 2
        elif a == "--version":
            ver = tuple(int(x) for x in args[i + 1].split(".")); i += 2
        elif a == "--null-key":
            null_key = True; i += 1
        elif a == "--key-blob":
            key_blob = bytes.fromhex(args[i + 1]); i += 2
        else:
            raise SystemExit(f"unknown arg {a}")

    data = bytearray(src.read_bytes())
    pe = dnfile.dnPE(str(src))

    # --- #GUID heap (MVID = first 16 bytes) ---
    if mvid is not None:
        md = pe.net.metadata
        old = pe.net.mdtables.Module.rows[0].Mvid
        old_bytes = old.bytes if hasattr(old, "bytes") else None
        if old_bytes is None:
            # reconstruct raw from display string (reverse mono_guid_to_string)
            parts = str(old).split("-")
            d1 = struct.pack("<I", int(parts[0], 16))
            d2 = struct.pack("<H", int(parts[1], 16))
            d3 = struct.pack("<H", int(parts[2], 16))
            rest = bytes.fromhex(parts[3] + parts[4])
            old_bytes = d1 + d2 + d3 + rest
        pos = data.find(old_bytes)
        assert pos >= 0, "MVID raw bytes not found"
        data[pos:pos + 16] = mvid
        print(f"MVID {old_bytes.hex()} -> {mvid.hex()} @ {pos:#x}")

    # --- Assembly row ---
    if ver is not None:
        at = pe.net.mdtables.Assembly
        row_off = at.file_offset  # first row (only one Assembly row)
        struct.pack_into("<HHHH", data, row_off + 4, *ver)
        print(f"Version -> {'.'.join(map(str, ver))} @ {row_off + 4:#x}")

    # --- public key (only when explicitly re-keying) ---
    if null_key or key_blob is not None:
        at = pe.net.mdtables.Assembly
        row_off = at.file_offset
        # locate the #Blob heap; its size decides the blob index width
        # (ECMA-335: 2-byte indices when heap < 2^16, else 4-byte)
        md = pe.net.metadata
        blob_heap_off = None
        blob_heap_size = None
        for s in md.streams_list:
            nm = s.struct.Name
            if isinstance(nm, bytes):
                nm = nm.decode()
            if nm.rstrip("\x00") == "#Blob":
                blob_heap_off = s.file_offset
                blob_heap_size = s.struct.Size
                break
        assert blob_heap_off is not None
        idx_fmt = "<H" if blob_heap_size < 0x10000 else "<I"
        # PublicKey blob index at +16 in the Assembly row
        pk_index, = struct.unpack_from(idx_fmt, data, row_off + 16)
        if pk_index == 0:
            raise SystemExit("Assembly has no PublicKey blob (index 0) — cannot stamp key")
        blob_abs = blob_heap_off + pk_index
        old_len, hdr = blob_size(data, blob_abs)
        new_blob = NULL_KEY if null_key else key_blob
        if 1 + len(new_blob) > hdr + old_len:
            raise SystemExit(f"new key ({len(new_blob)}B) larger than old blob slot ({old_len}B) — not supported")
        # write new prefix + content; pad remainder of old slot with zeros (slack)
        payload = blob_prefix(len(new_blob)) + new_blob
        data[blob_abs:blob_abs + hdr + old_len] = payload + b"\0" * (hdr + old_len - len(payload))
        print(f"PublicKey blob @{blob_abs:#x}: {old_len}B -> {len(new_blob)}B "
              f"(token will be recomputed at load)")

    dst.write_bytes(data)
    print(f"wrote {dst}")


if __name__ == "__main__":
    main()
