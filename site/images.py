#!/usr/bin/env python3
"""Makes the pictures of the website from lossless PNG files.

Usage: python3 site/images.py <folder with PNG files> [<assets folder>]

Every <name>.png becomes shots/<name>.webp in its full size and shots/<name>-<width>.webp for srcset; build.py finds the widths by itself.
banner.png becomes banner.webp for the README, social-preview.png stays a PNG: not every site that shows a link reads WebP.
Needs Pillow.
"""
import os
import sys
from concurrent.futures import ProcessPoolExecutor

from PIL import Image

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
# The smaller widths: of a window (wider than high) and of a phone.
WINDOW, PHONE = (640, 960, 1440), (240, 480, 720)
BANNER = 2000


def save(image, path, quality):
    image.save(path, "WEBP", quality=quality, method=6)
    return f"{os.path.basename(path)}: {image.width}x{image.height}, {os.path.getsize(path) / 1024:.0f} KB"


def smaller(image, width):
    return image.resize((width, round(image.height * width / image.width)), Image.LANCZOS)


def convert(source, assets):
    name = os.path.splitext(os.path.basename(source))[0]
    image = Image.open(source).convert("RGB")
    if name == "social-preview":
        path = os.path.join(assets, name + ".png")
        image.quantize(256, method=Image.Quantize.MEDIANCUT, dither=Image.Dither.FLOYDSTEINBERG).save(path, optimize=True)
        return [f"{name}.png: {os.path.getsize(path) / 1024:.0f} KB"]
    if name == "banner":
        return [save(smaller(image, BANNER), os.path.join(assets, "banner.webp"), 86)]
    path = os.path.join(assets, "shots", name)
    widths = WINDOW if image.width > image.height else PHONE
    return [save(image, path + ".webp", 84)] + [save(smaller(image, width), f"{path}-{width}.webp", 78) for width in widths]


def main():
    if len(sys.argv) < 2:
        sys.exit(__doc__)
    assets = sys.argv[2] if len(sys.argv) > 2 else os.path.join(ROOT, "docs", "assets")
    os.makedirs(os.path.join(assets, "shots"), exist_ok=True)
    sources = [os.path.join(sys.argv[1], file) for file in sorted(os.listdir(sys.argv[1])) if file.endswith(".png")]
    with ProcessPoolExecutor(max_workers=max(1, (os.cpu_count() or 2) // 2)) as pool:
        for lines in pool.map(convert, sources, [assets] * len(sources)):
            print("\n".join(lines))


if __name__ == "__main__":
    main()
