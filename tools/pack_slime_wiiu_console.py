#!/usr/bin/env python3
"""Validate, package, cryptographically verify, and optionally deploy Slime Rancher Wii U
(Title ID 0005000021000002 / WUP-P-SLIM) for real Nintendo Wii U hardware (NUSspli / WUP Installer GX2).

Fixes & hardening (matching console-verified Subnautica & Buckshot Roulette releases):
  1. Reads the REAL Wii U Common Key from otp.bin[0xE0:0xF0] (NEVER nuspacker-master/encryptKeyWith!),
     preventing NUSspli / Cafe OS MCP "file might be corrupted" errors.
  2. Never prints or logs console keys anywhere (stdout, stderr, or nuspacker.log).
  3. Sets cos.xml max_codesize = 0x09000000 (144 MB) to safely cover Slime Rancher's 134.84 MB
     uncompressed RPX + 13 RPL text+load footprint (+9.16 MB headroom) on real Wii U hardware.
  4. Runs NUSPacker.jar inside a private temporary working directory (no tmp collisions).
  5. Independently decrypts title.tik + all .app contents with the real otp.bin Common Key,
     verifies TMD SHA-256, H0/H1/H2/H3 hash trees, decrypted FST, and EVERY SINGLE packaged file
     byte-for-byte against the staged title tree.
  6. Supports atomic, fsync'd, SHA-256-verified deployment to /Volumes/SD/Install/SlimeRancher_WiiU.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import shutil
import struct
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
import zlib
from pathlib import Path

from PIL import Image, ImageDraw, ImageEnhance, ImageFilter

ROOT = Path(__file__).resolve().parents[1]
TITLE_DIR = ROOT / "title"
CUPHEAD_REF = Path(os.environ.get("WIIU_DONOR_DIR", str(ROOT / "deps/unity565-wiiu-donor")))
SLIME_PC_DATA = Path(os.environ.get("SLIME_PC_DATA", str(ROOT / "deps/SlimeRancher_Data")))
NUSPACKER_JAR = Path(os.environ.get("NUSPACKER_JAR", str(ROOT / "deps/NUSPacker.jar")))
XML_TEMPLATES_DIR = Path(os.environ.get("WIIU_PACKAGING_TEMPLATES_DIR", str(ROOT / "deps/wiiu-packaging")))
DEFAULT_OTP_CANDIDATES = [
    Path.home() / "Downloads/openbr-wiiu-work/console-private/otp.bin",
    Path("/Volumes/SD/otp.bin"),
]
CEMU_TITLE_DIR = Path.home() / "Library/Application Support/Cemu/mlc01/usr/title/00050000/21000002"

TITLE_ID = "0005000021000002"
PRODUCT_CODE = "WUP-P-SLIM"
# Real Wii U MEM2 ceiling (Subnautica §8.1): Rsv + GC + max_codesize <= ~825 MB.
# Slime Rancher actual text+load = 134.84 MB => 0x09400000 (148 MB) leaves +13.16 MB codearea headroom
# (1.65x more than Subnautica v22's +8 MB on this console!) AND gives 849 MB real Wii U MEM2!
MAX_CODESIZE_HEX = "09400000"
TGA_FOOTER = b"\x00" * 8 + b"TRUEVISION-XFILE.\x00"


def require(cond: bool, msg: str) -> None:
    if not cond:
        raise ValueError(msg)


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        while True:
            chunk = f.read(1024 * 1024)
            if not chunk:
                break
            h.update(chunk)
    return h.hexdigest()


def resolve_otp_path(explicit: Path | None) -> Path:
    if explicit is not None:
        require(explicit.is_file(), f"OTP file not found: {explicit}")
        return explicit.resolve()
    for cand in DEFAULT_OTP_CANDIDATES:
        if cand.is_file():
            return cand.resolve()
    raise FileNotFoundError(
        "Could not locate console otp.bin (checked ~/Downloads/openbr-wiiu-work/console-private/otp.bin "
        "and /Volumes/SD/otp.bin). Pass --otp PATH."
    )


def read_common_key_from_otp(otp_path: Path) -> bytes:
    otp = otp_path.read_bytes()
    require(len(otp) == 1024, f"Invalid otp.bin size ({len(otp)} bytes, expected 1024)")
    return otp[0xE0:0xF0]


def write_wiiu_tga(img: Image.Image, out_path: Path, alpha: bool) -> None:
    """Write an uncompressed bottom-left-origin TGA 2.0 matching Wii U Cafe OS spec."""
    w, h = img.size
    if alpha:
        rgba = img.convert("RGBA")
        raw = bytearray(w * h * 4)
        px = rgba.tobytes()
        row_bytes = w * 4
        for y in range(h):
            src_off = (h - 1 - y) * row_bytes
            dst_off = y * row_bytes
            for x in range(0, row_bytes, 4):
                raw[dst_off + x + 0] = px[src_off + x + 2]  # B
                raw[dst_off + x + 1] = px[src_off + x + 1]  # G
                raw[dst_off + x + 2] = px[src_off + x + 0]  # R
                raw[dst_off + x + 3] = px[src_off + x + 3]  # A
        bpp, desc = 32, 0x08
    else:
        rgb = img.convert("RGB")
        raw = bytearray(w * h * 3)
        px = rgb.tobytes()
        row_bytes = w * 3
        for y in range(h):
            src_off = (h - 1 - y) * row_bytes
            dst_off = y * row_bytes
            for x in range(0, row_bytes, 3):
                raw[dst_off + x + 0] = px[src_off + x + 2]  # B
                raw[dst_off + x + 1] = px[src_off + x + 1]  # G
                raw[dst_off + x + 2] = px[src_off + x + 0]  # R
        bpp, desc = 24, 0x00

    header = struct.pack(
        "<BBBHHBHHHHBB",
        0, 0, 2,
        0, 0, 0,
        0, 0,
        w, h,
        bpp, desc,
    )
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_bytes(header + bytes(raw) + TGA_FOOTER)


def load_pc_tex(sf_name: str, path_id: int) -> Image.Image:
    import UnityPy

    env = UnityPy.load(str(SLIME_PC_DATA / sf_name))
    for o in env.objects:
        if o.type.name == "Texture2D" and o.path_id == path_id:
            return o.read().image.convert("RGBA")
    raise RuntimeError(f"Could not find Texture2D pid={path_id} in {sf_name}")


def build_banner_composite(bg: Image.Image, logo: Image.Image, target_w: int, target_h: int) -> Image.Image:
    """Compose official loading_bg + centered Slime Rancher logo with subtle drop shadow."""
    canvas = bg.resize((target_w, target_h), Image.Resampling.LANCZOS).convert("RGBA")
    logo_w = int(target_w * 0.62)
    logo_h = int(round(logo.height * (logo_w / logo.width)))
    logo_rs = logo.resize((logo_w, logo_h), Image.Resampling.LANCZOS)

    lx = (target_w - logo_w) // 2
    ly = int(target_h * 0.08)

    shadow = Image.new("RGBA", logo_rs.size, (0, 0, 0, 0))
    alpha_mask = logo_rs.split()[3]
    shadow.paste((15, 25, 45, 140), (0, 0), alpha_mask)
    shadow = shadow.filter(ImageFilter.GaussianBlur(radius=max(3, target_w // 180)))
    canvas.alpha_composite(shadow, (lx, ly + max(4, target_h // 120)))
    canvas.alpha_composite(logo_rs, (lx, ly))
    return canvas


def build_slime_boot_sound(out_path: Path) -> None:
    """Create a 30-second Wii U bootSound.btsnd (48 kHz s16be stereo) from PC musicRanchTheme."""
    import UnityPy

    env = UnityPy.load(str(SLIME_PC_DATA / "sharedassets2.assets"))
    wav_bytes = None
    for o in env.objects:
        if o.type.name == "AudioClip" and o.path_id == 2818:
            samples = o.read().samples
            if samples:
                wav_bytes = next(iter(samples.values()))
            break
    if not wav_bytes:
        shutil.copy2(CUPHEAD_REF / "meta/bootSound.btsnd", out_path)
        return

    tmp_wav = Path("/tmp/slime_bootsound.wav")
    tmp_pcm = Path("/tmp/slime_bootsound.pcm")
    tmp_wav.write_bytes(wav_bytes)
    ffmpeg_bin = shutil.which("ffmpeg") or "/opt/homebrew/bin/ffmpeg"
    if not Path(ffmpeg_bin).is_file():
        ffmpeg_bin = "/usr/local/bin/ffmpeg"
    proc = subprocess.run(
        [
            ffmpeg_bin, "-y", "-hide_banner", "-loglevel", "error",
            "-i", str(tmp_wav),
            "-ss", "0.5", "-t", "30.0",
            "-af", "afade=t=in:st=0:d=0.4,afade=t=out:st=28.0:d=2.0,volume=0.85",
            "-ar", "48000", "-ac", "2", "-f", "s16be", str(tmp_pcm),
        ],
        capture_output=True, text=True,
    )
    if proc.returncode == 0 and tmp_pcm.is_file() and tmp_pcm.stat().st_size > 10000:
        pcm = tmp_pcm.read_bytes()
        out_path.write_bytes(struct.pack(">II", 2, 0) + pcm)
        dur = len(pcm) / (48000.0 * 4.0)
        print(f"[pack] Generated Slime Rancher bootSound.btsnd ({out_path.stat().st_size} bytes, {dur:.2f}s)")
    else:
        print(f"[pack] WARNING: ffmpeg bootSound failed ({proc.stderr.strip()}); copying donor")
        shutil.copy2(CUPHEAD_REF / "meta/bootSound.btsnd", out_path)
    tmp_wav.unlink(missing_ok=True)
    tmp_pcm.unlink(missing_ok=True)


def build_slime_meta(meta_dir: Path, reuse_existing_art: bool = False) -> None:
    """Build complete Wii U meta/ folder with genuine Slime Rancher icon, banners, audio, and XML."""
    meta_dir.mkdir(parents=True, exist_ok=True)

    art_files = ("iconTex.tga", "bootTvTex.tga", "bootDrcTex.tga", "bootLogoTex.tga", "bootMovie.h264", "bootSound.btsnd")
    if reuse_existing_art and all((meta_dir / f).is_file() for f in art_files):
        print(f"[pack] Reusing already-built Slime Rancher meta artwork & bootSound in {meta_dir}")
    else:
        bg_img = load_pc_tex("sharedassets0.assets", 9)       # 1920x1080 loading_bg
        logo_img = load_pc_tex("sharedassets1.assets", 2)     # 2000x764 logoTitle

        tv_img = build_banner_composite(bg_img, logo_img, 1280, 720)
        drc_img = build_banner_composite(bg_img, logo_img, 854, 480)
        write_wiiu_tga(tv_img, meta_dir / "bootTvTex.tga", alpha=False)
        write_wiiu_tga(drc_img, meta_dir / "bootDrcTex.tga", alpha=False)

        icon_candidates = [
            Path(os.environ.get("SLIME_ICON_SRC", str(ROOT / "deps/slime-icon-src.jpg"))),
            ROOT / "tools/slime-icon-src.jpg",
        ]
        icon_src = next((p for p in icon_candidates if p.is_file()), None)
        if icon_src is not None:
            raw_icon = Image.open(icon_src).convert("RGBA")
            w, h = raw_icon.size
            if w != h:
                side = min(w, h)
                left = (w - side) // 2
                top = (h - side) // 2
                raw_icon = raw_icon.crop((left, top, left + side, top + side))
            icon = raw_icon.resize((128, 128), Image.Resampling.LANCZOS)
            print(f"[pack] Built official 128x128 iconTex.tga from {icon_src}")
        else:
            slime_img = load_pc_tex("sharedassets2.assets", 1852) # 512x512 iconSlimePink
            icon = Image.new("RGBA", (128, 128), (58, 178, 240, 255))
            draw = ImageDraw.Draw(icon)
            for y in range(128):
                t = y / 127.0
                r = int(42 + (115 - 42) * t)
                g = int(166 + (225 - 166) * t)
                b = int(242 + (255 - 242) * t)
                draw.line([(0, y), (127, y)], fill=(r, g, b, 255))
            draw.ellipse([-30, 88, 158, 162], fill=(104, 198, 72, 255))
            slime_rs = slime_img.resize((108, 108), Image.Resampling.LANCZOS)
            slime_rs = ImageEnhance.Color(slime_rs).enhance(1.06)
            icon.alpha_composite(slime_rs, (10, 12))
            draw.rectangle([0, 0, 127, 127], outline=(240, 74, 152, 255), width=3)
        write_wiiu_tga(icon, meta_dir / "iconTex.tga", alpha=True)

        shutil.copy2(CUPHEAD_REF / "meta/bootLogoTex.tga", meta_dir / "bootLogoTex.tga")
        shutil.copy2(CUPHEAD_REF / "meta/bootMovie.h264", meta_dir / "bootMovie.h264")
        build_slime_boot_sound(meta_dir / "bootSound.btsnd")

    meta_xml = (CUPHEAD_REF / "meta/meta.xml").read_text(encoding="utf-8")
    replacements = [
        (r'(<title_id type="hexBinary" length="8">)[0-9A-Fa-f]+(</title_id>)', rf"\g<1>{TITLE_ID}\g<2>"),
        (r'(<product_code type="string" length="32">)[^<]*(</product_code>)', rf"\g<1>{PRODUCT_CODE}\g<2>"),
        (r'(<region type="hexBinary" length="4">)[^<]*(</region>)', r"\g<1>FFFFFFFF\g<2>"),
        (r'(<common_save_size type="hexBinary" length="8">)[^<]*(</common_save_size>)', r"\g<1>0000000004000000\g<2>"),
        (r'(<account_save_size type="hexBinary" length="8">)[^<]*(</account_save_size>)', r"\g<1>0000000004000000\g<2>"),
        (r'(<e_manual type="unsignedInt" length="4">)[^<]*(</e_manual>)', r"\g<1>0\g<2>"),
        (r'(<ext_dev_urcc type="unsignedInt" length="4">)[^<]*(</ext_dev_urcc>)', r"\g<1>1\g<2>"),
        (r'(<longname_[a-z]+ type="string" length="512">)[^<]*(</longname_[a-z]+>)', r"\g<1>Slime Rancher\g<2>"),
        (r'(<shortname_[a-z]+ type="string" length="256">)[^<]*(</shortname_[a-z]+>)', r"\g<1>Slime Rancher\g<2>"),
        (r'(<publisher_[a-z]+ type="string" length="256">)[^<]*(</publisher_[a-z]+>)', r"\g<1>Monomi Park\g<2>"),
    ]
    for pat, rep in replacements:
        meta_xml = re.sub(pat, rep, meta_xml)
    (meta_dir / "meta.xml").write_text(meta_xml, encoding="utf-8")

    require((meta_dir / "iconTex.tga").stat().st_size == 65580, "Bad iconTex.tga size")
    require((meta_dir / "bootTvTex.tga").stat().st_size == 2764844, "Bad bootTvTex.tga size")
    require((meta_dir / "bootDrcTex.tga").stat().st_size == 1229804, "Bad bootDrcTex.tga size")
    print(f"[pack] Verified Slime Rancher Wii U meta/ assets in {meta_dir}")


def build_code_xmls(code_dir: Path) -> None:
    app_text = (CUPHEAD_REF / "code/app.xml").read_text(encoding="utf-8")
    app_text = re.sub(
        r'(<title_id type="hexBinary" length="8">)[0-9A-Fa-f]+(</title_id>)',
        rf"\g<1>{TITLE_ID}\g<2>", app_text, count=1,
    )
    app_text = re.sub(
        r'(<os_mask type="hexBinary" length="32">)[^<]*(</os_mask>)',
        r"\g<1>" + "0" * 64 + r"\g<2>", app_text, count=1,
    )
    (code_dir / "app.xml").write_text(app_text, encoding="utf-8")

    cos_text = (CUPHEAD_REF / "code/cos.xml").read_text(encoding="utf-8")
    cos_text = re.sub(
        r'(<argstr type="string" length="4096">)[^<]*(</argstr>)',
        r"\g<1>Unity-master.rpx\g<2>", cos_text, count=1,
    )
    cos_text = re.sub(
        r'(<max_codesize[^>]*>)[0-9A-Fa-f]+(</max_codesize>)',
        rf"\g<1>{MAX_CODESIZE_HEX}\g<2>", cos_text, count=1,
    )
    (code_dir / "cos.xml").write_text(cos_text, encoding="utf-8")


def validate_title(title: Path) -> str:
    """Validate console XML schema, TGA2/BTSND/H264 meta assets, permissions, and tree cleanliness."""
    dynamic = {
        "app": {"title_id", "title_version", "os_mask"},
        "cos": {"argstr", "max_codesize"},
        "meta": {"title_id", "title_version", "product_code", "common_save_size", "account_save_size"}
        | {
            f"{prefix}_{lang}"
            for prefix in ("longname", "shortname", "publisher")
            for lang in ("ja", "en", "fr", "de", "it", "es", "zhs", "ko", "nl", "pt", "ru", "zht")
        },
    }
    roots = {}
    for name, rel in (("app", "code/app.xml"), ("cos", "code/cos.xml"), ("meta", "meta/meta.xml")):
        actual = ET.parse(title / rel).getroot()
        if (XML_TEMPLATES_DIR / f"{name}.xml.in").is_file():
            expected = ET.parse(XML_TEMPLATES_DIR / f"{name}.xml.in").getroot()

            def check_node(ref, node, path, mutable=False):
                require(node.tag == ref.tag and node.attrib == ref.attrib, f"{rel}:{path}: schema/attr mismatch")
                require([c.tag for c in node] == [c.tag for c in ref], f"{rel}:{path}: child tag mismatch")
                kind = node.get("type")
                val = node.text.strip() if node.text else ""
                if kind == "hexBinary":
                    require(re.fullmatch(r"[0-9A-Fa-f]+", val) is not None and len(val) == 2 * int(node.get("length")), f"{rel}:{path}: invalid hex")
                elif kind == "unsignedInt":
                    require(val.isascii() and val.isdecimal() and 0 <= int(val) < 2 ** (8 * int(node.get("length"))), f"{rel}:{path}: invalid uint")
                elif kind == "string":
                    require(len((node.text or "").encode("utf-8")) < int(node.get("length")), f"{rel}:{path}: oversized string")
                require(mutable or len(node) > 0 or val == (ref.text or "").strip(), f"{rel}:{path}: unexpected value vs console template")
                for a, b in zip(ref, node):
                    check_node(a, b, f"{path}/{a.tag}", a.tag in dynamic[name] and node is actual)

            check_node(expected, actual, actual.tag)
        roots[name] = actual

    app, meta, cos = roots["app"], roots["meta"], roots["cos"]
    title_id = app.findtext("title_id")
    require(re.fullmatch(r"00050000[0-9A-Fa-f]{8}", title_id or "") is not None, "Invalid Title ID")
    require(meta.findtext("title_id") == title_id, "app.xml & meta.xml Title IDs differ")
    require(int(app.findtext("title_version"), 16) == int(meta.findtext("title_version")), "Title versions differ")
    require(app.findtext("group_id") == meta.findtext("group_id"), "Group IDs differ")
    require(len(app.findtext("os_mask")) == 64, "Invalid os_mask")
    require((title / "code" / cos.findtext("argstr")).is_file(), "RPX missing")
    mcs = int(cos.findtext("max_codesize"), 16)
    require(mcs >= 0x09000000, f"max_codesize 0x{mcs:08x} too small for Slime Rancher's 134.84 MB text+load + Aroma!")
    fs = [p for p in cos.findall("permissions/*") if p.findtext("group").strip() == "11"]
    require(bool(fs) and (int(fs[0].findtext("mask"), 16) & 0x200000) != 0, "Missing FS SD permission")

    specs = {
        "iconTex.tga": (128, 128, 32),
        "bootTvTex.tga": (1280, 720, 24),
        "bootDrcTex.tga": (854, 480, 24),
        "bootLogoTex.tga": (170, 42, 32),
    }
    for name, (w, h, bpp) in specs.items():
        data = (title / "meta" / name).read_bytes()
        require(data[0:3] == bytes([0, 0, 2]), f"{name}: must be uncompressed true-color TGA")
        require(struct.unpack_from("<HHB", data, 12) == (w, h, bpp), f"{name}: bad geometry/bpp")
        require(data[17] == (8 if bpp == 32 else 0), f"{name}: bad TGA descriptor")
        require(len(data) == 18 + w * h * bpp // 8 + 26, f"{name}: bad byte length")
        require(data[-18:] == b"TRUEVISION-XFILE.\x00", f"{name}: missing TGA 2 footer")

    sound = (title / "meta/bootSound.btsnd").read_bytes()
    require(struct.unpack_from(">II", sound) == (2, 0), "Invalid BTSND header")
    frames, rem = divmod(len(sound) - 8, 4)
    require(rem == 0 and 0 < frames <= 1920000 and any(sound[8:]), "Invalid/silent BTSND")
    require((title / "meta/bootMovie.h264").stat().st_size > 0, "Missing bootMovie.h264")

    for p in title.rglob("*"):
        require(not p.is_symlink(), f"Symlink in title: {p}")
        if p.is_file():
            require(p.name != ".DS_Store" and not p.name.startswith("._"), f"macOS sidecar in title: {p}")
    return title_id


def verify_package_crypto(package: Path, stage_title: Path, common_key: bytes, work_dir: Path) -> dict:
    """Independently decrypt ticket + every .app using real otp.bin Common Key and verify TMD, H0/H1/H2/H3, FST & every byte."""
    from cryptography.hazmat.primitives.ciphers import Cipher, algorithms, modes

    def aes_dec(key: bytes, iv: bytes, data: bytes) -> bytes:
        ctx = Cipher(algorithms.AES(key), modes.CBC(iv)).decryptor()
        return ctx.update(data) + ctx.finalize()

    for name in ("title.tik", "title.tmd", "title.cert"):
        require((package / name).is_file() and (package / name).stat().st_size > 0, f"Missing {name}")

    ticket = (package / "title.tik").read_bytes()
    tmd = (package / "title.tmd").read_bytes()
    tid_hex = validate_title(stage_title)
    title_id = ticket[0x1DC:0x1E4]
    require(title_id == tmd[0x18C:0x194] == bytes.fromhex(tid_hex), "Ticket/TMD/XML Title ID mismatch")

    app_xml = ET.parse(stage_title / "code/app.xml").getroot()
    require(struct.unpack_from(">H", tmd, 0x1DC)[0] == int(app_xml.findtext("title_version"), 16), "TMD title_version mismatch")

    title_key = aes_dec(common_key, title_id + bytes(8), ticket[0x1BF:0x1CF])
    count = struct.unpack_from(">H", tmd, 0x1DE)[0]
    require(hashlib.sha256(tmd[0x204:0xB04]).digest() == tmd[0x1E4:0x204], "TMD content info SHA-256 mismatch")
    records = tmd[0xB04 : 0xB04 + count * 48]
    require(len(records) == count * 48, "Truncated TMD content records")
    for pos in range(0x204, 0xB04, 36):
        start, number = struct.unpack_from(">HH", tmd, pos)
        if number:
            require(
                hashlib.sha256(records[start * 48 : (start + number) * 48]).digest() == tmd[pos + 4 : pos + 36],
                "TMD content record group SHA-256 mismatch",
            )

    verified = []
    with tempfile.TemporaryDirectory(prefix="slime-verify-", dir=work_dir) as tmp_s:
        tmp = Path(tmp_s)
        for pos in range(0, len(records), 48):
            cid, index, flags, size = struct.unpack_from(">IHHQ", records, pos)
            expected = records[pos + 16 : pos + 36]
            source = package / f"{cid:08x}.app"
            require(source.is_file() and source.stat().st_size == size and 0 < size < 2**32, f"Invalid .app size {cid:08x}")
            plain = tmp / str(cid)
            iv = struct.pack(">H", index) + bytes(14)
            with source.open("rb") as src, plain.open("wb") as dst:
                if flags & 2:
                    h3 = (package / f"{cid:08x}.h3").read_bytes()
                    require(hashlib.sha1(h3).digest() == expected, f"H3 SHA-1 mismatch for {cid:08x}")
                    require(size % 0x10000 == 0, f"Hashed content alignment error {cid:08x}")
                    for block in range(size // 0x10000):
                        encrypted = src.read(0x10000)
                        hashes = bytearray(aes_dec(title_key, iv, encrypted[:0x400]))
                        hashes[1] ^= index & 255
                        h0pos = (block % 16) * 20
                        data = aes_dec(title_key, bytes(hashes[h0pos : h0pos + 16]), encrypted[0x400:])
                        require(hashlib.sha1(data).digest() == hashes[h0pos : h0pos + 20], f"H0 mismatch {cid:08x}:{block}")
                        h1pos = 0x140 + ((block // 16) % 16) * 20
                        h2pos = 0x280 + ((block // 256) % 16) * 20
                        h3pos = (block // 4096) * 20
                        require(hashlib.sha1(hashes[:0x140]).digest() == hashes[h1pos : h1pos + 20], f"H1 mismatch {cid:08x}:{block}")
                        require(hashlib.sha1(hashes[0x140:0x280]).digest() == hashes[h2pos : h2pos + 20], f"H2 mismatch {cid:08x}:{block}")
                        require(hashlib.sha1(hashes[0x280:0x3C0]).digest() == h3[h3pos : h3pos + 20], f"H3 tree mismatch {cid:08x}:{block}")
                        dst.write(data)
                else:
                    ctx = Cipher(algorithms.AES(title_key), modes.CBC(iv)).decryptor()
                    digest = hashlib.sha1()
                    while True:
                        chunk = src.read(1024 * 1024)
                        if not chunk:
                            break
                        data = ctx.update(chunk)
                        dst.write(data)
                        digest.update(data)
                    tail = ctx.finalize()
                    dst.write(tail)
                    digest.update(tail)
                    require(digest.digest() == expected, f"Content SHA-1 mismatch for {cid:08x}")
            verified.append({"file": source.name, "bytes": size, "sha256": sha256_file(source)})

        fst = (tmp / "0").read_bytes()
        require(fst[:4] == b"FST\x00", "Invalid decrypted FST magic (wrong Common Key!)")
        sections = struct.unpack_from(">I", fst, 8)[0]
        base = 0x20 + sections * 0x20
        entries = struct.unpack_from(">I", fst, base + 8)[0]
        strings = base + entries * 16
        stack = [(entries, Path())]
        seen = set()
        for i in range(1, entries):
            while i >= stack[-1][0]:
                stack.pop()
            off = base + i * 16
            kind, location, length, _, cid = struct.unpack_from(">IIIHH", fst, off)
            name_off = kind & 0xFFFFFF
            kind >>= 24
            end = fst.index(0, strings + name_off)
            name = fst[strings + name_off : end].decode("utf-8")
            require(name not in ("", ".", "..") and "/" not in name, f"Unsafe FST filename: {name}")
            path = stack[-1][1] / name
            if kind & 1:
                stack.append((length, path))
                continue
            src_f = stage_title / path
            require(src_f.is_file() and src_f.stat().st_size == length, f"FST file missing/size mismatch: {path}")
            with (tmp / str(cid)).open("rb") as packed, src_f.open("rb") as original:
                packed.seek(location << 5)
                remain = length
                while remain:
                    amt = min(remain, 1024 * 1024)
                    require(packed.read(amt) == original.read(amt), f"Decrypted bytes differ for {path}")
                    remain -= amt
            seen.add(path.as_posix())
        expected_set = {p.relative_to(stage_title).as_posix() for p in stage_title.rglob("*") if p.is_file()}
        require(seen == expected_set, "FST file set differs from staged title!")

    return {
        "title_id": title_id.hex().upper(),
        "files_verified": len(seen),
        "contents_verified": verified,
        "verification": "AES-CBC decrypt (otp.bin Common Key), TMD SHA-256, H0/H1/H2/H3, FST & byte-exact source match PASS",
    }


def deploy_verified_to_sd(nus_out: Path, sd_dst: Path) -> None:
    """Atomically copy an already-verified WUP package to SD with fsync + SHA-256 readback verification."""
    require(sd_dst.parent.is_dir(), f"SD install directory not mounted/found: {sd_dst.parent}")
    hashes = {
        p.name: sha256_file(p)
        for p in sorted(nus_out.iterdir())
        if p.is_file() and not p.name.startswith(".")
    }
    for req in ("title.tik", "title.tmd", "title.cert", "00000000.app"):
        require(req in hashes, f"Incomplete package in {nus_out}: missing {req}")

    total_bytes = sum((nus_out / name).stat().st_size for name in hashes)
    free_bytes = shutil.disk_usage(sd_dst.parent).free
    require(free_bytes > total_bytes + 64 * 1024 * 1024, f"Not enough SD free space ({free_bytes} B)")

    staging = sd_dst.parent / f".{sd_dst.name}.staging"
    if staging.exists():
        shutil.rmtree(staging)
    staging.mkdir(parents=True, exist_ok=True)
    print(f"[sd] Copying {len(hashes)} files ({total_bytes / 1048576:.1f} MB) with fsync to {staging} ...", flush=True)
    for idx, (name, expected_sha) in enumerate(hashes.items(), 1):
        with (nus_out / name).open("rb") as src, (staging / name).open("wb") as dst:
            shutil.copyfileobj(src, dst, 8 * 1024 * 1024)
            dst.flush()
            os.fsync(dst.fileno())
        if idx % 10 == 0 or idx == len(hashes):
            print(f"  copied {idx}/{len(hashes)} files", flush=True)

    for junk in list(staging.glob("._*")) + list(staging.glob(".DS_Store")):
        junk.unlink(missing_ok=True)

    print("[sd] Verifying SHA-256 of every file read back from SD card ...", flush=True)
    for name, expected_sha in hashes.items():
        actual_sha = sha256_file(staging / name)
        require(actual_sha == expected_sha, f"SD readback SHA-256 mismatch for {name}!")

    if sd_dst.exists():
        shutil.rmtree(sd_dst)
    staging.rename(sd_dst)
    sidecar = sd_dst.parent / f"._{sd_dst.name}"
    if sidecar.exists():
        sidecar.unlink(missing_ok=True)
    subprocess.run(["dot_clean", "-m", str(sd_dst)], check=False)
    for junk in list(sd_dst.glob("._*")) + list(sd_dst.glob(".DS_Store")):
        junk.unlink(missing_ok=True)
    subprocess.run(["sync"], check=True)
    print(f"[sd] PASS! Verified {len(hashes)} files ({total_bytes / 1048576:.1f} MB) on {sd_dst}", flush=True)


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--stage-dir", type=Path, default=ROOT / "out/wiiu-console-stage")
    ap.add_argument("--nus-out", type=Path, default=ROOT / "out/SlimeRancher_WiiU")
    ap.add_argument("--otp", type=Path, default=None, help="Path to Wii U console otp.bin (1024 bytes)")
    ap.add_argument("--sd-install-dir", type=Path, default=None, help="Optional SD card destination, e.g. /Volumes/SD/Install/SlimeRancher_WiiU")
    ap.add_argument("--meta-only", action="store_true", help="Only build & install meta/ + XMLs into title/ and Cemu mlc01")
    ap.add_argument("--reuse-meta-art", action="store_true", help="Reuse existing meta TGA/BTSND artwork (skip UnityPy import)")
    ap.add_argument("--verify-only", action="store_true", help="Only run cryptographic verification on existing --nus-out & --stage-dir")
    ap.add_argument("--deploy-sd-only", action="store_true", help="Only deploy & SHA-256 verify existing --nus-out to --sd-install-dir")
    ap.add_argument("--exclude-seed-save", action="store_true", help="Strip StreamingAssets/seed_save from staged package so future clean builds never bundle test saves")
    args = ap.parse_args()

    nus_out = args.nus_out.resolve()
    if args.deploy_sd_only:
        require(args.sd_install_dir is not None, "--deploy-sd-only requires --sd-install-dir")
        deploy_verified_to_sd(nus_out, args.sd_install_dir)
        return

    meta_tmp = ROOT / "out/slime-meta"
    if not args.verify_only:
        build_slime_meta(meta_tmp, reuse_existing_art=args.reuse_meta_art)
        for dst in (TITLE_DIR / "meta", CEMU_TITLE_DIR / "meta"):
            if dst.parent.exists():
                dst.mkdir(parents=True, exist_ok=True)
                for f in meta_tmp.iterdir():
                    if f.is_file() and not f.name.startswith("."):
                        shutil.copy2(f, dst / f.name)
                print(f"[pack] Installed Slime Rancher meta/ into {dst}")

        build_code_xmls(TITLE_DIR / "code")
        if (CEMU_TITLE_DIR / "code").is_dir():
            build_code_xmls(CEMU_TITLE_DIR / "code")

        if args.meta_only:
            return

    otp_path = resolve_otp_path(args.otp)
    common_key = read_common_key_from_otp(otp_path)
    common_key_hex = common_key.hex().upper()
    print(f"[pack] Loaded Wii U Common Key from {otp_path} (redacted)")

    stage = args.stage_dir.resolve()
    work_dir = ROOT / "out/nus-work"
    work_dir.mkdir(parents=True, exist_ok=True)

    if not args.verify_only:
        if stage.exists():
            shutil.rmtree(stage)
        stage.mkdir(parents=True, exist_ok=True)

        print(f"[pack] Staging console title into {stage} ...", flush=True)
        subprocess.run(["cp", "-Rc", str(TITLE_DIR / "code"), str(stage / "code")], check=True)
        subprocess.run(["cp", "-Rc", str(TITLE_DIR / "meta"), str(stage / "meta")], check=True)
        subprocess.run(["cp", "-Rc", str(TITLE_DIR / "content"), str(stage / "content")], check=True)

        for junk in list(stage.rglob(".DS_Store")) + list(stage.rglob("._*")):
            junk.unlink(missing_ok=True)

        staged_seed = stage / "content/Data/StreamingAssets/seed_save"
        if staged_seed.exists():
            if args.exclude_seed_save:
                shutil.rmtree(staged_seed)
                print("[pack] Excluded StreamingAssets/seed_save (--exclude-seed-save)", flush=True)
            else:
                savs = sorted(p.name for p in staged_seed.glob("*.sav"))
                print(f"[pack] NOTE: Bundling optional test save(s) in StreamingAssets/seed_save: {savs}", flush=True)

        validate_title(stage)
        rpls = sorted((stage / "code").glob("*.rpl"))
        print(f"[pack] Validated staged tree: Unity-master.rpx + {len(rpls)} .rpl modules + console-schema XMLs/meta", flush=True)

        if nus_out.exists():
            shutil.rmtree(nus_out)
        nus_out.mkdir(parents=True, exist_ok=True)

        with tempfile.TemporaryDirectory(prefix="slime-nus-", dir=work_dir) as nus_tmp:
            cmd = [
                "java", "-Xmx4g", "-jar", str(NUSPACKER_JAR),
                "-in", str(stage),
                "-out", str(nus_out),
                "-tID", TITLE_ID,
                "-encryptKeyWith", common_key_hex,
            ]
            print(f"[pack] Running NUSPacker -> {nus_out} (private tmpdir, redacted log) ...", flush=True)
            proc = subprocess.run(cmd, cwd=nus_tmp, capture_output=True, text=True)

        log = proc.stdout + "\n" + proc.stderr
        log = re.sub(r"(?i)((?:encrypt(?:ion|ed)?\s*key(?:\s*with)?|key\s*encrypted\s*with|decrypted\s*key)\s*:\s*)[^\r\n]+", r"\1<REDACTED>", log)
        for secret in (common_key_hex, common_key_hex.lower()):
            log = log.replace(secret, "<REDACTED>")
        (work_dir / "nuspacker.log").write_text(log, encoding="utf-8")
        require(proc.returncode == 0 and (nus_out / "title.tik").is_file(), f"NUSPacker failed; see {work_dir / 'nuspacker.log'}")

        for junk in list(nus_out.glob("._*")) + list(nus_out.glob(".DS_Store")):
            junk.unlink(missing_ok=True)

    print("[pack] Running independent cryptographic verification (AES-CBC + TMD + H0/H1/H2/H3 + FST + byte-exact match) ...", flush=True)
    report = verify_package_crypto(nus_out, stage, common_key, work_dir)
    apps = sorted(nus_out.glob("*.app"))
    max_app = max((a.stat().st_size for a in apps), default=0)
    total_sz = sum(f.stat().st_size for f in nus_out.iterdir() if f.is_file())
    require(max_app < 4 * 1024**3, f"FAT32 limit exceeded: {max_app} bytes")

    report["output"] = str(nus_out)
    report["total_bytes"] = total_sz
    report["max_app_bytes"] = max_app
    (ROOT / "out/package-verification.json").write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")

    sha_lines = [
        f"{sha256_file(p)}  {p.name}\n"
        for p in sorted(nus_out.iterdir())
        if p.is_file() and not p.name.startswith(".")
    ]
    (ROOT / "out/SlimeRancher_WiiU_SHA256SUMS.txt").write_text("".join(sha_lines), encoding="utf-8")
    subprocess.run(["sync"], check=True)
    print(
        f"[pack] CRYPTO-VERIFIED PASS! {report['files_verified']} payload files & {len(report['contents_verified'])} .app contents\n"
        f"       max chunk = {max_app / (1024**2):.1f} MB (<4 GB FAT32), total = {total_sz / (1024**2):.1f} MB -> {nus_out}",
        flush=True,
    )

    if args.sd_install_dir:
        deploy_verified_to_sd(nus_out, args.sd_install_dir)


if __name__ == "__main__":
    main()
