"""Shape the authored CJK, Thai and Indic text and subset the fonts for the PDF writer (#1849).

The product runtime is pure managed, so HarfBuzz runs here, once, over the fixed corpus. Rerun after
any change to a localization pack:

    uv run --no-project --with fonttools==4.69.1 --with uharfbuzz==0.57.0 --with pythainlp==5.3.4 \
        python tests/raw-pdf/build_fonts.py /usr/share/fonts/noto /usr/share/fonts/noto-cjk
"""

import hashlib
import io
import json
import sys
import unicodedata
from itertools import groupby
from pathlib import Path

import uharfbuzz as hb
from font_budget import load, to_truetype
from fontTools import subset
from fontTools.ttLib import TTFont
from pythainlp.tokenize import word_tokenize

ROOT = Path(__file__).resolve().parents[2]
PACKS = ROOT / "src/RawCollections/Packs"
FONTS = ROOT / "src/RawCollections/Fonts"
FACES = {
    "zh-Hans": ("Noto Sans CJK SC", "Hani"),
    "zh-Hant": ("Noto Sans CJK TC", "Hani"),
    "ja": ("Noto Sans CJK JP", "Hani"),
    "ko": ("Noto Sans CJK KR", "Hang"),
    "th": ("NotoSansThai", "Thai"),
    "hi": ("NotoSansDevanagari", "Deva"),
    "bn": ("NotoSansBengali", "Beng"),
    "ta": ("NotoSansTamil", "Taml"),
}


def strings(node):
    if isinstance(node, str):
        yield node
    elif isinstance(node, dict):
        for value in node.values():
            yield from strings(value)
    elif isinstance(node, list):
        for value in node:
            yield from strings(value)


def runs(packs, latin):
    """The words, or parts of words, that the Latin font cannot draw."""
    # Chat lines take their weekday from the matter packs of the same language.
    weekdays = [weekday for pack in packs for weekday in pack.get("weekdays", [])]
    for pack in packs:
        for text in strings(pack):
            for weekday in weekdays:
                for word in text.replace("{weekday}", weekday).split():
                    for is_latin, part in groupby(word, lambda c: ord(c) in latin):
                        if not is_latin:
                            yield "".join(part)


def pieces(tag, run):
    """The parts between which a line may break."""
    if tag == "th":
        return word_tokenize(run, engine="newmm")
    if tag not in ("zh-Hans", "zh-Hant", "ja"):
        return [run]
    parts, glue = [], ""
    for char in run:
        kind = unicodedata.category(char)
        if kind in ("Ps", "Pi"):
            glue += char
        elif parts and not glue and kind.startswith("P"):
            parts[-1] += char
        else:
            parts.append(glue + char)
            glue = ""
    return parts + ([glue] if glue else [])


def shape(font, tag, script, text):
    buffer = hb.Buffer()
    buffer.add_str(text)
    buffer.direction, buffer.script, buffer.language = "ltr", script, tag
    hb.shape(font, buffer)
    starts = sorted({info.cluster for info in buffer.glyph_infos}) + [len(text)]
    seen, glyphs = set(), []
    for info, at in zip(buffer.glyph_infos, buffer.glyph_positions, strict=True):
        if info.codepoint == 0:
            raise ValueError(f"{tag}: missing glyph in {text!r}")
        # The first glyph of a cluster carries its text, for readers that ignore ActualText.
        cluster = ""
        if info.cluster not in seen:
            cluster = text[info.cluster : starts[starts.index(info.cluster) + 1]]
            seen.add(info.cluster)
        glyphs.append([info.codepoint, at.x_advance, at.x_offset, at.y_offset, cluster])
    return glyphs


def main(noto, cjk):
    latin = set(TTFont(FONTS / "NotoSans-LGC.ttf").getBestCmap())
    table, sources = {}, []
    for tag, (face, script) in FACES.items():
        packs = [
            json.loads(path.read_text("utf-8"))
            for path in sorted(PACKS.glob(f"*.{tag}.json"))
        ]
        path, source = load(face, noto, cjk)
        buffer = io.BytesIO()
        source.save(buffer)
        data = buffer.getvalue()
        if "CFF " in source:
            wanted = {c for run in runs(packs, latin) for c in run}
            options = subset.Options(layout_features=["*"])
            subsetter = subset.Subsetter(options)
            subsetter.populate(unicodes=[ord(c) for c in wanted])
            font = TTFont(io.BytesIO(data), recalcTimestamp=False)
            subsetter.subset(font)
            buffer = io.BytesIO()
            font.save(buffer)
            data = to_truetype(buffer.getvalue())

        shaper = hb.Font(hb.Face(data))
        shaped = {
            run: [
                [piece, shape(shaper, tag, script, piece)] for piece in pieces(tag, run)
            ]
            for run in sorted(set(runs(packs, latin)))
        }
        table[tag] = shaped

        used = {
            glyph[0]
            for parts in shaped.values()
            for _, glyphs in parts
            for glyph in glyphs
        }
        options = subset.Options(
            retain_gids=True, layout_features=[], notdef_outline=True
        )
        options.drop_tables += ["GSUB", "GPOS", "GDEF"]
        subsetter = subset.Subsetter(options)
        subsetter.populate(
            gids=sorted(used), unicodes=[ord(c) for run in shaped for c in run]
        )
        font = TTFont(io.BytesIO(data), recalcTimestamp=False)
        subsetter.subset(font)
        font.save(FONTS / f"{tag}.ttf")
        digest = hashlib.sha256(path.read_bytes()).hexdigest()
        size = (FONTS / f"{tag}.ttf").stat().st_size
        sources.append(f"{tag}.ttf  {size} bytes  from {face}  sha256 {digest}")

    text = json.dumps(table, ensure_ascii=False, separators=(",", ":"), sort_keys=True)
    (FONTS / "shaped.json").write_text(text + "\n", "utf-8")
    (FONTS / "SOURCES.txt").write_text(
        f"Built by tests/raw-pdf/build_fonts.py with HarfBuzz {hb.version_string()}.\n"
        "Noto fonts, SIL Open Font License (OFL.txt).\n\n" + "\n".join(sources) + "\n",
        "utf-8",
    )
    print("\n".join(sources), f"shaped.json {len(text)} characters", sep="\n")


if __name__ == "__main__":
    main(*map(Path, sys.argv[1:]))
