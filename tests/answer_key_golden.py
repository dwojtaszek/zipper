"""Hand-authored oracle. No generator, planner, or Zipper serialization involved."""

import contextlib
import copy
import io
import json
import tempfile
from pathlib import Path
from zipfile import ZipFile

from verify_answer_key import main as verify

ORIGINAL = "DOC00000001"
COPY = "DOC00000002"
MISS = "DOC00000003"
KEY = {
    "schemaVersion": 1,
    "seed": 19,
    "duplicateRule": "relativity-processing-2026",
    "documents": 3,
    "duplicateGroups": [{"original": ORIGINAL, "copies": [{"id": COPY, "kind": "ExactCopy"}]}],
    "nearMisses": [{"id": MISS, "resembles": ORIGINAL, "difference": "BodyWord"}],
    "searchTerms": [
        {"term": "heliotrope", "documents": [ORIGINAL, COPY]},
        {"term": '"amber lantern"', "documents": [MISS]},
    ],
}
EXPORT = """Control Number,Group,heliotrope,amber lantern
DOC00000003,,0,1
DOC00000001,G7,1,0
DOC00000002,G7,1,0
"""


def corruptions(value):
    if isinstance(value, dict):
        for key, child in value.items():
            broken = copy.deepcopy(value)
            del broken[key]
            yield broken
            for replacement in corruptions(child):
                yield {**value, key: replacement}
    elif isinstance(value, list):
        for index, child in enumerate(value):
            yield value[:index] + value[index + 1:]
            for replacement in corruptions(child):
                yield [*value[:index], replacement, *value[index + 1:]]
    else:
        yield value + 1 if isinstance(value, int) else "corrupted"


def run(parent):
    with tempfile.TemporaryDirectory(dir=parent) as directory:
        root = Path(directory)
        archive = root / "golden.zip"
        sidecar = root / "golden_answer_key.json"
        export = root / "processing.csv"
        dat = root / "golden.dat"
        with ZipFile(archive, "w") as output:
            for index in (1, 2, 3):
                body = "heliotrope lantern amber" if index != 3 else "heliotropes amber lantern"
                content = 3 if index == 3 else 1
                message = (
                    "From: alice@example.com\r\nTo: bob@example.com\r\n"
                    "Date: Mon, 15 Jan 2024 12:00:00 +0000\r\nSubject: Audit\r\n"
                    f"Message-ID: <doc{content:08d}.19@mail.example.com>\r\n\r\n{body}"
                )
                output.writestr(f"{index:08d}.eml", message)
                output.writestr(f"{index:08d}.txt", body)
        dat.write_text("Control Number\x14Dedupe Group ID\n"
                       "DOC00000001\x14DOC00000001\nDOC00000002\x14DOC00000001\nDOC00000003\x14\n",
                       encoding="utf-8")
        export.write_text(EXPORT, encoding="utf-8")
        args = ["verify", str(archive), str(sidecar)]
        sidecar.write_text(json.dumps(KEY), encoding="utf-8")
        if verify([*args, str(export)]) != 0:
            raise AssertionError("hand-authored golden rejected")
        with contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()):
            for broken in corruptions(KEY):
                sidecar.write_text(json.dumps(broken), encoding="utf-8")
                if verify(args) == 0:
                    raise AssertionError(f"accepted corrupt key: {broken}")
            sidecar.write_text(json.dumps(KEY), encoding="utf-8")
            for broken in (EXPORT.replace("G7", "G8", 1), EXPORT.replace("0,1", "1,1"),
                           EXPORT.splitlines()[0], EXPORT + EXPORT.splitlines()[1]):
                export.write_text(broken, encoding="utf-8")
                if verify([*args, str(export)]) == 0:
                    raise AssertionError("accepted incorrect platform results")
            dat.unlink()
            if verify(args) == 0:
                raise AssertionError("accepted missing DAT")
