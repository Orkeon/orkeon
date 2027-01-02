"""Regenerates the M9 vision probe image embedded in LlmProbeRunner.

Run it, paste the printed block over the `ProbeImagePng` constant in
`src/scripting/Orkeon.Scripting.Cli/Commands/LlmProbeRunner.cs`, and keep
`VisionProbeNumber` and the dimension assertions in
`tests/scripting/Orkeon.Scripting.Cli.Tests/Commands/LlmProbeRunnerTests.cs`
in step with whatever you changed here.

    python3 tools/probe-image/make-probe-image.py

Why the image is what it is
---------------------------
The probe used to send a flat red square and ask for the dominant colour. On
2026-08-02 `glm-4.6v-flash` answered "orange", and nothing in the exchange could
separate "saw red, named it badly" from "saw nothing, guessed a colour" — over a
single flat colour the answer space is small enough that a blind guess lands. The
mode was archived red while the real finding (the base64 image had transited
fine) went unrecorded.

So the image now carries two independent facts. The number is the assertion:
1 in 100 by chance, and no model produces it without reading the glyphs. The red
field is the corroborating channel, which is what lets a report say *which* half
failed — colour right and number wrong is a model that cannot read, colour wrong
too is an image that probably never arrived.

The digits are drawn with smooth strokes, 320x224. Until 2027-01-02 they were a 5x7
pixel font scaled up to 160x112, which vision models misread: `gpt-5.6-sol` answered 79,
29 or 78 on about half of its calls, and read a smooth 73 eight times out of eight. The
red was the picture's, not the model's.

No Pillow dependency: the PNG is emitted by hand so this runs anywhere Python does.

The decision probe's image (D4, a Box question) keeps the pixel digits, centred on a
320x320 red field: TypeSafe rejects any side under 280 pixels ("Invalid image
dimensions", 2026-11-11), and a known position of the digits lets D4 check the box
it gets back, not only its shape. Paste it over `DecisionProbeImagePng` in
`DecisionProbeRunner.cs`:

    python3 tools/probe-image/make-probe-image.py --decision
"""

import base64
import math
import struct
import sys
import zlib

# 5x7 pixel font of the decision probe's image.
FONT = {
    "0": [".111.", "1...1", "1..11", "1.1.1", "11..1", "1...1", ".111."],
    "1": ["..1..", ".11..", "..1..", "..1..", "..1..", "..1..", ".111."],
    "2": [".111.", "1...1", "....1", "...1.", "..1..", ".1...", "11111"],
    "3": [".111.", "1...1", "....1", "..11.", "....1", "1...1", ".111."],
    "4": ["...1.", "..11.", ".1.1.", "1..1.", "11111", "...1.", "...1."],
    "5": ["11111", "1....", "1111.", "....1", "....1", "1...1", ".111."],
    "6": ["..11.", ".1...", "1....", "1111.", "1...1", "1...1", ".111."],
    "7": ["11111", "....1", "...1.", "..1..", ".1...", ".1...", ".1..."],
    "8": [".111.", "1...1", "1...1", ".111.", "1...1", "1...1", ".111."],
    "9": [".111.", "1...1", "1...1", ".1111", "....1", "...1.", ".11.."],
}

TEXT = "73"          # keep in sync with VisionProbeNumber
SCALE = 12
GAP = 16
MARGIN_X = 12
MARGIN_Y = 14

BACKGROUND = (255, 0, 0)      # pure red — the corroborating channel
FOREGROUND = (255, 255, 255)  # white digits, maximum contrast


# The M9 picture: each digit is a set of polylines, in pixels, stroked with round caps.
SMOOTH_WIDTH, SMOOTH_HEIGHT = 320, 224
STROKE = 13.0        # half the thickness of a stroke
SHADES = 16          # the anti-aliasing levels, and the size of the palette


def arc(cx, cy, rx, ry, start, end, steps=40):
    """Points of an ellipse arc; angles in degrees, clockwise from the right."""
    angles = [math.radians(start + (end - start) * i / steps) for i in range(steps + 1)]
    return [(cx + rx * math.cos(a), cy + ry * math.sin(a)) for a in angles]


STROKES = [
    [(56, 46), (138, 46), (86, 180)],                                       # 7
    arc(222, 78, 36, 33, -160, 90) + arc(222, 146, 40, 35, -90, 160),       # 3
]


def distance(x, y, a, b):
    """Distance from a point to the segment a-b."""
    dx, dy = b[0] - a[0], b[1] - a[1]
    length = dx * dx + dy * dy
    t = 0.0 if length == 0 else max(0.0, min(1.0, ((x - a[0]) * dx + (y - a[1]) * dy) / length))
    return math.hypot(x - a[0] - t * dx, y - a[1] - t * dy)


def render_smooth():
    """Rows of palette indexes: 0 is the background, SHADES - 1 the digits."""
    segments = [pair for line in STROKES for pair in zip(line, line[1:])]
    rows = []
    for y in range(SMOOTH_HEIGHT):
        row = []
        for x in range(SMOOTH_WIDTH):
            nearest = min(distance(x + 0.5, y + 0.5, a, b) for a, b in segments)
            coverage = max(0.0, min(1.0, STROKE + 0.5 - nearest))
            row.append(round(coverage * (SHADES - 1)))
        rows.append(row)
    return rows


def encode_indexed(rows):
    """A palette PNG, 4 bits per pixel: the background fading to the digits' white."""
    palette = bytearray()
    for shade in range(SHADES):
        palette += bytes(round(b + (f - b) * shade / (SHADES - 1)) for b, f in zip(BACKGROUND, FOREGROUND))
    raw = bytearray()
    for row in rows:
        raw.append(0)
        raw += bytes((row[i] << 4) | row[i + 1] for i in range(0, len(row), 2))
    return (b"\x89PNG\r\n\x1a\n"
            + chunk(b"IHDR", struct.pack(">IIBBBBB", len(rows[0]), len(rows), 4, 3, 0, 0, 0))
            + chunk(b"PLTE", bytes(palette))
            + chunk(b"IDAT", zlib.compress(bytes(raw), 9))
            + chunk(b"IEND", b""))


def chunk(tag, data):
    body = tag + data
    return (struct.pack(">I", len(data)) + body
            + struct.pack(">I", zlib.crc32(body) & 0xFFFFFFFF))


def render():
    glyph_w, glyph_h = 5 * SCALE, 7 * SCALE
    width = MARGIN_X * 2 + glyph_w * len(TEXT) + GAP * (len(TEXT) - 1)
    height = MARGIN_Y * 2 + glyph_h
    rows = [[BACKGROUND] * width for _ in range(height)]

    for index, char in enumerate(TEXT):
        x0 = MARGIN_X + index * (glyph_w + GAP)
        for row, bits in enumerate(FONT[char]):
            for col, bit in enumerate(bits):
                if bit != "1":
                    continue
                for dy in range(SCALE):
                    line = rows[MARGIN_Y + row * SCALE + dy]
                    start = x0 + col * SCALE
                    for dx in range(SCALE):
                        line[start + dx] = FOREGROUND

    return width, height, rows


DECISION_SIDE = 320  # TypeSafe's minimum side is 280 pixels


def pad(width, height, rows, side):
    """Centres the picture on a side x side field of the background colour."""
    x0, y0 = (side - width) // 2, (side - height) // 2
    canvas = [[BACKGROUND] * side for _ in range(side)]
    for y, row in enumerate(rows):
        canvas[y0 + y][x0:x0 + width] = row
    return side, side, canvas


def encode(width, height, rows):
    raw = bytearray()
    for row in rows:
        raw.append(0)  # filter type None: the rows are flat, filtering buys nothing
        for pixel in row:
            raw += bytes(pixel)

    return (b"\x89PNG\r\n\x1a\n"
            + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(bytes(raw), 9))
            + chunk(b"IEND", b""))


def main():
    if "--decision" in sys.argv[1:]:
        width, height, rows = pad(*render(), DECISION_SIDE)
        name = "DecisionProbeImagePng"
        png = encode(width, height, rows)
    else:
        width, height = SMOOTH_WIDTH, SMOOTH_HEIGHT
        name = "ProbeImagePng"
        png = encode_indexed(render_smooth())
    b64 = base64.b64encode(png).decode()

    print("# %dx%d, %d bytes, %d base64 chars\n" % (width, height, len(png), len(b64)))
    print("    internal const string %s =" % name)
    lines = [b64[i:i + 78] for i in range(0, len(b64), 78)]
    for index, line in enumerate(lines):
        terminator = ";" if index == len(lines) - 1 else " +"
        print('        "%s"%s' % (line, terminator))


if __name__ == "__main__":
    main()
