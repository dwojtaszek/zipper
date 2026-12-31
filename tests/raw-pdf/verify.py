"""Reproduce the PdfPig control and compare managed shaping to HarfBuzz."""

import hashlib
import io
import re
import subprocess
import sys
import tempfile
from pathlib import Path

import pymupdf
import uharfbuzz as hb
from fontTools import subset
from fontTools.ttLib import TTFont


# Use the same input bytes on both sides. Numeric glyph IDs are local to a font.
SAMPLES = {
    "Thai": "เก้า",
    "Devanagari": "हिन्दी",
    "Bengali": "বাংলা",
    "Tamil": "தமிழ்",
}


def prepare(path, text):
    font = TTFont(path, recalcTimestamp=False)
    if set(map(ord, text)) - set(font.getBestCmap()):
        raise ValueError(f"{path} lacks required characters")
    options = subset.Options()
    # Renumbering Devanagari glyphs shifted the second glyph by 341 units.
    options.retain_gids = True
    sub = subset.Subsetter(options=options)
    sub.populate(text=" " + text)
    sub.subset(font)
    buffer = io.BytesIO()
    font.save(buffer)
    return buffer.getvalue()


def write_metrics(path, data):
    font = TTFont(io.BytesIO(data))
    head = font["head"]
    if head.unitsPerEm != 1000:
        raise ValueError("This fixture expects 1000 units per em")
    name = font["name"].getDebugName(6)
    if not re.fullmatch(r"[a-zA-Z0-9-]+", name):
        raise ValueError("Unexpected font name")
    rows = [f"ABCDEF+{name} {head.xMin} {head.yMin} {head.xMax} {head.yMax}"]
    for gid, glyph in enumerate(font.getGlyphOrder()):
        box = font["glyf"][glyph]
        if box.numberOfContours:
            width = font["hmtx"][glyph][0]
            rows.append(f"{gid} {box.xMin} {box.yMax} {width}")
    path.write_text("\n".join(rows), encoding="ascii")


def reference(data, text):
    buf = hb.Buffer()
    buf.add_str(text)
    buf.guess_segment_properties()
    font = hb.Font(hb.Face(data))
    font.scale = (1000, 1000)
    hb.shape(font, buf)
    pen = 0
    trace = []
    for info, pos in zip(buf.glyph_infos, buf.glyph_positions, strict=True):
        gid = info.codepoint
        if not gid:
            raise ValueError(f"Unmapped glyph in {text}")
        ext = font.get_glyph_extents(gid)
        trace.append(
            (gid, pen + pos.x_offset + ext.x_bearing, -pos.y_offset - ext.y_bearing)
        )
        pen += pos.x_advance
    return trace


def relative(trace):
    # The line baseline differs between engines. Preserve relative mark placement.
    return [(gid, round(x), round(y - trace[0][2])) for gid, x, y in trace]


def check_trace(line, expected):
    actual = []
    for item in line.split(","):
        gid, x, y = item.split(":")
        actual.append((int(gid), float(x), float(y)))
    if relative(actual) != relative(expected):
        raise ValueError(f"Shaping disagreement: {actual} vs {expected}")


def run(binary, fonts, root):
    root.mkdir()
    lines = []
    references = []
    for script, text in SAMPLES.items():
        path = fonts / f"NotoSans{script}-Regular.ttf"
        data = prepare(path, text)
        name = path.name
        (root / name).write_bytes(data)
        write_metrics(root / (name + ".metrics"), data)
        (root / ("original-" + name)).write_bytes(path.read_bytes())
        print(script, hashlib.sha256(path.read_bytes()).hexdigest(), len(data))
        lines.append(f"{name}|{text}")
        expected = reference(path.read_bytes(), text)
        if reference(data, text) != expected:
            raise ValueError(f"{script} subset changed shaping")
        references.append(expected)
    (root / "samples.txt").write_text("\n".join(lines), encoding="utf-8")
    traces = subprocess.check_output(
        [binary], cwd=root, text=True, timeout=30
    ).splitlines()
    for trace, expected in zip(traces, references, strict=True):
        check_trace(trace, expected)

    path = root / "sample.pdf"
    extracted = subprocess.check_output(["pdftotext", path, "-"]).decode()
    with pymupdf.open(path) as doc:
        page = doc[0]
        spans = page.get_texttrace()
        raw = page.get_text()
        for text, ref, span in zip(SAMPLES.values(), references, spans, strict=True):
            if text not in raw or text not in extracted:
                raise ValueError(f"Extraction failed for {text}")
            print(
                text,
                "HarfBuzz/managed vs direct PDF count:",
                len(ref),
                len(span["chars"]),
            )
        if all(
            len(ref) == len(span["chars"])
            for ref, span in zip(references, spans, strict=True)
        ):
            raise ValueError("Reassess the unshaped PDF control")
    shaped = root / "shaped.pdf"
    plain = subprocess.check_output(["pdftotext", shaped, "-"]).decode()
    with pymupdf.open(shaped) as doc:
        page = doc[0]
        wanted = list(SAMPLES.values())
        if (
            page.get_text().strip().splitlines() != wanted
            or plain.strip().splitlines() != wanted
        ):
            raise ValueError("Logical text lost from shaped output")
        if doc.metadata["creationDate"] != "D:20240308143000+05'30'":
            raise ValueError("Lost creation time or offset")
        for index, (span, ref, script) in enumerate(
            zip(page.get_texttrace(), references, SAMPLES, strict=True)
        ):
            data = (root / f"NotoSans{script}-Regular.ttf").read_bytes()
            font = hb.Font(hb.Face(data))
            trace = []
            for _, gid, (x, y), _ in span["chars"]:
                # MuPDF uses -1 for additional code points in a multi-character mapping.
                if gid == -1:
                    continue
                ext = font.get_glyph_extents(gid)
                trace.append(
                    (gid, (x - 25) / 0.016 + ext.x_bearing, y / 0.016 - ext.y_bearing)
                )
            if relative(trace) != relative(ref):
                raise ValueError(f"{script} PDF glyph placement changed")
            line = page.get_pixmap(
                clip=(20, 52 * (index + 1) - 25, 300, 52 * (index + 1) + 15)
            )
            if min(line.samples) == 255:
                raise ValueError(f"{script} rendered blank")
    return path.read_bytes(), shaped.read_bytes()


if __name__ == "__main__":
    exe, font_dir = map(Path, sys.argv[1:])
    with tempfile.TemporaryDirectory() as work:
        first, shaped = run(exe.resolve(), font_dir, Path(work) / "first")
        second, replay = run(exe.resolve(), font_dir, Path(work) / "second")
        if shaped != replay:
            raise ValueError("Shaped PDF changed on replay")
        print(
            "Shaped PDF: extraction, placement, rendering, date and byte replay passed.",
            len(shaped),
            "bytes",
        )
        trailer = rb"/ID\s*\[\s*<[A-Fa-f0-9]+>\s*<[A-Fa-f0-9]+>\s*\]"
        if re.sub(trailer, b"", first) != re.sub(trailer, b"", second):
            raise ValueError("Unexplained PdfPig replay difference")
        print("Direct PDF byte equality:", first == second)
