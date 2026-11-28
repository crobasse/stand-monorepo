#!/usr/bin/env python3
"""Camera simulator for Photo Stand (IngestSvc -> S3 -> JobSvc -> Gallery).

Generates realistic high-resolution JPEG photos (landscape 1800x1200, portrait
1200x1800, or EXIF-rotated), copies existing photos from a folder, or injects
corrupt files into the capture watch directory, with optional end-to-end
verification against processed/failed directories and JobSvc's /photos API.
"""

from __future__ import annotations

import argparse
import datetime as dt
import json
import math
import os
import shutil
import struct
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path
from typing import Any

try:
    from PIL import Image, ImageDraw, ImageFont

    HAS_PILLOW = True
except ImportError:
    HAS_PILLOW = False


# ---------------------------------------------------------------------------
# Minimal ITU-T T.81 Annex K Huffman tables for zero-dependency JPEG fallback
# ---------------------------------------------------------------------------

_DC_LUMA_BITS = bytes([0, 1, 5, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0])
_DC_LUMA_VALS = bytes([0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11])

_DC_CHROMA_BITS = bytes([0, 3, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0])
_DC_CHROMA_VALS = bytes([0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11])

# Only EOB (0x00) is needed for DC-only AC scans, using canonical Annex K tables
_AC_LUMA_BITS = bytes([0, 2, 1, 3, 3, 2, 4, 3, 5, 5, 4, 4, 0, 0, 1, 125])
_AC_LUMA_VALS = bytes(
    [
        0x01, 0x02, 0x03, 0x00, 0x04, 0x11, 0x05, 0x12, 0x21, 0x31, 0x41, 0x06,
        0x13, 0x51, 0x61, 0x07, 0x22, 0x71, 0x14, 0x32, 0x81, 0x91, 0xA1, 0x08,
        0x23, 0x42, 0xB1, 0xC1, 0x15, 0x52, 0xD1, 0xF0, 0x24, 0x33, 0x62, 0x72,
        0x82, 0x09, 0x0A, 0x16, 0x17, 0x18, 0x19, 0x1A, 0x25, 0x26, 0x27, 0x28,
        0x29, 0x2A, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3A, 0x43, 0x44, 0x45,
        0x46, 0x47, 0x48, 0x49, 0x4A, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59,
        0x5A, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6A, 0x73, 0x74, 0x75,
        0x76, 0x77, 0x78, 0x79, 0x7A, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89,
        0x8A, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9A, 0xA2, 0xA3,
        0xA4, 0xA5, 0xA6, 0xA7, 0xA8, 0xA9, 0xAA, 0xB2, 0xB3, 0xB4, 0xB5, 0xB6,
        0xB7, 0xB8, 0xB9, 0xBA, 0xC2, 0xC3, 0xC4, 0xC5, 0xC6, 0xC7, 0xC8, 0xC9,
        0xCA, 0xD2, 0xD3, 0xD4, 0xD5, 0xD6, 0xD7, 0xD8, 0xD9, 0xDA, 0xE1, 0xE2,
        0xE3, 0xE4, 0xE5, 0xE6, 0xE7, 0xE8, 0xE9, 0xEA, 0xF1, 0xF2, 0xF3, 0xF4,
        0xF5, 0xF6, 0xF7, 0xF8, 0xF9, 0xFA,
    ]
)

_AC_CHROMA_BITS = bytes([0, 2, 1, 2, 4, 4, 3, 4, 7, 5, 4, 4, 0, 1, 2, 119])
_AC_CHROMA_VALS = bytes(
    [
        0x00, 0x01, 0x02, 0x03, 0x11, 0x04, 0x05, 0x21, 0x31, 0x06, 0x12, 0x41,
        0x51, 0x07, 0x61, 0x71, 0x13, 0x22, 0x32, 0x81, 0x08, 0x14, 0x42, 0x91,
        0xA1, 0xB1, 0xC1, 0x09, 0x23, 0x33, 0x52, 0xF0, 0x15, 0x62, 0x72, 0xD1,
        0x0A, 0x16, 0x24, 0x34, 0xE1, 0x25, 0xF1, 0x17, 0x18, 0x19, 0x1A, 0x26,
        0x27, 0x28, 0x29, 0x2A, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3A, 0x43, 0x44,
        0x45, 0x46, 0x47, 0x48, 0x49, 0x4A, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58,
        0x59, 0x5A, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6A, 0x73, 0x74,
        0x75, 0x76, 0x77, 0x78, 0x79, 0x7A, 0x82, 0x83, 0x84, 0x85, 0x86, 0x87,
        0x88, 0x89, 0x8A, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9A,
        0xA2, 0xA3, 0xA4, 0xA5, 0xA6, 0xA7, 0xA8, 0xA9, 0xAA, 0xB2, 0xB3, 0xB4,
        0xB5, 0xB6, 0xB7, 0xB8, 0xB9, 0xBA, 0xC2, 0xC3, 0xC4, 0xC5, 0xC6, 0xC7,
        0xC8, 0xC9, 0xCA, 0xD2, 0xD3, 0xD4, 0xD5, 0xD6, 0xD7, 0xD8, 0xD9, 0xDA,
        0xE2, 0xE3, 0xE4, 0xE5, 0xE6, 0xE7, 0xE8, 0xE9, 0xEA, 0xF2, 0xF3, 0xF4,
        0xF5, 0xF6, 0xF7, 0xF8, 0xF9, 0xFA,
    ]
)


def _build_huffman_map(bits: bytes, vals: bytes) -> dict[int, tuple[int, int]]:
    table: dict[int, tuple[int, int]] = {}
    code = 0
    idx = 0
    for length in range(1, 17):
        count = bits[length - 1]
        for _ in range(count):
            table[vals[idx]] = (code, length)
            code += 1
            idx += 1
        code <<= 1
    return table


_DC_LUMA_MAP = _build_huffman_map(_DC_LUMA_BITS, _DC_LUMA_VALS)
_DC_CHROMA_MAP = _build_huffman_map(_DC_CHROMA_BITS, _DC_CHROMA_VALS)
_AC_LUMA_EOB = _build_huffman_map(_AC_LUMA_BITS, _AC_LUMA_VALS)[0x00]
_AC_CHROMA_EOB = _build_huffman_map(_AC_CHROMA_BITS, _AC_CHROMA_VALS)[0x00]


def _build_exif_orientation_app1(orientation: int) -> bytes:
    """Build a minimal valid EXIF APP1 segment containing only the Orientation tag."""
    # Little-endian TIFF header ("II", 42, IFD0 offset=8) + 1 entry (0x0112 SHORT) + next IFD=0
    tiff = bytearray()
    tiff += b"II"
    tiff += struct.pack("<HI", 42, 8)
    tiff += struct.pack("<H", 1)
    tiff += struct.pack("<HHII", 0x0112, 3, 1, orientation)
    tiff += struct.pack("<I", 0)
    payload = b"Exif\x00\x00" + bytes(tiff)
    return b"\xff\xe1" + struct.pack(">H", len(payload) + 2) + payload


def generate_jpeg_stdlib(
    width: int,
    height: int,
    shot_index: int,
    exif_orientation: int | None = None,
) -> bytes:
    """Generate a valid baseline YCbCr JPEG without any third-party libraries.

    Uses DC-only 8x8 MCUs (Q=8) to paint a vivid multi-hue gradient + border frame
    that varies visibly with every shot_index.
    """
    if width % 8 != 0 or height % 8 != 0:
        raise ValueError("Width and height must be multiples of 8 for stdlib JPEG generation.")

    cols = width // 8
    rows = height // 8

    out = bytearray()
    # SOI
    out += b"\xff\xd8"
    # APP0 JFIF
    jfif = b"JFIF\x00\x01\x01\x00\x00\x01\x00\x01\x00\x00"
    out += b"\xff\xe0" + struct.pack(">H", len(jfif) + 2) + jfif
    # Optional APP1 EXIF Orientation
    if exif_orientation is not None:
        out += _build_exif_orientation_app1(exif_orientation)

    # DQT (tables 0 and 1, all entries = 8 -> DC coeff = level - 128)
    qtable = bytes([8] * 64)
    for table_id in (0, 1):
        seg = bytes([table_id]) + qtable
        out += b"\xff\xdb" + struct.pack(">H", len(seg) + 2) + seg

    # SOF0 (Baseline DCT, 8-bit, 3 components 4:4:4)
    sof = struct.pack(">BHHB", 8, height, width, 3)
    sof += bytes([1, 0x11, 0, 2, 0x11, 1, 3, 0x11, 1])
    out += b"\xff\xc0" + struct.pack(">H", len(sof) + 2) + sof

    # DHT
    for tc_th, bits, vals in (
        (0x00, _DC_LUMA_BITS, _DC_LUMA_VALS),
        (0x01, _DC_CHROMA_BITS, _DC_CHROMA_VALS),
        (0x10, _AC_LUMA_BITS, _AC_LUMA_VALS),
        (0x11, _AC_CHROMA_BITS, _AC_CHROMA_VALS),
    ):
        seg = bytes([tc_th]) + bits + vals
        out += b"\xff\xc4" + struct.pack(">H", len(seg) + 2) + seg

    # SOS
    sos = bytes([3, 1, 0x00, 2, 0x11, 3, 0x11, 0, 63, 0])
    out += b"\xff\xda" + struct.pack(">H", len(sos) + 2) + sos

    # Entropy-coded scan data
    scan = bytearray()
    bit_buf = 0
    bit_count = 0

    def write_bits(code: int, length: int) -> None:
        nonlocal bit_buf, bit_count
        bit_buf = (bit_buf << length) | code
        bit_count += length
        while bit_count >= 8:
            bit_count -= 8
            byte = (bit_buf >> bit_count) & 0xFF
            scan.append(byte)
            if byte == 0xFF:
                scan.append(0x00)
        bit_buf &= (1 << bit_count) - 1

    def write_dc(diff: int, dc_map: dict[int, tuple[int, int]], eob: tuple[int, int]) -> None:
        if diff == 0:
            code, length = dc_map[0]
            write_bits(code, length)
        else:
            abs_d = abs(diff)
            cat = abs_d.bit_length()
            code, length = dc_map[cat]
            write_bits(code, length)
            val = diff if diff > 0 else (diff + (1 << cat) - 1)
            write_bits(val, cat)
        write_bits(eob[0], eob[1])

    prev_y = 0
    prev_cb = 0
    prev_cr = 0
    hue_shift = (shot_index * 53) % 360

    for by in range(rows):
        v = by / max(rows - 1, 1)
        is_border_y = by < 4 or by >= rows - 4
        for bx in range(cols):
            u = bx / max(cols - 1, 1)
            is_border = is_border_y or bx < 4 or bx >= cols - 4
            if is_border:
                r, g, b = 235, 235, 240
            elif abs(u - 0.5) < 0.008 or abs(v - 0.5) < 0.012:
                r, g, b = 250, 210, 80
            else:
                angle = math.radians(hue_shift + u * 160.0 + v * 90.0)
                r = int(128 + 95 * math.sin(angle))
                g = int(128 + 95 * math.sin(angle + 2.094))
                b = int(128 + 95 * math.sin(angle + 4.188))

            y_val = max(0, min(255, int(0.299 * r + 0.587 * g + 0.114 * b))) - 128
            cb_val = max(0, min(255, int(128 - 0.168736 * r - 0.331264 * g + 0.5 * b))) - 128
            cr_val = max(0, min(255, int(128 + 0.5 * r - 0.418688 * g - 0.081312 * b))) - 128

            write_dc(y_val - prev_y, _DC_LUMA_MAP, _AC_LUMA_EOB)
            write_dc(cb_val - prev_cb, _DC_CHROMA_MAP, _AC_CHROMA_EOB)
            write_dc(cr_val - prev_cr, _DC_CHROMA_MAP, _AC_CHROMA_EOB)
            prev_y, prev_cb, prev_cr = y_val, cb_val, cr_val

    if bit_count > 0:
        pad = 8 - bit_count
        write_bits((1 << pad) - 1, pad)

    out += scan
    # EOI
    out += b"\xff\xd9"
    return bytes(out)


def generate_jpeg_pillow(
    width: int,
    height: int,
    shot_index: int,
    stand_id: str,
    orientation_label: str,
    exif_orientation: int | None = None,
) -> bytes:
    """Generate a high-resolution studio test card JPEG using Pillow."""
    import io

    hue_shift = (shot_index * 57) % 360
    c1 = (
        int(95 + 75 * math.sin(math.radians(hue_shift))),
        int(95 + 75 * math.sin(math.radians(hue_shift + 120))),
        int(95 + 75 * math.sin(math.radians(hue_shift + 240))),
    )
    c2 = (
        int(135 + 80 * math.sin(math.radians(hue_shift + 70))),
        int(135 + 80 * math.sin(math.radians(hue_shift + 190))),
        int(135 + 80 * math.sin(math.radians(hue_shift + 310))),
    )

    # Render fast gradient at 1/4 scale then upscale smoothly
    small_w, small_h = width // 4, height // 4
    img = Image.new("RGB", (small_w, small_h))
    px = img.load()
    for y in range(small_h):
        fy = y / max(small_h - 1, 1)
        for x in range(small_w):
            fx = x / max(small_w - 1, 1)
            t = 0.5 * (fx + fy)
            px[x, y] = (
                int(c1[0] * (1 - t) + c2[0] * t),
                int(c1[1] * (1 - t) + c2[1] * t),
                int(c1[2] * (1 - t) + c2[2] * t),
            )
    img = img.resize((width, height), Image.Resampling.BILINEAR)
    draw = ImageDraw.Draw(img)

    # Outer safe-area frame + center crosshair
    margin = 48
    draw.rectangle([margin, margin, width - margin, height - margin], outline=(255, 255, 255), width=6)
    cx, cy = width // 2, height // 2
    draw.line([(cx - 90, cy), (cx + 90, cy)], fill=(255, 230, 120), width=4)
    draw.line([(cx, cy - 90), (cx, cy + 90)], fill=(255, 230, 120), width=4)
    draw.ellipse([cx - 60, cy - 60, cx + 60, cy + 60], outline=(255, 230, 120), width=4)

    # Color calibration strip at top
    swatches = [
        (235, 64, 52),
        (242, 169, 59),
        (76, 175, 80),
        (33, 150, 243),
        (156, 39, 176),
        (245, 245, 245),
        (28, 28, 30),
    ]
    sw_w = (width - 2 * margin - 40) // len(swatches)
    for idx, color in enumerate(swatches):
        x0 = margin + 20 + idx * sw_w
        draw.rectangle([x0, margin + 20, x0 + sw_w - 8, margin + 76], fill=color, outline=(255, 255, 255), width=2)

    # Metadata card in the center-top area (leaving bottom corners clear for watermarks)
    now_str = dt.datetime.now(dt.timezone.utc).strftime("%Y-%m-%d %H:%M:%S UTC")
    card_w = min(width - 160, 960)
    card_h = 260
    card_x0 = (width - card_w) // 2
    card_y0 = int(height * 0.28)
    draw.rounded_rectangle(
        [card_x0, card_y0, card_x0 + card_w, card_y0 + card_h],
        radius=24,
        fill=(18, 20, 26),
        outline=(255, 255, 255),
        width=4,
    )

    try:
        font_title = ImageFont.load_default(size=54)
        font_sub = ImageFont.load_default(size=32)
    except TypeError:
        font_title = ImageFont.load_default()
        font_sub = ImageFont.load_default()

    draw.text((card_x0 + 40, card_y0 + 36), f"MOCK CAMERA  #{shot_index:03d}", fill=(255, 255, 255), font=font_title)
    draw.text((card_x0 + 40, card_y0 + 124), f"Stand: {stand_id}   |   {width}x{height} ({orientation_label})", fill=(180, 215, 255), font=font_sub)
    draw.text((card_x0 + 40, card_y0 + 180), f"Capture: {now_str}", fill=(210, 210, 215), font=font_sub)

    buf = io.BytesIO()
    save_kwargs: dict[str, Any] = {"format": "JPEG", "quality": 92, "subsampling": 0}
    if exif_orientation is not None:
        exif = img.getexif()
        exif[0x0112] = exif_orientation
        save_kwargs["exif"] = exif.tobytes()
    img.save(buf, **save_kwargs)
    return buf.getvalue()


def create_mock_photo_bytes(
    shot_index: int,
    stand_id: str,
    orientation: str,
    force_stdlib: bool = False,
) -> tuple[bytes, str]:
    """Produce JPEG bytes and a human-readable description for a simulated shot."""
    if orientation == "auto":
        effective = "landscape" if shot_index % 2 == 1 else "portrait"
    else:
        effective = orientation

    if effective == "landscape":
        width, height, exif_orient, label = 1800, 1200, None, "landscape"
    elif effective == "portrait":
        width, height, exif_orient, label = 1200, 1800, None, "portrait"
    elif effective == "exif-rotated":
        # Stored as 1800x1200 with EXIF Orientation=6 (90° CW -> becomes 1200x1800 after AutoOrient)
        width, height, exif_orient, label = 1800, 1200, 6, "exif-rotated-90cw"
    else:
        raise ValueError(f"Unsupported orientation: {orientation}")

    if HAS_PILLOW and not force_stdlib:
        data = generate_jpeg_pillow(width, height, shot_index, stand_id, label, exif_orient)
        engine = "pillow"
    else:
        data = generate_jpeg_stdlib(width, height, shot_index, exif_orient)
        engine = "stdlib"

    return data, f"{width}x{height} {label} ({engine}, {len(data) / 1024:.1f} KiB)"


def write_photo_to_watch(
    watch_dir: Path,
    filename: str,
    data: bytes,
    slow_write_ms: int = 0,
) -> Path:
    """Write photo into watch_dir either atomically (.part -> .jpg) or progressively."""
    watch_dir.mkdir(parents=True, exist_ok=True)
    target = watch_dir / filename

    if slow_write_ms > 0:
        # Simulate a tethered camera writing directly in chunks
        chunks = 5
        chunk_size = max(1, (len(data) + chunks - 1) // chunks)
        delay_s = (slow_write_ms / 1000.0) / chunks
        with target.open("wb") as fh:
            for offset in range(0, len(data), chunk_size):
                fh.write(data[offset : offset + chunk_size])
                fh.flush()
                time.sleep(delay_s)
        return target

    tmp = watch_dir / f".{filename}.part"
    with tmp.open("wb") as fh:
        fh.write(data)
        fh.flush()
        os.fsync(fh.fileno())
    os.replace(tmp, target)
    return target


def list_source_photos(source_dir: Path) -> list[Path]:
    if not source_dir.is_dir():
        raise FileNotFoundError(f"Source directory does not exist: {source_dir}")
    photos = sorted(
        p for p in source_dir.iterdir()
        if p.is_file() and p.suffix.lower() in {".jpg", ".jpeg"}
    )
    if not photos:
        raise FileNotFoundError(f"No .jpg/.jpeg files found in {source_dir}")
    return photos


# ---------------------------------------------------------------------------
# End-to-end verification helpers
# ---------------------------------------------------------------------------

def _http_get_json(url: str, timeout: float = 5.0) -> dict[str, Any]:
    req = urllib.request.Request(url, headers={"Accept": "application/json", "User-Agent": "stand-mock-camera"})
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return json.loads(resp.read().decode("utf-8"))


def _verify_presigned_download(photo_url: str, api_url: str, timeout: float = 10.0) -> tuple[bool, str]:
    """Download the presigned thumbnail URL and assert HTTP 200 + valid JPEG magic bytes."""
    candidates: list[tuple[str, dict[str, str]]] = [(photo_url, {"User-Agent": "stand-mock-camera"})]

    # When running inside Docker (e.g. api_url=http://caddy:8080/api), presigned URLs
    # may carry PUBLIC_HOST (e.g. http://localhost/photostand/...). Add a fallback routed
    # through the api_url host with the original Host header preserved for S3 SigV4.
    parsed_photo = urllib.parse.urlparse(photo_url)
    parsed_api = urllib.parse.urlparse(api_url)
    if parsed_photo.netloc and parsed_api.netloc and parsed_photo.netloc != parsed_api.netloc:
        rewritten = urllib.parse.urlunparse(parsed_photo._replace(scheme=parsed_api.scheme, netloc=parsed_api.netloc))
        candidates.append((rewritten, {"Host": parsed_photo.netloc, "User-Agent": "stand-mock-camera"}))

    last_err = "no attempts"
    for target_url, headers in candidates:
        try:
            req = urllib.request.Request(target_url, headers=headers)
            with urllib.request.urlopen(req, timeout=timeout) as resp:
                body = resp.read()
                if resp.status != 200:
                    last_err = f"HTTP {resp.status} from {target_url}"
                    continue
                if len(body) < 3 or body[:3] != b"\xff\xd8\xff":
                    last_err = f"Response from {target_url} is not a valid JPEG ({len(body)} bytes)"
                    continue
                return True, f"HTTP 200 JPEG ({len(body) / 1024:.1f} KiB)"
        except Exception as exc:  # noqa: BLE001
            last_err = f"{target_url}: {exc}"

    return False, last_err


def snapshot_api_photos(api_url: str | None) -> set[str] | None:
    if not api_url:
        return None
    photos_url = f"{api_url.rstrip('/')}/photos?limit=50&offset=0"
    try:
        payload = _http_get_json(photos_url)
        return {entry["key"] for entry in payload.get("photos", []) if isinstance(entry, dict) and "key" in entry}
    except Exception as exc:  # noqa: BLE001
        print(f"  [WARN] Impossible de joindre {photos_url} avant capture : {exc}", file=sys.stderr)
        return None


def _find_matching_files(directory: Path, stem: str, existing: set[str]) -> list[Path]:
    if not directory.is_dir():
        return []
    matches: list[Path] = []
    for entry in directory.iterdir():
        if not entry.is_file() or entry.name in existing:
            continue
        if entry.stem == stem or entry.stem.startswith(f"{stem}_"):
            matches.append(entry)
    return matches


def verify_ingestion(
    capture_dir: Path,
    filename: str,
    expect_failed: bool,
    existing_processed: set[str],
    existing_failed: set[str],
    api_url: str | None,
    before_api_keys: set[str] | None,
    timeout_s: float,
) -> bool:
    """Verify filesystem transition (watch -> processed|failed) and optional API/S3 visibility."""
    watch_path = capture_dir / "watch" / filename
    processed_dir = capture_dir / "processed"
    failed_dir = capture_dir / "failed"
    stem = Path(filename).stem

    start = time.monotonic()
    deadline = start + timeout_s
    fs_ok = False
    fs_note = ""

    while time.monotonic() < deadline:
        proc_hits = _find_matching_files(processed_dir, stem, existing_processed)
        fail_hits = _find_matching_files(failed_dir, stem, existing_failed)

        if expect_failed:
            if fail_hits and not watch_path.exists():
                fs_ok = True
                fs_note = f"rejeté correctement dans failed/{fail_hits[0].name}"
                break
            if proc_hits:
                print(f"  [FAIL] Fichier corrompu accepté à tort dans processed/{proc_hits[0].name}")
                return False
        else:
            if proc_hits and not watch_path.exists():
                fs_ok = True
                fs_note = f"ingéré dans processed/{proc_hits[0].name}"
                break
            if fail_hits:
                print(f"  [FAIL] Photo valide rejetée dans failed/{fail_hits[0].name} (vérifier les logs ingest-svc)")
                return False

        time.sleep(0.25)

    if not fs_ok:
        state = "toujours présent dans watch/" if watch_path.exists() else "introuvable dans watch/, processed/ et failed/"
        print(f"  [FAIL] Timeout ({timeout_s:.0f}s) — fichier {filename} {state}. ingest-svc tourne-t-il ?")
        return False

    elapsed_ms = int((time.monotonic() - start) * 1000)
    print(f"  [OK]   Filesystem ({elapsed_ms} ms) : {fs_note}")

    if expect_failed or not api_url:
        return True

    photos_url = f"{api_url.rstrip('/')}/photos?limit=50&offset=0"
    new_entry: dict[str, Any] | None = None
    last_api_err: str | None = None

    while time.monotonic() < deadline:
        try:
            payload = _http_get_json(photos_url)
            photos = payload.get("photos", [])
            if before_api_keys is not None:
                for item in photos:
                    if isinstance(item, dict) and item.get("key") not in before_api_keys:
                        new_entry = item
                        break
            elif photos:
                new_entry = photos[0]
            if new_entry is not None:
                break
        except Exception as exc:  # noqa: BLE001
            last_api_err = str(exc)
        time.sleep(0.5)

    if new_entry is None:
        detail = f" ({last_api_err})" if last_api_err else ""
        print(f"  [FAIL] Photo absente de {photos_url} après {timeout_s:.0f}s{detail}")
        return False

    key = new_entry.get("key", "<unknown>")
    url = new_entry.get("url", "")
    print(f"  [OK]   API JobSvc : nouvelle photo détectée ({key})")

    if not url:
        print("  [FAIL] URL pré-signée vide dans la réponse /photos")
        return False

    dl_ok, dl_msg = _verify_presigned_download(url, api_url)
    if not dl_ok:
        print(f"  [FAIL] Téléchargement S3/Caddy échoué : {dl_msg}")
        return False

    print(f"  [OK]   Miniature S3/Caddy : {dl_msg}")
    return True


def parse_args(argv: list[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Simule un appareil photo pour tester l'ingestion Photo Stand (IngestSvc -> S3 -> JobSvc).",
    )
    parser.add_argument(
        "--capture-dir",
        default=os.environ.get("MOCK_CAPTURE_DIR", "/data"),
        help="Dossier racine contenant watch/, processed/ et failed/ (défaut: $MOCK_CAPTURE_DIR ou /data).",
    )
    parser.add_argument(
        "--stand-id",
        default=os.environ.get("STAND_ID", "stand-a"),
        help="Identifiant du stand inscrit sur la photo simulée (défaut: $STAND_ID ou stand-a).",
    )
    parser.add_argument(
        "--count",
        type=int,
        default=int(os.environ.get("MOCK_CAMERA_COUNT", "1")),
        help="Nombre de photos à prendre (0 = infini jusqu'à Ctrl+C, défaut: 1).",
    )
    parser.add_argument(
        "--interval",
        type=float,
        default=float(os.environ.get("MOCK_CAMERA_INTERVAL", "2")),
        help="Délai en secondes entre deux prises (défaut: 2).",
    )
    parser.add_argument(
        "--orientation",
        choices=["auto", "landscape", "portrait", "exif-rotated"],
        default=os.environ.get("MOCK_CAMERA_ORIENTATION", "auto"),
        help="Orientation des photos générées (auto alterne paysage/portrait, exif-rotated teste AutoOrient).",
    )
    parser.add_argument(
        "--from",
        dest="source_dir",
        default=os.environ.get("MOCK_CAMERA_SOURCE_DIR", "") or None,
        help="Dossier de photos .jpg/.jpeg existantes à rejouer au lieu de générer des mires.",
    )
    parser.add_argument(
        "--corrupt",
        action="store_true",
        help="Injecte un faux .jpg corrompu afin de vérifier le rejet vers failed/.",
    )
    parser.add_argument(
        "--slow-write-ms",
        type=int,
        default=0,
        help="Simule une écriture progressive (ms) sans renommage atomique.",
    )
    parser.add_argument(
        "--interactive",
        action="store_true",
        help="Mode déclencheur manuel : Entrée = photo, 'c' = fichier corrompu, 'q' = quitter.",
    )
    parser.add_argument(
        "--verify",
        action="store_true",
        default=os.environ.get("MOCK_CAMERA_VERIFY", "").lower() in {"1", "true", "yes"},
        help="Vérifie de bout en bout le déplacement dans processed/ (ou failed/) et l'apparition dans /photos.",
    )
    parser.add_argument(
        "--api-url",
        default=os.environ.get("MOCK_CAMERA_API_URL", ""),
        help="URL de base de l'API JobSvc pour --verify (ex. http://localhost/api ou http://caddy:8080/api).",
    )
    parser.add_argument(
        "--no-api-verify",
        action="store_true",
        help="Avec --verify, vérifie uniquement watch -> processed/failed sans appeler JobSvc.",
    )
    parser.add_argument(
        "--verify-timeout",
        type=float,
        default=float(os.environ.get("MOCK_CAMERA_VERIFY_TIMEOUT", "30")),
        help="Timeout de vérification par photo en secondes (défaut: 30).",
    )
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = parse_args(sys.argv[1:] if argv is None else argv)
    capture_dir = Path(args.capture_dir)
    watch_dir = capture_dir / "watch"
    processed_dir = capture_dir / "processed"
    failed_dir = capture_dir / "failed"

    watch_dir.mkdir(parents=True, exist_ok=True)
    processed_dir.mkdir(parents=True, exist_ok=True)
    failed_dir.mkdir(parents=True, exist_ok=True)

    source_photos: list[Path] | None = None
    if args.source_dir:
        source_photos = list_source_photos(Path(args.source_dir))

    api_url: str | None = None if args.no_api_verify else (args.api_url.strip() or None)

    print(
        f"[mock-camera] Stand={args.stand_id} | Watch={watch_dir} | "
        f"Moteur={'source:' + args.source_dir if args.source_dir else ('Pillow' if HAS_PILLOW else 'stdlib-JPEG')} | "
        f"Verify={'ON' if args.verify else 'OFF'}"
    )

    shot = 0
    failures = 0

    def trigger_one(corrupt: bool) -> bool:
        nonlocal shot
        shot += 1
        ts = dt.datetime.now(dt.timezone.utc).strftime("%Y%m%d_%H%M%S_%f")[:-3]
        prefix = "MOCK_CORRUPT" if corrupt else "MOCK_CAM"
        filename = f"{prefix}_{args.stand_id}_{ts}_{shot:03d}.jpg"

        existing_processed = {p.name for p in processed_dir.iterdir() if p.is_file()}
        existing_failed = {p.name for p in failed_dir.iterdir() if p.is_file()}
        before_keys = snapshot_api_photos(api_url) if (args.verify and not corrupt) else None

        if corrupt:
            data = b"NOT-A-VALID-JPEG-PAYLOAD-FOR-MOCK-CAMERA-TEST"
            desc = f"corrupt payload ({len(data)} bytes)"
        elif source_photos is not None:
            src = source_photos[(shot - 1) % len(source_photos)]
            data = src.read_bytes()
            desc = f"copie de {src.name} ({len(data) / 1024:.1f} KiB)"
        else:
            data, desc = create_mock_photo_bytes(shot, args.stand_id, args.orientation)

        dest = write_photo_to_watch(watch_dir, filename, data, slow_write_ms=args.slow_write_ms)
        mode = f"écriture lente {args.slow_write_ms}ms" if args.slow_write_ms > 0 else "atomique"
        print(f"[SHOT #{shot:03d}] Déposé ({mode}) : {dest.name} — {desc}", flush=True)

        if args.verify:
            return verify_ingestion(
                capture_dir=capture_dir,
                filename=filename,
                expect_failed=corrupt,
                existing_processed=existing_processed,
                existing_failed=existing_failed,
                api_url=api_url,
                before_api_keys=before_keys,
                timeout_s=args.verify_timeout,
            )
        return True

    try:
        if args.interactive:
            print("Mode interactif : [Entrée] = shooter | [c + Entrée] = fichier corrompu | [q + Entrée] = quitter")
            while True:
                cmd = input("> ").strip().lower()
                if cmd in {"q", "quit", "exit"}:
                    break
                ok = trigger_one(corrupt=(cmd == "c"))
                if not ok:
                    failures += 1
        else:
            remaining = args.count
            while remaining == 0 or shot < remaining:
                ok = trigger_one(corrupt=args.corrupt)
                if not ok:
                    failures += 1
                if remaining != 0 and shot >= remaining:
                    break
                if args.interval > 0:
                    time.sleep(args.interval)
    except KeyboardInterrupt:
        print("\n[mock-camera] Arrêt demandé par l'utilisateur.")

    if args.verify:
        if failures == 0:
            print(f"[mock-camera] SUCCÈS : {shot}/{shot} prise(s) validée(s) de bout en bout.")
        else:
            print(f"[mock-camera] ÉCHEC : {failures}/{shot} prise(s) en erreur.", file=sys.stderr)
    return 1 if failures > 0 else 0


if __name__ == "__main__":
    raise SystemExit(main())
