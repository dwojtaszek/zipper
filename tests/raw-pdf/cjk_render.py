"""Render converted CJK outlines against their CFF originals (#1849)."""

import io
import sys
from pathlib import Path

import freetype
from font_budget import REPERTOIRE, REQUIRED, load, subset_bytes, to_truetype

# Antialiased edges move slightly under quadratic approximation. A pixel that
# changes by more than this is a shape difference.
LIMIT = 64
# Edge pixels per glyph that may exceed LIMIT. Observed: 1. A wrong glyph: 356+.
EDGE_PIXELS = 4
SIDE, BASELINE = 128, 100


def render(face, char):
    face.load_char(char, freetype.FT_LOAD_RENDER | freetype.FT_LOAD_NO_HINTING)
    glyph = face.glyph
    canvas = bytearray(SIDE * SIDE)
    bitmap = glyph.bitmap
    top, left = BASELINE - glyph.bitmap_top, 10 + glyph.bitmap_left
    for row in range(bitmap.rows):
        start = (top + row) * SIDE + left
        line = row * bitmap.pitch
        canvas[start : start + bitmap.width] = bitmap.buffer[line : line + bitmap.width]
    if len(canvas) != SIDE * SIDE:
        raise ValueError(f"Glyph U+{ord(char):04X} exceeds the canvas")
    return bytes(canvas)


def open_face(data):
    face = freetype.Face(io.BytesIO(data))
    face.set_pixel_sizes(0, 96)
    return face


def differing(first, second):
    return sum(abs(a - b) > LIMIT for a, b in zip(first, second, strict=True))


def main(fonts, cjk):
    for name, repertoire in REPERTOIRE.items():
        if not name.startswith("Noto Sans CJK"):
            continue
        _, font = load(name, fonts, cjk)
        mapped = set(map(chr, font.getBestCmap()))
        ordered = sorted((repertoire & mapped) - {" ", "\u3000"})
        chars = sorted(set(ordered[::25]) | set(REQUIRED[name]))
        source = subset_bytes(font, chars)
        converted = open_face(to_truetype(source))
        source = open_face(source)
        worst = 0
        previous = None
        for char in chars:
            original = render(source, char)
            if not any(original) and not char.isspace():
                raise ValueError(f"{name} blank source U+{ord(char):04X}")
            worst = max(worst, differing(original, render(converted, char)))
            previous = previous or original
        if worst > EDGE_PIXELS:
            raise ValueError(f"{name} outline drift: {worst} pixels")
        # Negative control: another character's shape must exceed the limit.
        if differing(previous, render(converted, chars[-1])) <= EDGE_PIXELS:
            raise ValueError(f"{name} comparison cannot detect a wrong glyph")
        print(name, "compared", len(chars), "glyphs, differing pixels", worst)


if __name__ == "__main__":
    main(*map(Path, sys.argv[1:]))
