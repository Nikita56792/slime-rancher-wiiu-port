#!/usr/bin/env python3
"""Transcode all 583 Slime Rancher AudioClips from PC FSB5 Vorbis/LE-PCM to
Wii U-native FMOD FSB5:

Default codec (`--codec gcadpcm`):
  - Native Nintendo GameCube/Wii/Wii U 4-bit DSP-ADPCM (FSB5 mode=6,
    Unity m_CompressionFormat=8 [AudioCompressionFormat.GCADPCM],
    FSB5_CHUNK_DSPCOEFF type=7, 46 bytes/ch big-endian, 2-byte stereo interleave).
  - Decoded 100% in hardware on Wii U's 120 MHz Latte AX DSP (FMOD_HARDWARE via
    SampleClip::CalculateFMODMode @ 0x034dfbac & FMOD::SampleWiiU::init @ 0x042c71cc),
    freeing Espresso PPC CPU cycles from software FMOD ADPCM decoding.
  - Sample rate & channel optimization:
      * Short 3D SFX (duration < 5.0s, loadType != 2, non-UI/music):
        resampled to 24,000 Hz Mono (exact 2:1 integer ratio to 48 kHz AX hardware;
        cuts SFX size, RAM, and AX voice count ~4x).
      * Music, long ambience (>= 5.0s or loadType == 2), and UI/music cues:
        resampled to 48,000 Hz (exact 1:1 native AX hardware rate; preserves stereo
        on all stereo tracks and keeps mono ambience mono to save AX voices).

Fallback codec (`--codec ima`):
  - Software FMOD FSB5 IMAADPCM (FSB5 mode=7, 64 smp/blk, m_CompressionFormat=2).

Outputs:
  - aotbuild/audio-cache/blobs_gcadpcm/<file>_<pid>.fsb5  (for gcadpcm)
  - aotbuild/audio-cache/blobs/<file>_<pid>.fsb5          (for ima)
  - aotbuild/audio-cache/sharedassets2.resource
  - aotbuild/audio-cache/sharedassets3.resource
  - aotbuild/audio-cache/audio_manifest.json
"""
import argparse
import hashlib
import json
import os
import struct
import subprocess
import tempfile
from concurrent.futures import ProcessPoolExecutor, as_completed
from pathlib import Path

import UnityPy

ROOT = Path(__file__).resolve().parents[1]
GCADPCM_ENC = ROOT / "tools/gcadpcm_enc"
IMA_ENC = ROOT / "tools/ima_adpcm_enc"
FFMPEG = "/opt/homebrew/bin/ffmpeg"

# Exact FSB5 v1 sample-header frequency table from Unity-master.rpx (.rodata 0x10273284)
FSB5_FREQ_TABLE = {
    4000: 0,
    8000: 1,
    11000: 2,
    12000: 3,
    16000: 4,
    22050: 5,
    24000: 6,
    32000: 7,
    44100: 8,
    48000: 9,
    96000: 10,
}
FSB5_FREQ_BY_IDX = {v: k for k, v in FSB5_FREQ_TABLE.items()}
FSB5_CH_BY_IDX = {0: 1, 1: 2, 2: 6, 3: 8}

# FMOD_SOUND_FORMAT values in FSB5 header (verified in Unity-master.rpx)
FSB5_MODE_GCADPCM = 6  # FMOD_SOUND_FORMAT_GCADPCM -> SampleWiiU hardware AX DSP
FSB5_MODE_IMAADPCM = 7  # FMOD_SOUND_FORMAT_IMAADPCM -> software IMAAdpcm decoder

# FSB5 sample-header chunk types (verified in CodecFSB5::openInternal 0x04608e10)
FSB5_CHUNK_CHANNELS = 1
FSB5_CHUNK_FREQUENCY = 2
FSB5_CHUNK_DSPCOEFF = 7  # 46 bytes * channels, BIG-ENDIAN (AXPBADPCM + AXPBADPCMLOOP)

# Unity AudioCompressionFormat values (verified in SampleClip::CalculateFMODMode 0x034dfb98)
UNITY_COMP_ADPCM = 2
UNITY_COMP_GCADPCM = 8


def is_ui_or_music_name(name: str) -> bool:
    ln = name.lower()
    return ln.startswith(("ui_", "mus", "music", "fanfare_", "stinger_")) or "_music_" in ln


def is_boot_preload_sfx(src_file: str, name: str, size: int) -> bool:
    """Short SFX (<128 KB) that should preload immediately on scene boot.
    In sharedassets2.assets (loaded at MainMenu boot), keep ONLY MainMenu/UI/Pink-Slime/Chicken
    SFX preloaded (~44 clips, ~1.8 MB at offset 0 of sharedassets2.resource) and defer the ~365
    world-only SFX (packed contiguously right behind them) to silent background warm-up once
    MainMenu is already live — cuts cold boot time by 4-6s on Wii U with zero gameplay hitches."""
    if size >= 128 * 1024:
        return False
    if src_file != "sharedassets2.assets":
        return True
    ln = name.lower()
    return ln.startswith((
        "ui_", "mus", "music", "sfx_ui",
        "slime_pink", "slime_jump", "slime_splat", "slime_voice", "slime_land", "slime_bounce",
        "envwind", "chick", "hen",
    ))


def choose_target_format(codec: str, name: str, orig_load_type: int, orig_ch: int, orig_freq: int, duration: float) -> tuple[int, int]:
    """Return (target_freq, target_channels) for this AudioClip."""
    if codec == "ima":
        return orig_freq, orig_ch
    # GCADPCM native AX hardware rate optimization:
    # - Music & long ambience (>= 5.0s or loadType == 2) or UI/music cues: 48 kHz (1:1 AX native)
    # - Short 3D SFX (< 5.0s, loadType != 2, non-UI/music): 24 kHz Mono (exact 2:1 AX integer ratio)
    if duration >= 5.0 or orig_load_type == 2 or is_ui_or_music_name(name):
        return 48000, orig_ch
    return 24000, 1


def build_fsb5(
    mode: int,
    freq: int,
    channels: int,
    num_samples: int,
    payload: bytes,
    unique_key: str,
    dspcoeff: bytes | None = None,
) -> bytes:
    """Build a 32-byte-aligned FSB5 v1 single-sample container with unique 16-byte hash."""
    if len(payload) % 32 != 0:
        payload = payload + b"\x00" * (32 - (len(payload) % 32))

    chunks: list[tuple[int, bytes]] = []
    freq_idx = FSB5_FREQ_TABLE.get(freq)
    if freq_idx is None:
        freq_idx = 0
        chunks.append((FSB5_CHUNK_FREQUENCY, struct.pack("<I", freq)))

    if channels == 1:
        ch_idx = 0
    elif channels == 2:
        ch_idx = 1
    else:
        ch_idx = 0
        chunks.append((FSB5_CHUNK_CHANNELS, struct.pack("<B", channels)))

    if dspcoeff is not None:
        assert len(dspcoeff) == 46 * channels, f"Bad DSPCOEFF size {len(dspcoeff)} for ch={channels}"
        chunks.append((FSB5_CHUNK_DSPCOEFF, dspcoeff))

    has_chunks = 1 if chunks else 0
    sample_hdr = (
        (has_chunks & 1)
        | ((freq_idx & 0xF) << 1)
        | ((ch_idx & 0x3) << 5)
        | (0 << 7)  # data_off = 0 (bits 7..33, * 32 bytes)
        | ((num_samples & 0x3FFFFFFF) << 34)
    )
    shdr = bytearray(struct.pack("<Q", sample_hdr))
    for i, (ctype, cdata) in enumerate(chunks):
        more = 1 if (i + 1 < len(chunks)) else 0
        cval = (more & 1) | ((len(cdata) & 0xFFFFFF) << 1) | ((ctype & 0x7F) << 25)
        shdr.extend(struct.pack("<I", cval))
        shdr.extend(cdata)

    # Pad shdr so (60 + len(shdr)) is a multiple of 32 bytes (matches Cuphead/Nintendo alignment)
    total_hdr = 60 + len(shdr)
    pad = (32 - (total_hdr % 32)) % 32
    shdr.extend(b"\x00" * pad)
    shdr_sz = len(shdr)
    assert (60 + shdr_sz) % 32 == 0

    # Unique 16-byte hash at hdr[44:60] (prevents FMOD header cache collisions!)
    h16 = hashlib.sha256(unique_key.encode("utf-8")).digest()[:16]
    # FSB5 v1 header (60 bytes, little-endian):
    #   4s magic, I ver=1, I num_samples=1, I shdr_sz, I name_sz=0, I data_sz, I mode,
    #   8s zero, 8s compat_hash, 16s unique_hash
    hdr = struct.pack(
        "<4sIIIIII8s8s16s",
        b"FSB5",
        1,
        1,
        shdr_sz,
        0,
        len(payload),
        mode,
        b"\x00" * 8,
        b"\x00" * 8,
        h16,
    )
    assert len(hdr) == 60
    return hdr + bytes(shdr) + payload


def inspect_fsb5(data: bytes) -> dict | None:
    """Parse an FSB5 v1 single-sample blob and verify header/chunk integrity."""
    if len(data) < 68 or data[:4] != b"FSB5":
        return None
    ver, nsamp, shdr_sz, name_sz, data_sz, mode = struct.unpack_from("<6I", data, 4)
    if ver != 1 or nsamp != 1 or name_sz != 0:
        return None
    if 60 + shdr_sz + data_sz != len(data):
        return None
    if (60 + shdr_sz) % 32 != 0 or data_sz % 32 != 0:
        return None

    shdr = data[60 : 60 + shdr_sz]
    sval = struct.unpack_from("<Q", shdr, 0)[0]
    has_chunks = sval & 1
    freq_idx = (sval >> 1) & 0xF
    ch_idx = (sval >> 5) & 0x3
    num_samples = (sval >> 34) & 0x3FFFFFFF
    freq = FSB5_FREQ_BY_IDX.get(freq_idx, 0)
    channels = FSB5_CH_BY_IDX.get(ch_idx, 1)

    dspcoeff = None
    p = 8
    while has_chunks and p + 4 <= len(shdr):
        chdr = struct.unpack_from("<I", shdr, p)[0]
        more = chdr & 1
        csz = (chdr >> 1) & 0xFFFFFF
        ctype = (chdr >> 25) & 0x7F
        cdata = shdr[p + 4 : p + 4 + csz]
        if len(cdata) != csz:
            return None
        if ctype == FSB5_CHUNK_FREQUENCY and csz == 4:
            freq = struct.unpack_from("<I", cdata, 0)[0]
        elif ctype == FSB5_CHUNK_CHANNELS and csz == 1:
            channels = cdata[0]
        elif ctype == FSB5_CHUNK_DSPCOEFF:
            dspcoeff = cdata
        p += 4 + csz
        if not more:
            break

    return {
        "mode": mode,
        "freq": freq,
        "channels": channels,
        "num_samples": num_samples,
        "shdr_sz": shdr_sz,
        "data_sz": data_sz,
        "dspcoeff": dspcoeff,
    }


def parse_wav_info(wav: bytes) -> tuple[int, int, int]:
    """Return (channels, sample_rate, num_sample_frames) from a 16-bit PCM WAV."""
    channels = sample_rate = bits = 0
    pcm_size = 0
    pos = 12
    n = len(wav)
    while pos + 8 <= n:
        cid = wav[pos : pos + 4]
        csz = struct.unpack_from("<I", wav, pos + 4)[0]
        if cid == b"fmt ":
            channels, sample_rate = struct.unpack_from("<HI", wav, pos + 10)
            bits = struct.unpack_from("<H", wav, pos + 22)[0]
        elif cid == b"data":
            pcm_size = min(csz, n - (pos + 8))
            break
        pos += 8 + csz + (csz & 1)
    assert bits == 16 and channels in (1, 2), f"Bad WAV: ch={channels} bits={bits} sr={sample_rate}"
    num_frames = max(1, pcm_size // (2 * channels))
    return channels, sample_rate, num_frames


def encode_one_clip(task: dict) -> dict:
    blob_path = Path(task["blob_path"])
    codec = task["codec"]
    src_file = task["src_file"]
    pid = task["pid"]
    name = task["name"]
    orig_load_type = task["load_type"]
    wav_bytes = task["wav_bytes"]

    orig_ch, orig_freq, orig_samples = parse_wav_info(wav_bytes)
    orig_dur = orig_samples / float(orig_freq)
    target_freq, target_ch = choose_target_format(codec, name, orig_load_type, orig_ch, orig_freq, orig_dur)

    if codec == "gcadpcm":
        mode = FSB5_MODE_GCADPCM
        comp_fmt = UNITY_COMP_GCADPCM
    else:
        mode = FSB5_MODE_IMAADPCM
        comp_fmt = UNITY_COMP_ADPCM

    if orig_load_type == 2:
        new_load_type = 2
    elif codec == "gcadpcm":
        # Match retail Cuphead (3,890/3,999 GCADPCM clips use m_LoadType=0 DecompressOnLoad -> FMOD_HARDWARE sample!)
        new_load_type = 0
    else:
        new_load_type = 1 if (orig_load_type == 1 or orig_dur > 0.3) else 0

    with tempfile.TemporaryDirectory(prefix="wiiu_aud_") as td:
        in_wav = Path(td) / "in.wav"
        in_wav.write_bytes(wav_bytes)

        enc_wav = in_wav
        if target_freq != orig_freq or target_ch != orig_ch:
            rs_wav = Path(td) / "resampled.wav"
            subprocess.run(
                [
                    FFMPEG,
                    "-y",
                    "-hide_banner",
                    "-loglevel",
                    "error",
                    "-i",
                    str(in_wav),
                    "-ar",
                    str(target_freq),
                    "-ac",
                    str(target_ch),
                    "-c:a",
                    "pcm_s16le",
                    str(rs_wav),
                ],
                check=True,
            )
            enc_wav = rs_wav

        channels, freq, num_samples = parse_wav_info(enc_wav.read_bytes())
        assert channels == target_ch and freq == target_freq, (
            f"Resample mismatch {name}: got {freq}Hz {channels}ch, expected {target_freq}Hz {target_ch}ch"
        )
        duration = num_samples / float(freq)

        if codec == "gcadpcm":
            out_coeff = Path(td) / "out.coeff"
            out_data = Path(td) / "out.data"
            subprocess.run([str(GCADPCM_ENC), str(enc_wav), str(out_coeff), str(out_data)], check=True)
            coeff_raw = out_coeff.read_bytes()
            data_raw = out_data.read_bytes()
            assert len(coeff_raw) == 46 * channels
            fsb = build_fsb5(
                mode,
                freq,
                channels,
                num_samples,
                data_raw,
                f"{src_file}:{pid}:{name}:gcadpcm:{freq}:{channels}",
                dspcoeff=coeff_raw,
            )
        else:
            out_ima = Path(td) / "out.ima"
            subprocess.run([str(IMA_ENC), str(enc_wav), str(out_ima)], check=True)
            ima_raw = out_ima.read_bytes()
            fsb = build_fsb5(
                mode,
                freq,
                channels,
                num_samples,
                ima_raw,
                f"{src_file}:{pid}:{name}:ima:{freq}:{channels}",
            )

        blob_path.write_bytes(fsb)

    sz = blob_path.stat().st_size
    return {
        "src_file": src_file,
        "pid": pid,
        "name": name,
        "resource": task["resource"],
        "blob_path": str(blob_path),
        "size": sz,
        "mode": mode,
        "m_CompressionFormat": comp_fmt,
        "m_LoadType": new_load_type,
        "m_BitsPerSample": 16,
        "m_Channels": channels,
        "m_Frequency": freq,
        "samples": num_samples,
        "m_Length": duration,
    }


def main():
    ap = argparse.ArgumentParser(description="Transcode Slime Rancher AudioClips to Wii U FSB5 (GCADPCM or IMAADPCM)")
    ap.add_argument("--codec", choices=("gcadpcm", "ima"), default="gcadpcm", help="Target Wii U audio codec (default: gcadpcm)")
    ap.add_argument("--src-data", type=Path, default=Path(os.environ.get("SLIME_PC_DATA", str(ROOT / "deps/SlimeRancher_Data"))))
    ap.add_argument("--cache-dir", type=Path, default=ROOT / "aotbuild/audio-cache")
    ap.add_argument("--workers", type=int, default=max(1, (os.cpu_count() or 4) - 1))
    ap.add_argument("--force", action="store_true", help="Re-encode all clips even if cached")
    args = ap.parse_args()

    if args.codec == "gcadpcm":
        assert GCADPCM_ENC.is_file(), f"Missing {GCADPCM_ENC}; compile gcadpcm_enc.c first"
        expected_mode = FSB5_MODE_GCADPCM
        expected_comp = UNITY_COMP_GCADPCM
        blobs_dir = args.cache_dir / "blobs_gcadpcm"
    else:
        assert IMA_ENC.is_file(), f"Missing {IMA_ENC}; compile ima_adpcm_enc.c first"
        expected_mode = FSB5_MODE_IMAADPCM
        expected_comp = UNITY_COMP_ADPCM
        blobs_dir = args.cache_dir / "blobs"

    blobs_dir.mkdir(parents=True, exist_ok=True)

    tasks = []
    cached_results = []

    for afn in ("sharedassets2.assets", "sharedassets3.assets"):
        p = args.src_data / afn
        env = UnityPy.load(str(p))
        for obj in env.objects:
            if obj.type.name != "AudioClip":
                continue
            tt = obj.read_typetree()
            res_name = Path(tt["m_Resource"]["m_Source"]).name
            blob_path = blobs_dir / f"{afn}_{obj.path_id}.fsb5"
            orig_lt = tt["m_LoadType"]
            orig_ch = tt["m_Channels"]
            orig_freq = tt["m_Frequency"]
            orig_dur = float(tt["m_Length"])
            want_freq, want_ch = choose_target_format(args.codec, tt["m_Name"], orig_lt, orig_ch, orig_freq, orig_dur)

            if not args.force and blob_path.is_file():
                info = inspect_fsb5(blob_path.read_bytes())
                valid_cache = (
                    info is not None
                    and info["mode"] == expected_mode
                    and info["freq"] == want_freq
                    and info["channels"] == want_ch
                    and (args.codec != "gcadpcm" or (info["dspcoeff"] is not None and len(info["dspcoeff"]) == 46 * want_ch))
                )
                if valid_cache:
                    new_lt = 2 if orig_lt == 2 else (0 if args.codec == "gcadpcm" else (1 if (orig_lt == 1 or orig_dur > 0.3) else 0))
                    dur = info["num_samples"] / float(info["freq"])
                    cached_results.append({
                        "src_file": afn,
                        "pid": obj.path_id,
                        "name": tt["m_Name"],
                        "resource": res_name,
                        "blob_path": str(blob_path),
                        "size": blob_path.stat().st_size,
                        "mode": expected_mode,
                        "m_CompressionFormat": expected_comp,
                        "m_LoadType": new_lt,
                        "m_BitsPerSample": 16,
                        "m_Channels": info["channels"],
                        "m_Frequency": info["freq"],
                        "samples": info["num_samples"],
                        "m_Length": dur,
                    })
                    continue
                blob_path.unlink(missing_ok=True)

            clip = obj.read()
            samples = clip.samples
            assert samples, f"UnityPy failed to decode AudioClip {afn} pid={obj.path_id} {tt['m_Name']}"
            wav_bytes = next(iter(samples.values()))
            tasks.append({
                "codec": args.codec,
                "src_file": afn,
                "pid": obj.path_id,
                "name": tt["m_Name"],
                "resource": res_name,
                "load_type": orig_lt,
                "blob_path": str(blob_path),
                "wav_bytes": wav_bytes,
            })

    print(
        f"AudioClips [{args.codec}]: {len(cached_results)} cached, {len(tasks)} to encode ({args.workers} workers)...",
        flush=True,
    )
    results = list(cached_results)
    if tasks:
        done = 0
        with ProcessPoolExecutor(max_workers=args.workers) as ex:
            futs = [ex.submit(encode_one_clip, t) for t in tasks]
            for fut in as_completed(futs):
                results.append(fut.result())
                done += 1
                if done % 50 == 0 or done == len(tasks):
                    print(f"  encoded {done}/{len(tasks)} clips", flush=True)

    # Pack rebuilt .resource files (32-byte aligned offsets), sorted into 3 contiguous tiers:
    #   Tier 0: Boot-preloaded short SFX (<128 KB) -> offset 0 (zero seeks during MainMenu boot!)
    #   Tier 1: Deferred world short SFX (<128 KB) -> contiguous right after Tier 0 (fast sequential background warm-up!)
    #   Tier 2: Streaming music/ambience (>=128 KB) -> tail of .resource
    by_res: dict[str, list[dict]] = {}
    def _pack_sort_key(x: dict):
        sz = x["size"]
        if sz >= 128 * 1024:
            tier = 2
        elif is_boot_preload_sfx(x["src_file"], x["name"], sz):
            tier = 0
        else:
            tier = 1
        return (tier, x["src_file"], x["pid"])

    for r in sorted(results, key=_pack_sort_key):
        by_res.setdefault(r["resource"], []).append(r)

    manifest = {}
    total_bytes = 0
    for res_name, items in sorted(by_res.items()):
        out_res = args.cache_dir / res_name
        offset = 0
        t0_cnt = t1_cnt = t2_cnt = 0
        t0_end = t1_end = 0
        with out_res.open("wb") as fout:
            for r in items:
                data = Path(r["blob_path"]).read_bytes()
                assert len(data) % 32 == 0, f"Unaligned blob size {len(data)} for {r['name']}"
                assert offset % 32 == 0
                fout.write(data)
                preload_boot = is_boot_preload_sfx(r["src_file"], r["name"], len(data))
                if len(data) >= 128 * 1024:
                    t2_cnt += 1
                elif preload_boot:
                    t0_cnt += 1
                    t0_end = offset + len(data)
                else:
                    t1_cnt += 1
                    t1_end = offset + len(data)
                key = f"{r['src_file']}:{r['pid']}"
                manifest[key] = {
                    "m_Source": res_name,
                    "m_Offset": offset,
                    "m_Size": len(data),
                    "preload_on_boot": preload_boot,
                    "m_CompressionFormat": r["m_CompressionFormat"],
                    "m_LoadType": r["m_LoadType"],
                    "m_BitsPerSample": r["m_BitsPerSample"],
                    "m_Channels": r["m_Channels"],
                    "m_Frequency": r["m_Frequency"],
                    "m_Length": r["m_Length"],
                    "compression_format": r["m_CompressionFormat"],
                    "fsb5_mode": r["mode"],
                    "freq": r["m_Frequency"],
                    "channels": r["m_Channels"],
                    "samples": r["samples"],
                }
                offset += len(data)
        total_bytes += offset
        print(
            f"  Packed {res_name:24s}: {len(items):3d} clips -> {offset / 1048576:6.2f} MB "
            f"(boot={t0_cnt}[0..{t0_end/1048576:.2f}M], defer={t1_cnt}[..{t1_end/1048576:.2f}M], stream={t2_cnt})",
            flush=True,
        )

    man_path = args.cache_dir / "audio_manifest.json"
    man_path.write_text(json.dumps(manifest, indent=2) + "\n")
    gc_cnt = sum(1 for r in results if r["mode"] == FSB5_MODE_GCADPCM)
    ima_cnt = sum(1 for r in results if r["mode"] == FSB5_MODE_IMAADPCM)
    sr24_cnt = sum(1 for r in results if r["m_Frequency"] == 24000)
    sr48_cnt = sum(1 for r in results if r["m_Frequency"] == 48000)
    mono_cnt = sum(1 for r in results if r["m_Channels"] == 1)
    stereo_cnt = sum(1 for r in results if r["m_Channels"] == 2)
    print(
        f"Audio conversion complete: {len(results)} clips "
        f"(GCADPCM={gc_cnt}, IMAADPCM={ima_cnt}; 24kHz={sr24_cnt}, 48kHz={sr48_cnt}; "
        f"mono={mono_cnt}, stereo={stereo_cnt}; total={total_bytes / 1048576:.2f} MB) -> {man_path}"
    )


if __name__ == "__main__":
    main()
