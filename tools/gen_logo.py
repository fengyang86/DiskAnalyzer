"""Generate the DiskAnalyzer brand mark: app icon (.ico), sidebar mark, and preview.

Design: dark "deep space console" rounded tile with a cyan→violet gauge ring
(a disk platter / scan sweep with a gap) and three ascending analysis bars.

Requires Pillow + numpy. Run from the repo root:
    python tools/gen_logo.py
Outputs:
    Assets/app.ico              multi-size Windows icon (16..256)
    Assets/app-icon-128.png     sidebar brand mark (crisp on dark)
    Assets/app-icon-256.png     high-res mark
    docs/screenshots/logo-512.png  preview for docs
"""
from __future__ import annotations

import math
import os

import numpy as np
from PIL import Image, ImageDraw, ImageFilter

SIZE = 1024
SS = 4  # supersampling factor for shape masks
W = SIZE * SS
ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))


def hex_rgb(h: str) -> tuple[int, int, int]:
    h = h.lstrip("#")
    return tuple(int(h[i : i + 2], 16) for i in (0, 2, 4))  # type: ignore[return-value]


def lerp_color(stops: list[tuple[float, tuple[int, int, int]]], t: np.ndarray) -> np.ndarray:
    """Piecewise-linear color ramp over a float array t in [0, 1] -> (..., 3)."""
    t = np.clip(t, 0.0, 1.0)
    out = np.zeros(t.shape + (3,), dtype=np.float32)
    for i in range(len(stops) - 1):
        t0, c0 = stops[i]
        t1, c1 = stops[i + 1]
        if i == 0:
            sel = t <= t1
        elif i == len(stops) - 2:
            sel = t > t0
        else:
            sel = (t > t0) & (t <= t1)
        if not np.any(sel):
            continue
        k = np.clip((t[sel] - t0) / max(1e-6, t1 - t0), 0, 1)[..., None]
        out[sel] = np.array(c0, np.float32) * (1 - k) + np.array(c1, np.float32) * k
    return out


def rounded_mask(pad: int, radius: int, inset: int = 0, width: int = 0) -> np.ndarray:
    img = Image.new("L", (W, W), 0)
    d = ImageDraw.Draw(img)
    x0 = (pad + inset) * SS
    y0 = (pad + inset) * SS
    x1 = (SIZE - pad - inset) * SS
    y1 = (SIZE - pad - inset) * SS
    if width > 0:
        d.rounded_rectangle([x0, y0, x1, y1], radius=max(1, radius - inset) * SS, outline=255, width=width * SS)
    else:
        d.rounded_rectangle([x0, y0, x1, y1], radius=radius * SS, fill=255)
    return np.asarray(img.resize((SIZE, SIZE), Image.LANCZOS), np.float32) / 255.0


def main() -> None:
    yy, xx = np.mgrid[0:SIZE, 0:SIZE].astype(np.float32)
    xn = xx / (SIZE - 1)
    yn = yy / (SIZE - 1)

    # ---------------------------------------------------------------- tile
    pad, radius = 44, 212
    tile_mask = rounded_mask(pad, radius)

    # Deep-space diagonal gradient.
    t = np.clip(xn * 0.55 + yn * 0.45, 0, 1)
    bg = lerp_color(
        [
            (0.0, (22, 36, 64)),
            (0.5, (12, 20, 36)),
            (1.0, (6, 10, 19)),
        ],
        t,
    )

    def add_glow(img: np.ndarray, cx: float, cy: float, rad: float, color: tuple[int, int, int], strength: float) -> None:
        dist = np.sqrt((xn - cx) ** 2 + (yn - cy) ** 2) / rad
        a = np.clip(1 - dist, 0, 1) ** 2 * strength
        img += a[..., None] * np.array(color, np.float32)

    add_glow(bg, 0.30, 0.24, 0.62, (34, 211, 238), 0.30)
    add_glow(bg, 0.82, 0.88, 0.62, (124, 108, 255), 0.30)
    add_glow(bg, 0.50, 0.50, 0.55, (56, 130, 255), 0.10)

    # Subtle glass highlight along the top-left inner edge.
    edge = rounded_mask(pad, radius, inset=5, width=5)
    edge_w = np.clip(1.15 - (xn * 0.45 + yn * 0.75), 0.0, 1.0)
    bg = bg * (1 - (edge * edge_w * 0.42)[..., None]) + 255.0 * (edge * edge_w * 0.42)[..., None]

    bg = np.clip(bg, 0, 255)

    # ------------------------------------------------------------- the mark
    cx, cy = 512, 486
    ring_th = 74  # stroke thickness
    ring_outer = 282
    ring_mid = ring_outer - ring_th / 2  # centerline radius
    # Narrow gap in the lower-right (PIL angles: 0° = 3 o'clock, clockwise):
    # reads as a gauge / scan sweep while staying a cohesive ring at 16px.
    gap_start, gap_end = 56.0, 91.0

    ring_ss = Image.new("L", (W, W), 0)
    dr = ImageDraw.Draw(ring_ss)

    def arc_box(r: float):
        return [(cx - r) * SS, (cy - r) * SS, (cx + r) * SS, (cy + r) * SS]

    # PIL arc draws clockwise from start to end.
    dr.arc(arc_box(ring_mid), start=gap_end, end=gap_start + 360.0, fill=255, width=int(ring_th * SS))
    # Round end caps.
    for ang in (gap_end, gap_start):
        a = math.radians(ang)
        px = cx + ring_mid * math.cos(a)
        py = cy + ring_mid * math.sin(a)
        rr = ring_th / 2
        dr.ellipse([(px - rr) * SS, (py - rr) * SS, (px + rr) * SS, (py + rr) * SS], fill=255)
    ring_a = np.asarray(ring_ss.resize((SIZE, SIZE), Image.LANCZOS), np.float32) / 255.0

    # Three ascending analysis bars inside the ring.
    bars_ss = Image.new("L", (W, W), 0)
    db = ImageDraw.Draw(bars_ss)
    bar_w = 58
    bar_gap = 34
    total_w = 3 * bar_w + 2 * bar_gap
    x0 = cx - total_w / 2
    baseline = 596
    heights = (92, 162, 232)
    for i, h in enumerate(heights):
        bx = x0 + i * (bar_w + bar_gap)
        db.rounded_rectangle(
            [bx * SS, (baseline - h) * SS, (bx + bar_w) * SS, baseline * SS],
            radius=(bar_w / 2) * SS,
            fill=255,
        )
    bars_a = np.asarray(bars_ss.resize((SIZE, SIZE), Image.LANCZOS), np.float32) / 255.0

    # Ring colour: cyan (top-left) -> blue -> violet (bottom-right).
    ring_t = np.clip(((xn - 0.22) * 0.52 + (yn - 0.14) * 0.56) / 0.72, 0, 1)
    ring_rgb = lerp_color(
        [
            (0.0, (56, 232, 250)),
            (0.5, (78, 168, 255)),
            (1.0, (134, 112, 255)),
        ],
        ring_t,
    )

    # Bars colour: bright ice white -> cyan tint (vertical).
    bar_t = np.clip((yn - 0.36) / 0.28, 0, 1)
    bars_rgb = lerp_color(
        [
            (0.0, (250, 254, 255)),
            (1.0, (146, 236, 255)),
        ],
        bar_t,
    )

    mark_a = np.maximum(ring_a, bars_a)
    use_bars = bars_a >= ring_a
    mark_rgb = np.where(use_bars[..., None], bars_rgb, ring_rgb)

    # Soft glow behind the mark (two radii for a halo + tight bloom).
    glow_mask = Image.fromarray((mark_a * 255).astype(np.uint8), "L")
    halo = np.asarray(glow_mask.filter(ImageFilter.GaussianBlur(38)), np.float32) / 255.0
    bloom = np.asarray(glow_mask.filter(ImageFilter.GaussianBlur(12)), np.float32) / 255.0
    glow_rgb = lerp_color([(0.0, (52, 220, 250)), (1.0, (124, 108, 255))], np.clip((xn * 0.5 + yn * 0.5 - 0.15) / 0.7, 0, 1))
    glow_a = np.clip(halo * 0.85 + bloom * 0.55, 0, 1)

    bg = bg * (1 - glow_a[..., None]) + glow_rgb * glow_a[..., None]

    # Compose the crisp mark on top.
    comp = bg * (1 - mark_a[..., None]) + mark_rgb * mark_a[..., None]

    # A tiny specular dot at the gap's leading end to suggest a scan sweep.
    dot_x = cx + ring_mid * math.cos(math.radians(gap_start))
    dot_y = cy + ring_mid * math.sin(math.radians(gap_start))
    # (round cap already covers this; keep code simple)

    comp = np.clip(comp, 0, 255).astype(np.uint8)
    rgba = np.dstack([comp, (tile_mask * 255).astype(np.uint8)])
    final = Image.fromarray(rgba, "RGBA")

    # ------------------------------------------------------------- outputs
    assets = os.path.join(ROOT, "Assets")
    docs = os.path.join(ROOT, "docs", "screenshots")
    os.makedirs(assets, exist_ok=True)
    os.makedirs(docs, exist_ok=True)

    final.resize((256, 256), Image.LANCZOS).save(os.path.join(assets, "app-icon-256.png"))
    final.resize((128, 128), Image.LANCZOS).save(os.path.join(assets, "app-icon-128.png"))
    final.resize((512, 512), Image.LANCZOS).save(os.path.join(docs, "logo-512.png"))

    # Windows icon with modern PNG frames at every size (Vista+ / Avalonia friendly).
    sizes = [16, 24, 32, 48, 64, 128, 256]
    frames = [final.resize((s, s), Image.LANCZOS) for s in sizes]
    ico_path = os.path.join(assets, "app.ico")
    # Write the ICO manually from our LANCZOS frames so every size keeps our
    # sharpening (Pillow's ICO writer would resize from one base frame).
    write_ico(ico_path, frames, sizes)

    # Contact sheet for visual QA (16/24/32/48/64/128/256 at 3x zoom).
    sheet = Image.new("RGBA", (1480, 320), (10, 14, 24, 255))
    x = 24
    for s in sizes:
        frame = final.resize((s, s), Image.LANCZOS)
        zoom = min(3.0, 240.0 / s)
        z = frame.resize((int(s * zoom), int(s * zoom)), Image.NEAREST)
        sheet.alpha_composite(z, (x, 40 + (240 - z.height) // 2))
        x += z.width + 18
    sheet.convert("RGB").save(os.path.join(docs, "logo-sizes.png"))

    print("wrote", ico_path)


def write_ico(path: str, frames: list[Image.Image], sizes: list[int]) -> None:
    """Write a PNG-compressed multi-size ICO from exact LANCZOS frames."""
    import struct

    header = struct.pack("<HHH", 0, 1, len(frames))
    entries = b""
    blobs = []
    offset = 6 + 16 * len(frames)
    for frame, size in zip(frames, sizes):
        import io

        buf = io.BytesIO()
        frame.save(buf, format="PNG")
        data = buf.getvalue()
        blobs.append(data)
        w = 0 if size >= 256 else size
        h = 0 if size >= 256 else size
        entries += struct.pack("<BBBBHHII", w, h, 0, 0, 1, 32, len(data), offset)
        offset += len(data)
    with open(path, "wb") as f:
        f.write(header)
        f.write(entries)
        for b in blobs:
            f.write(b)


if __name__ == "__main__":
    main()
