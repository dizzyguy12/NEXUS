"""
Generates the NEXUS application icon from a vector description.

The mark is an original geometric "convergence" symbol: a central node with six
satellites on a hexagon, joined by connecting lines — one place where separate
sources meet. Nothing here is traced from an existing logo.

Rendering is done with a small supersampled software rasterizer and a minimal
PNG writer so the build has no image-library dependency. Run:

    python build/generate-brand.py
"""

import math
import struct
import zlib
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
ASSETS = ROOT / "src" / "Nexus.App" / "Assets"

# NEXUS palette, matching the design tokens.
BG_DARK = (8, 12, 18)
CYAN = (34, 226, 236)
TEAL = (18, 160, 178)
BLUE_WHITE = (196, 246, 252)
SUPERSAMPLE = 4


class Canvas:
    """An RGBA canvas with just enough drawing to render the mark."""

    def __init__(self, size):
        self.size = size
        self.px = [[(0, 0, 0, 0)] * size for _ in range(size)]

    def blend(self, x, y, colour, alpha):
        if not (0 <= x < self.size and 0 <= y < self.size) or alpha <= 0:
            return
        r, g, b = colour
        dr, dg, db, da = self.px[y][x]
        a = min(1.0, alpha)
        out_a = a + da / 255 * (1 - a)
        if out_a <= 0:
            return
        nr = (r * a + dr * (da / 255) * (1 - a)) / out_a
        ng = (g * a + dg * (da / 255) * (1 - a)) / out_a
        nb = (b * a + db * (da / 255) * (1 - a)) / out_a
        self.px[y][x] = (int(nr), int(ng), int(nb), int(out_a * 255))

    def fill_circle(self, cx, cy, radius, colour, alpha=1.0):
        lo_x, hi_x = int(cx - radius - 1), int(cx + radius + 2)
        lo_y, hi_y = int(cy - radius - 1), int(cy + radius + 2)
        for y in range(max(0, lo_y), min(self.size, hi_y)):
            for x in range(max(0, lo_x), min(self.size, hi_x)):
                if (x + 0.5 - cx) ** 2 + (y + 0.5 - cy) ** 2 <= radius * radius:
                    self.blend(x, y, colour, alpha)

    def ring(self, cx, cy, radius, width, colour, alpha=1.0):
        outer, inner = radius + width / 2, radius - width / 2
        lo_x, hi_x = int(cx - outer - 1), int(cx + outer + 2)
        lo_y, hi_y = int(cy - outer - 1), int(cy + outer + 2)
        for y in range(max(0, lo_y), min(self.size, hi_y)):
            for x in range(max(0, lo_x), min(self.size, hi_x)):
                d = math.hypot(x + 0.5 - cx, y + 0.5 - cy)
                if inner <= d <= outer:
                    self.blend(x, y, colour, alpha)

    def line(self, x0, y0, x1, y1, width, colour, alpha=1.0):
        length = math.hypot(x1 - x0, y1 - y0)
        if length == 0:
            return
        steps = int(length * 2) + 1
        for i in range(steps + 1):
            t = i / steps
            self.fill_circle(x0 + (x1 - x0) * t, y0 + (y1 - y0) * t, width / 2, colour, alpha)

    def downsample(self, factor):
        out = Canvas(self.size // factor)
        for y in range(out.size):
            for x in range(out.size):
                r = g = b = a = 0
                for dy in range(factor):
                    for dx in range(factor):
                        pr, pg, pb, pa = self.px[y * factor + dy][x * factor + dx]
                        r += pr * pa
                        g += pg * pa
                        b += pb * pa
                        a += pa
                n = factor * factor
                out.px[y][x] = (r // a, g // a, b // a, a // n) if a else (0, 0, 0, 0)
        return out

    def to_png(self):
        raw = b"".join(
            b"\x00" + b"".join(struct.pack("BBBB", *self.px[y][x]) for x in range(self.size))
            for y in range(self.size)
        )

        def chunk(tag, data):
            body = tag + data
            return struct.pack(">I", len(data)) + body + struct.pack(">I", zlib.crc32(body) & 0xFFFFFFFF)

        return (
            b"\x89PNG\r\n\x1a\n"
            + chunk(b"IHDR", struct.pack(">IIBBBBB", self.size, self.size, 8, 6, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(raw, 9))
            + chunk(b"IEND", b"")
        )


def draw_mark(size, with_plate=True):
    """Draws the NEXUS convergence mark at `size` pixels."""
    s = size * SUPERSAMPLE
    c = Canvas(s)
    mid = s / 2

    if with_plate:
        # Rounded dark plate so the mark reads on any taskbar colour.
        radius = s * 0.5
        for y in range(s):
            for x in range(s):
                dx, dy = abs(x + 0.5 - mid), abs(y + 0.5 - mid)
                corner = s * 0.22
                flat = radius - corner
                if dx <= flat or dy <= flat:
                    inside = dx <= radius and dy <= radius
                else:
                    inside = math.hypot(dx - flat, dy - flat) <= corner
                if inside:
                    c.blend(x, y, BG_DARK, 1.0)

    orbit = s * 0.30
    satellite = s * 0.052
    stroke = max(1.0, s * 0.022)

    points = [
        (mid + orbit * math.cos(math.radians(a)), mid + orbit * math.sin(math.radians(a)))
        for a in range(-90, 270, 60)
    ]

    # Hexagon edges: the connected network.
    for i, (px, py) in enumerate(points):
        qx, qy = points[(i + 1) % len(points)]
        c.line(px, py, qx, qy, stroke * 0.72, TEAL, 0.55)

    # Spokes converging on the centre.
    for px, py in points:
        c.line(mid, mid, px, py, stroke, CYAN, 0.85)

    # Satellites.
    for px, py in points:
        c.fill_circle(px, py, satellite, CYAN, 1.0)

    # The nexus itself: a bright core inside a containing ring.
    c.ring(mid, mid, s * 0.135, stroke * 0.9, CYAN, 0.9)
    c.fill_circle(mid, mid, s * 0.072, BLUE_WHITE, 1.0)

    return c.downsample(SUPERSAMPLE)


def write_ico(path, sizes):
    images = []
    for size in sizes:
        images.append((size, draw_mark(size).to_png()))

    header = struct.pack("<HHH", 0, 1, len(images))
    offset = 6 + 16 * len(images)
    entries, blobs = b"", b""
    for size, png in images:
        dim = 0 if size >= 256 else size
        entries += struct.pack("<BBBBHHII", dim, dim, 0, 0, 1, 32, len(png), offset)
        blobs += png
        offset += len(png)

    path.write_bytes(header + entries + blobs)
    print(f"wrote {path.name} ({len(sizes)} sizes, {path.stat().st_size:,} bytes)")


def main():
    ASSETS.mkdir(parents=True, exist_ok=True)
    write_ico(ASSETS / "nexus.ico", [16, 24, 32, 48, 64, 128, 256])

    for size in (64, 256):
        target = ASSETS / f"nexus-{size}.png"
        target.write_bytes(draw_mark(size).to_png())
        print(f"wrote {target.name}")

    # Monochrome variant for the notification area, which renders small and flat.
    tray = draw_mark(32, with_plate=False)
    (ASSETS / "nexus-tray.png").write_bytes(tray.to_png())
    print("wrote nexus-tray.png")


if __name__ == "__main__":
    main()
