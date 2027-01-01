#!/usr/bin/env python3
"""Draws the app icon and writes icon.png (Mac), icon.ico (Windows) and icon.svg next to this file, and the
icon of the Mac app to the packaging folder. Needs a Mac with Xcode's tools.

The icon is the app's main feature: a histogram of call durations, with one slow call far from the rest.
"""
import pathlib
import struct
import subprocess
import tempfile

HERE = pathlib.Path(__file__).resolve().parent
PACKAGING = HERE.parents[2] / "packaging"
RENDER = """
import AppKit
let a = CommandLine.arguments, size = Int(a[2])!
let image = NSImage(contentsOfFile: a[1])!
let bitmap = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: size, pixelsHigh: size, bitsPerSample: 8, samplesPerPixel: 4,
    hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!
NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: bitmap)
NSGraphicsContext.current!.imageInterpolation = .high
image.draw(in: NSRect(x: 0, y: 0, width: size, height: size))
try! bitmap.representation(using: .png, properties: [:])!.write(to: URL(fileURLWithPath: a[3]))
"""


def svg(margin, heights, slow, gap):
    """Bars as shares of the height. The last one is the slow call, after an empty space."""
    side = 1024 - 2 * margin
    left, right = margin + side * 0.15, margin + side * 0.85
    base, tall = margin + side * 0.80, side * 0.60
    slots = len(heights) + 2  # one empty, one for the slow call
    step = (right - left + gap) / slots
    width = step - gap
    radius = width * 0.22
    bars = ""
    for i, h in [*enumerate(heights), (slots - 1, slow)]:
        fill = "url(#slow)" if i == slots - 1 else "url(#bar)"
        bars += f'<rect x="{left + i * step:.1f}" y="{base - h * tall:.1f}" width="{width:.1f}" height="{h * tall:.1f}" rx="{radius:.1f}" fill="{fill}"/>\n'
    return f"""<svg xmlns="http://www.w3.org/2000/svg" width="1024" height="1024" viewBox="0 0 1024 1024">
<defs>
<linearGradient id="back" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#26364d"/><stop offset="1" stop-color="#0e1520"/></linearGradient>
<linearGradient id="bar" gradientUnits="userSpaceOnUse" x1="0" y1="{base - tall:.0f}" x2="0" y2="{base:.0f}"><stop offset="0" stop-color="#6bb8ff"/><stop offset="1" stop-color="#257de0"/></linearGradient>
<linearGradient id="slow" gradientUnits="userSpaceOnUse" x1="0" y1="{base - slow * tall:.0f}" x2="0" y2="{base:.0f}"><stop offset="0" stop-color="#ffa35c"/><stop offset="1" stop-color="#f4652a"/></linearGradient>
</defs>
<rect x="{margin}" y="{margin}" width="{side}" height="{side}" rx="{side * 0.225:.1f}" fill="url(#back)"/>
{bars}</svg>
"""


FULL = ([0.42, 1.0, 0.72, 0.40, 0.20], 0.30)
SMALL = ([0.55, 1.0, 0.45], 0.40)  # Few enough bars to stay sharp at 16 pixels.

with tempfile.TemporaryDirectory() as folder:
    folder = pathlib.Path(folder)
    (folder / "render.swift").write_text(RENDER)
    subprocess.run(["swiftc", folder / "render.swift", "-o", folder / "render"], check=True)

    def render(name, source, size):
        (folder / f"{name}.svg").write_text(source)
        target = folder / f"{name}-{size}.png"
        subprocess.run([folder / "render", folder / f"{name}.svg", str(size), target], check=True)
        return target.read_bytes()

    # Mac icons have empty space around them. Windows icons fill the square.
    mac = svg(100, *FULL, 26)
    (HERE / "icon.svg").write_text(mac)
    (HERE / "icon.png").write_bytes(render("mac", mac, 512))

    images = [(s, render("small" if s <= 32 else "full", svg(16, *(SMALL if s <= 32 else FULL), 50 if s <= 32 else 30), s))
              for s in (16, 20, 24, 32, 40, 48, 64, 128, 256)]
    offset = 6 + 16 * len(images)
    header = struct.pack("<HHH", 0, 1, len(images))
    for size, data in images:
        header += struct.pack("<BBBBHHII", size % 256, size % 256, 0, 0, 1, 32, len(data), offset)
        offset += len(data)
    (HERE / "icon.ico").write_bytes(header + b"".join(data for _, data in images))

    iconset = folder / "icon.iconset"
    iconset.mkdir()
    for size in (16, 32, 128, 256, 512):
        for scale in (1, 2):
            source = svg(100, *(SMALL if size * scale <= 32 else FULL), 50 if size * scale <= 32 else 26)
            name = f"icon_{size}x{size}{'@2x' if scale == 2 else ''}.png"
            (iconset / name).write_bytes(render("mac-app", source, size * scale))
    subprocess.run(["iconutil", "-c", "icns", iconset, "-o", PACKAGING / "mac" / "icon.icns"], check=True)
