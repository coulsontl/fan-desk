#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Build the FanDesk icon assets from the master artwork.

The master artwork is a rounded-square fan icon rendered on a pure white
background.  This script:

1. flood-fills the white background from the image border (connected region
   only, so white highlights inside the icon stay opaque);
2. extracts the tight 1:1 rounded-square bounds;
3. rebuilds a smooth anti-aliased alpha edge from that mask and removes the
   white edge contamination;
4. pads the artwork with a small safe margin and writes:

   assets/icon-256.png
   web/icon.png
   FanDesk.ico           (PNG frames: 16, 24, 32, 48, 64, 128, 256)

Usage:
    python scripts/make_icon.py [--source PATH]
"""

import argparse
import os
import struct
import sys
from collections import deque
from io import BytesIO

from PIL import Image, ImageFilter

REPO_ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
DEFAULT_SOURCE = os.path.join(REPO_ROOT, "assets", "icon-master.png")
ICO_SIZES = (16, 24, 32, 48, 64, 128, 256)
SAFE_MARGIN_RATIO = 0.04
BACKGROUND_MIN_CHANNEL = 244
BACKGROUND_MAX_CHROMA = 14


def is_background_pixel(pixel):
    """True for the near-white JPEG background (neutral, very bright)."""
    red, green, blue = pixel[0], pixel[1], pixel[2]
    return (
        min(red, green, blue) >= BACKGROUND_MIN_CHANNEL
        and max(red, green, blue) - min(red, green, blue) <= BACKGROUND_MAX_CHROMA
    )


def build_background_mask(image):
    """Flood fill the outer white background from every border pixel.

    Returns a bytearray where 1 means "outside the icon".  Only background
    pixels connected to the image border are marked, so white highlights
    inside the icon can never be removed.
    """
    width, height = image.size
    pixels = image.load()
    outside = bytearray(width * height)
    queue = deque()

    def push_if_background(x, y):
        index = y * width + x
        if not outside[index] and is_background_pixel(pixels[x, y]):
            outside[index] = 1
            queue.append((x, y))

    for x in range(width):
        push_if_background(x, 0)
        push_if_background(x, height - 1)
    for y in range(height):
        push_if_background(0, y)
        push_if_background(width - 1, y)

    while queue:
        x, y = queue.popleft()
        if x > 0:
            push_if_background(x - 1, y)
        if x + 1 < width:
            push_if_background(x + 1, y)
        if y > 0:
            push_if_background(x, y - 1)
        if y + 1 < height:
            push_if_background(x, y + 1)

    return outside


def find_icon_bounds(outside_mask, width, height):
    """Tight bounding box of pixels that are not background."""
    min_x, min_y, max_x, max_y = width, height, -1, -1
    for y in range(height):
        row_offset = y * width
        for x in range(width):
            if not outside_mask[row_offset + x]:
                if x < min_x:
                    min_x = x
                if x > max_x:
                    max_x = x
                if y < min_y:
                    min_y = y
                if y > max_y:
                    max_y = y
    if max_x < 0:
        raise RuntimeError("未在源图中找到图标主体，请检查输入图片。")
    return min_x, min_y, max_x, max_y


def smooth_alpha_from_mask(binary_mask):
    """Turn a hard 0/255 mask into a softly anti-aliased alpha channel."""
    blurred = binary_mask.filter(ImageFilter.GaussianBlur(radius=1.0))
    # Sharpen the falloff back to roughly 1.2 px while keeping it smooth.
    lookup = []
    for value in range(256):
        normalized = value / 255.0
        alpha = (normalized - 0.5) * 2.0 + 0.5
        if alpha < 0.0:
            alpha = 0.0
        elif alpha > 1.0:
            alpha = 1.0
        lookup.append(int(round(alpha * 255.0)))
    return blurred.point(lookup)


def remove_white_fringe(rgb_image, alpha_image):
    """Un-blend edge pixels from the white background (only where 0 < a < 255)."""
    width, height = rgb_image.size
    rgb_pixels = rgb_image.load()
    alpha_pixels = alpha_image.load()
    for y in range(height):
        for x in range(width):
            alpha = alpha_pixels[x, y]
            if alpha == 0 or alpha == 255:
                continue
            ratio = alpha / 255.0
            red, green, blue = rgb_pixels[x, y]
            red = int(round((red - 255.0 * (1.0 - ratio)) / ratio))
            green = int(round((green - 255.0 * (1.0 - ratio)) / ratio))
            blue = int(round((blue - 255.0 * (1.0 - ratio)) / ratio))
            rgb_pixels[x, y] = (
                max(0, min(255, red)),
                max(0, min(255, green)),
                max(0, min(255, blue)),
            )


def extract_master(source_path):
    """Return a square RGBA icon with a transparent, anti-aliased edge."""
    image = Image.open(source_path).convert("RGB")
    width, height = image.size
    outside = build_background_mask(image)

    min_x, min_y, max_x, max_y = find_icon_bounds(outside, width, height)
    box_width = max_x - min_x + 1
    box_height = max_y - min_y + 1
    if abs(box_width - box_height) > 2:
        raise RuntimeError(
            "图标主体不是正方形：{0}x{1}".format(box_width, box_height)
        )

    binary_mask = Image.new("L", (width, height), 0)
    mask_pixels = binary_mask.load()
    for y in range(height):
        row_offset = y * width
        for x in range(width):
            if not outside[row_offset + x]:
                mask_pixels[x, y] = 255

    alpha = smooth_alpha_from_mask(binary_mask)

    rgb_crop = image.crop((min_x, min_y, max_x + 1, max_y + 1))
    alpha_crop = alpha.crop((min_x, min_y, max_x + 1, max_y + 1))
    remove_white_fringe(rgb_crop, alpha_crop)

    rgba = rgb_crop.convert("RGBA")
    rgba.putalpha(alpha_crop)
    return rgba, (min_x, min_y, max_x, max_y)


def add_safe_margin(master):
    """Pad the icon with a transparent safe margin (4% on every side)."""
    size = master.size[0]
    canvas_size = int(round(size / (1.0 - SAFE_MARGIN_RATIO * 2.0)))
    offset = (canvas_size - size) // 2
    canvas = Image.new("RGBA", (canvas_size, canvas_size), (0, 0, 0, 0))
    canvas.paste(master, (offset, offset), master)
    return canvas


def write_png(image, path):
    directory = os.path.dirname(path)
    if not os.path.isdir(directory):
        os.makedirs(directory)
    image.save(path, format="PNG", optimize=True)


def write_ico(padded_master, path):
    """Write a multi-size ICO using PNG-compressed frames."""
    frames = []
    for size in ICO_SIZES:
        frame = padded_master.resize((size, size), Image.LANCZOS)
        buffer = BytesIO()
        frame.save(buffer, format="PNG", optimize=True)
        frames.append(buffer.getvalue())

    header = struct.pack("<HHH", 0, 1, len(ICO_SIZES))
    entries = bytearray()
    data_offset = 6 + 16 * len(ICO_SIZES)
    for size, frame_data in zip(ICO_SIZES, frames):
        dimension = 0 if size >= 256 else size
        entries += struct.pack(
            "<BBBBHHII",
            dimension,
            dimension,
            0,
            0,
            1,
            32,
            len(frame_data),
            data_offset,
        )
        data_offset += len(frame_data)

    with open(path, "wb") as file_handle:
        file_handle.write(header)
        file_handle.write(entries)
        for frame_data in frames:
            file_handle.write(frame_data)


def main():
    parser = argparse.ArgumentParser(description="生成 FanDesk 图标资产")
    parser.add_argument("--source", default=DEFAULT_SOURCE, help="母版图片路径")
    args = parser.parse_args()

    if not os.path.isfile(args.source):
        print("找不到母版图片: " + args.source, file=sys.stderr)
        print(
            "请把母版图放到默认路径（见上），可用 --source 指定母版图路径。",
            file=sys.stderr,
        )
        return 1

    master, bounds = extract_master(args.source)
    padded = add_safe_margin(master)
    icon_256 = padded.resize((256, 256), Image.LANCZOS)

    assets_png = os.path.join(REPO_ROOT, "assets", "icon-256.png")
    web_png = os.path.join(REPO_ROOT, "web", "icon.png")
    ico_path = os.path.join(REPO_ROOT, "FanDesk.ico")

    write_png(icon_256, assets_png)
    write_png(icon_256, web_png)
    write_ico(padded, ico_path)

    print("母版裁剪范围: {0}".format(bounds))
    print("输出 PNG: {0} (256x256 RGBA)".format(assets_png))
    print("输出 PNG: {0} (256x256 RGBA)".format(web_png))
    print("输出 ICO: {0} (尺寸 {1})".format(ico_path, ", ".join(str(s) for s in ICO_SIZES)))
    return 0


if __name__ == "__main__":
    sys.exit(main())
