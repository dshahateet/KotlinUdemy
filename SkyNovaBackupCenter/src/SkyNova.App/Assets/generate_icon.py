#!/usr/bin/env python3
"""Generates Assets/skynova.ico (16..256 px, PNG-compressed entries) for SkyNova Backup Center.

Brand mark: rounded square with a deep-blue -> teal diagonal gradient and a white cloud-shield glyph
containing a stylized "S" stroke. Rendered at 1024 px with supersampling, then downscaled per size.

Usage:  python3 generate_icon.py            (requires Pillow)
"""
import math
import os
from PIL import Image, ImageDraw, ImageFilter

SIZES = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256]
BASE = 1024
TOP = (11, 47, 120)      # deep blue
BOTTOM = (0, 168, 168)   # teal


def lerp(a, b, t):
    return tuple(int(round(a[i] + (b[i] - a[i]) * t)) for i in range(3))


def gradient(size):
    img = Image.new("RGB", (size, size))
    px = img.load()
    for y in range(size):
        for x in range(size):
            t = (x * 0.35 + y * 0.65) / size
            px[x, y] = lerp(TOP, BOTTOM, max(0.0, min(1.0, t)))
    return img


def rounded_mask(size, radius):
    m = Image.new("L", (size, size), 0)
    ImageDraw.Draw(m).rounded_rectangle((0, 0, size - 1, size - 1), radius=radius, fill=255)
    return m


def shield_points(cx, top, w, h, steps=60):
    """Shield outline: straight top, vertical sides for the upper half, then curving to a point."""
    left, right = cx - w / 2, cx + w / 2
    shoulder = top + h * 0.45
    pts = [(left, top), (right, top), (right, shoulder)]
    for i in range(1, steps + 1):
        t = i / steps
        pts.append((right - (w / 2) * (t ** 2), shoulder + (h * 0.55) * t))
    for i in range(steps - 1, 0, -1):
        t = i / steps
        pts.append((left + (w / 2) * (t ** 2), shoulder + (h * 0.55) * t))
    pts.append((left, shoulder))
    return pts


def draw_mark(size):
    s = size
    bg = gradient(s).convert("RGBA")
    mask = rounded_mask(s, int(s * 0.22))
    icon = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    icon.paste(bg, (0, 0), mask)

    glyph = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    d = ImageDraw.Draw(glyph)
    cx = s / 2
    # cloud bumps above the shield
    r1, r2 = s * 0.10, s * 0.13
    d.ellipse((cx - s * 0.17 - r1, s * 0.27 - r1, cx - s * 0.17 + r1, s * 0.27 + r1), fill=(255, 255, 255, 255))
    d.ellipse((cx + s * 0.04 - r2, s * 0.23 - r2, cx + s * 0.04 + r2, s * 0.23 + r2), fill=(255, 255, 255, 255))
    d.ellipse((cx + s * 0.22 - r1 * 0.8, s * 0.29 - r1 * 0.8, cx + s * 0.22 + r1 * 0.8, s * 0.29 + r1 * 0.8), fill=(255, 255, 255, 255))
    d.polygon(shield_points(cx, s * 0.28, s * 0.62, s * 0.58), fill=(255, 255, 255, 255))

    # stylized "S" cut out of the shield using the gradient colour
    sw = max(2, int(s * 0.075))
    sd = ImageDraw.Draw(glyph)
    col = (*lerp(TOP, BOTTOM, 0.45), 255)
    box_w = s * 0.26
    top_box = (cx - box_w / 2, s * 0.36, cx + box_w / 2, s * 0.36 + box_w * 0.8)
    bot_box = (cx - box_w / 2, s * 0.36 + box_w * 0.8 - sw, cx + box_w / 2, s * 0.36 + box_w * 1.6 - sw)
    # PIL arcs run clockwise from 3 o'clock: upper bowl opens to the right, lower bowl opens to the left.
    sd.arc(top_box, start=90, end=330, fill=col, width=sw)
    sd.arc(bot_box, start=-90, end=150, fill=col, width=sw)

    icon = Image.alpha_composite(icon, glyph)
    # keep the glyph inside the rounded square
    out = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    out.paste(icon, (0, 0), mask)
    return out


def main():
    here = os.path.dirname(os.path.abspath(__file__))
    master = draw_mark(BASE)
    images = [master.resize((n, n), Image.LANCZOS) for n in SIZES]
    target = os.path.join(here, "skynova.ico")
    images[-1].save(target, format="ICO", sizes=[(n, n) for n in SIZES], append_images=images[:-1])
    print("wrote", target)


if __name__ == "__main__":
    main()
