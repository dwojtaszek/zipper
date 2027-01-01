"""Measure the candidate font set and check its glyph coverage (#1848, #1849)."""

import hashlib
import io
import sys
import unicodedata
import zlib
from pathlib import Path

from fontTools import subset
from fontTools.pens.cu2quPen import Cu2QuPen
from fontTools.pens.ttGlyphPen import TTGlyphPen
from fontTools.ttLib import TTCollection, TTFont, newTable


def span(*ranges):
    return {
        chr(c)
        for first, last in ranges
        for c in range(first, last + 1)
        if unicodedata.category(chr(c)) != "Cn"
    }


def double_byte(codec):
    chars = set()
    for lead in range(0x81, 0xFF):
        for trail in range(0x40, 0xFF):
            try:
                text = bytes((lead, trail)).decode(codec)
            except UnicodeDecodeError:
                continue
            if len(text) == 1 and unicodedata.category(text) != "Co":
                chars.add(text)
    return chars


# Stress characters named by the #1849 language registry.
REQUIRED = {
    "NotoSans": "ßłąęśźżőűșțåäöæøİığşіїєґệửđ€«»Ω",
    "NotoSansThai": "เก้า",
    "NotoSansDevanagari": "हिन्दी",
    "NotoSansBengali": "বাংলা",
    "NotoSansTamil": "தமிழ்",
    "Noto Sans CJK SC": "续约折扣确认",
    "Noto Sans CJK TC": "續約折扣確認",
    "Noto Sans CJK JP": "契約更新を確認しました",
    "Noto Sans CJK KR": "갱신 할인 확인",
}
LATIN = span(
    (0x20, 0x7E),
    (0xA0, 0x24F),
    (0x370, 0x3FF),
    (0x400, 0x4FF),
    (0x1E00, 0x1EFF),
    (0x2010, 0x2044),
    (0x20AC, 0x20AC),
)
EAST_ASIAN = span((0x20, 0x7E), (0x3000, 0x30FF), (0xFF01, 0xFF60))
REPERTOIRE = {
    "NotoSans": LATIN,
    "NotoSansThai": span((0x0E01, 0x0E5B)),
    "NotoSansDevanagari": span((0x0900, 0x097F)),
    "NotoSansBengali": span((0x0980, 0x09FF)),
    "NotoSansTamil": span((0x0B80, 0x0BFF)),
    "Noto Sans CJK SC": EAST_ASIAN | double_byte("gb2312"),
    "Noto Sans CJK TC": EAST_ASIAN | double_byte("big5"),
    "Noto Sans CJK JP": EAST_ASIAN | double_byte("euc_jp"),
    "Noto Sans CJK KR": EAST_ASIAN | double_byte("euc_kr"),
}


def check_coverage(name, font, required):
    missing = sorted(set(required) - {" "} - set(map(chr, font.getBestCmap())))
    if missing:
        raise ValueError(f"{name} lacks {[f'U+{ord(c):04X}' for c in missing]}")


def subset_bytes(font, chars):
    options = subset.Options()
    options.retain_gids = False
    sub = subset.Subsetter(options=options)
    sub.populate(unicodes=[ord(c) for c in chars])
    sub.subset(font)
    buffer = io.BytesIO()
    font.save(buffer)
    return buffer.getvalue()


def to_truetype(data):
    """Convert CFF outlines to glyf so that the face can be CIDFontType2."""
    font = TTFont(io.BytesIO(data), recalcTimestamp=False)
    order = font.getGlyphOrder()
    glyphs = font.getGlyphSet()
    glyf = newTable("glyf")
    glyf.glyphOrder = order
    glyf.glyphs = {}
    for name in order:
        pen = TTGlyphPen(None)
        glyphs[name].draw(Cu2QuPen(pen, 1.0, reverse_direction=True))
        glyf.glyphs[name] = pen.glyph()
    # TrueType rasterizers place outlines by the side bearing, so it must match xMin.
    for name, glyph in glyf.glyphs.items():
        glyph.recalcBounds(glyf)
        font["hmtx"][name] = (font["hmtx"][name][0], getattr(glyph, "xMin", 0))
    font["glyf"] = glyf
    font["loca"] = newTable("loca")
    del font["CFF "]
    if "VORG" in font:
        del font["VORG"]
    maxp = font["maxp"] = newTable("maxp")
    maxp.tableVersion = 0x00010000
    maxp.maxZones = 1
    maxp.maxTwilightPoints = maxp.maxStorage = maxp.maxFunctionDefs = 0
    maxp.maxInstructionDefs = maxp.maxStackElements = 0
    maxp.maxSizeOfInstructions = maxp.maxComponentElements = 0
    font["post"].formatType = 3.0
    font.sfntVersion = "\0\1\0\0"
    buffer = io.BytesIO()
    font.save(buffer)
    return buffer.getvalue()


def load(name, fonts, cjk):
    if name.startswith("Noto Sans CJK"):
        path = cjk / "NotoSansCJK-Regular.ttc"
        for index, face in enumerate(TTCollection(path).fonts):
            if face["name"].getDebugName(1) == name:
                return path, TTFont(path, fontNumber=index, recalcTimestamp=False)
        raise ValueError(f"{path} has no face {name}")
    path = fonts / f"{name}-Regular.ttf"
    return path, TTFont(path, recalcTimestamp=False)


def main(fonts, cjk):
    totals = [0, 0]
    for name, chars in REPERTOIRE.items():
        path, font = load(name, fonts, cjk)
        check_coverage(name, font, REQUIRED[name])
        wanted = chars & set(map(chr, font.getBestCmap()))
        # CJK codecs carry symbols the face may lack, so report rather than hide them.
        absent = len(chars) - len(wanted)
        cff = "CFF " in font
        data = subset_bytes(font, wanted)
        if cff:
            data = to_truetype(data)
        check_coverage(name, TTFont(io.BytesIO(data)), REQUIRED[name])
        sizes = len(data), len(zlib.compress(data, 9))
        totals = [total + size for total, size in zip(totals, sizes, strict=True)]
        digest = hashlib.sha256(path.read_bytes()).hexdigest()
        print(
            f"{name}: requested={len(chars)} absent={absent} cff={cff} "
            f"bytes={sizes[0]} deflate={sizes[1]} source={digest}"
        )
    print(f"total bytes={totals[0]} deflate={totals[1]}")

    # Negative control: the gate must reject a subset that lost one required glyph.
    _, font = load("NotoSansThai", fonts, cjk)
    damaged = subset_bytes(font, set(REQUIRED["NotoSansThai"][1:]))
    try:
        check_coverage("control", TTFont(io.BytesIO(damaged)), REQUIRED["NotoSansThai"])
    except ValueError as error:
        print("Negative control rejected:", error)
    else:
        raise ValueError("Coverage gate missed a dropped glyph")


if __name__ == "__main__":
    main(*map(Path, sys.argv[1:]))
