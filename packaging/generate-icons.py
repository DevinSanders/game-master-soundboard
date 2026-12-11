#!/usr/bin/env python3
"""
Generate platform icon assets from packaging/app-icon.png (1024×1024 RGBA master).

Outputs:
  SoundBoard.UI/Assets/app-icon.ico — multi-resolution Windows / Avalonia icon
  packaging/linux/gmsoundboard.png  — 256×256 PNG for AppImage / .deb / .rpm
  packaging/macos/app-icon.icns     — multi-resolution Apple Icon

Run from the repo root:
    py packaging/generate-icons.py

Re-run any time the source icon changes; the outputs are committed to the repo
because CI image runners can't easily produce them and they shouldn't change
release-to-release.
"""

from __future__ import annotations

import io
import struct
import sys
from pathlib import Path
from PIL import Image, ImageFilter

ROOT = Path(__file__).resolve().parents[1]
SOURCE = ROOT / "packaging" / "app-icon.png"
WINDOWS_ICO = ROOT / "SoundBoard.UI" / "Assets" / "app-icon.ico"
LINUX_PNG = ROOT / "packaging" / "linux" / "gmsoundboard.png"
MACOS_ICNS = ROOT / "packaging" / "macos" / "app-icon.icns"

ICO_SIZES = [256, 128, 64, 48, 32, 24, 16]
ICNS_SIZES = [(16, 16), (32, 32), (64, 64), (128, 128), (256, 256), (512, 512), (1024, 1024)]


def square_pad(im: Image.Image) -> Image.Image:
    """Center the image on a transparent square canvas of side = max(W, H)."""
    side = max(im.width, im.height)
    if im.width == im.height:
        return im
    canvas = Image.new("RGBA", (side, side), (0, 0, 0, 0))
    canvas.paste(im, ((side - im.width) // 2, (side - im.height) // 2), im if im.mode == "RGBA" else None)
    return canvas


def build_dib_entry_bytes(im: Image.Image) -> bytes:
    """Encode an RGBA image as a Windows 32-bit BGRA DIB (XOR + 1-bit AND mask)."""
    sz = im.width
    rgba = im.convert("RGBA")
    r, g, b, a = rgba.split()

    # ICO DIBs store rows bottom-up in BGRA order, with biHeight = 2 * sz
    # (covering both the XOR color bitmap and the 1-bit AND mask).
    xor_bytes = Image.merge("RGBA", (b, g, r, a)).transpose(Image.FLIP_TOP_BOTTOM).tobytes()

    row_stride = ((sz + 31) // 32) * 4
    and_mask = bytearray(row_stride * sz)
    alpha_flipped = a.transpose(Image.FLIP_TOP_BOTTOM).tobytes()
    for y in range(sz):
        row_off = y * row_stride
        pix_off = y * sz
        for x in range(sz):
            if alpha_flipped[pix_off + x] == 0:
                and_mask[row_off + (x >> 3)] |= 0x80 >> (x & 7)

    header = struct.pack("<IiiHHIIiiII", 40, sz, sz * 2, 1, 32, 0, len(xor_bytes), 0, 0, 0, 0)
    return header + xor_bytes + bytes(and_mask)


def build_ico_bytes(im_square: Image.Image, sizes: list[int]) -> bytes:
    """Pack ICO entries in descending order: PNG for 256×256, 32-bit DIB for < 256.

    Windows Shell / Win32 HICON loaders (Explorer, shortcuts, taskbar) expect
    uncompressed DIB entries for sizes under 256×256; PNG-only small entries
    can fail or render inconsistently outside modern XAML decoders.
    """
    payloads: list[tuple[int, bytes]] = []
    for sz in sizes:
        resized = im_square.resize((sz, sz), Image.LANCZOS)
        if sz >= 256:
            buf = io.BytesIO()
            resized.save(buf, format="PNG", optimize=True)
            payloads.append((sz, buf.getvalue()))
        else:
            payloads.append((sz, build_dib_entry_bytes(resized)))

    header = struct.pack("<HHH", 0, 1, len(payloads))
    offset = 6 + 16 * len(payloads)
    directory = bytearray()
    data = bytearray()

    for sz, entry_bytes in payloads:
        dim = 0 if sz == 256 else sz
        directory += struct.pack("<BBBBHHII", dim, dim, 0, 0, 1, 32, len(entry_bytes), offset)
        data += entry_bytes
        offset += len(entry_bytes)

    return header + bytes(directory) + bytes(data)


def build_macos_dock_canvas(im_square: Image.Image) -> Image.Image:
    """Apply Big Sur+ Dock padding (856×856 on 1024×1024) with a subtle soft shadow."""
    canvas_size = 1024
    art_size = 856
    art = im_square.resize((art_size, art_size), Image.LANCZOS)
    x = (canvas_size - art_size) // 2
    y = (canvas_size - art_size) // 2

    # Soft drop shadow derived from the icon's alpha silhouette.
    alpha = art.getchannel("A")
    shadow_alpha = alpha.point(lambda p: int(p * (75 / 255)))
    shadow_layer = Image.new("RGBA", (canvas_size, canvas_size), (0, 0, 0, 0))
    shadow_fill = Image.new("RGBA", (art_size, art_size), (0, 0, 0, 255))
    shadow_fill.putalpha(shadow_alpha)
    shadow_layer.paste(shadow_fill, (x, y + 10))
    shadow_layer = shadow_layer.filter(ImageFilter.GaussianBlur(radius=14))

    fg_layer = Image.new("RGBA", (canvas_size, canvas_size), (0, 0, 0, 0))
    fg_layer.paste(art, (x, y), art)
    return Image.alpha_composite(shadow_layer, fg_layer)


def main() -> int:
    if not SOURCE.exists():
        print(f"ERROR: source icon not found at {SOURCE}", file=sys.stderr)
        return 1

    with Image.open(SOURCE) as src:
        im = src.convert("RGBA").copy()

    print(f"Source: {SOURCE.relative_to(ROOT)} ({im.width}×{im.height})")

    im_square = square_pad(im)
    if im_square.width != im.width or im_square.height != im.height:
        print(f"Padded to square: {im_square.width}×{im_square.height}")

    # ── Windows / Avalonia ICO ────────────────────────────────────────────
    WINDOWS_ICO.parent.mkdir(parents=True, exist_ok=True)
    ico_bytes = build_ico_bytes(im_square, ICO_SIZES)
    WINDOWS_ICO.write_bytes(ico_bytes)
    print(f"Wrote {WINDOWS_ICO.relative_to(ROOT)} ({WINDOWS_ICO.stat().st_size:,} bytes)")

    # ── Linux PNG ─────────────────────────────────────────────────────────
    LINUX_PNG.parent.mkdir(parents=True, exist_ok=True)
    linux_im = im_square.resize((256, 256), Image.LANCZOS)
    linux_im.save(LINUX_PNG, format="PNG", optimize=True)
    print(f"Wrote {LINUX_PNG.relative_to(ROOT)} ({LINUX_PNG.stat().st_size:,} bytes)")

    # ── macOS ICNS ────────────────────────────────────────────────────────
    MACOS_ICNS.parent.mkdir(parents=True, exist_ok=True)
    macos_source = build_macos_dock_canvas(im_square)
    macos_source.save(MACOS_ICNS, format="ICNS", sizes=ICNS_SIZES)
    print(f"Wrote {MACOS_ICNS.relative_to(ROOT)} ({MACOS_ICNS.stat().st_size:,} bytes)")

    return 0


if __name__ == "__main__":
    sys.exit(main())
