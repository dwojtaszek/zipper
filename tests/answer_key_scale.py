"""Opt-in million-record PDF and sparse replay check. Run from the repo root with a built CLI."""

import hashlib
import json
import subprocess
import sys
import tempfile
import time
from pathlib import Path
from zipfile import ZipFile

from verify_answer_key import extract_pdf_words, main as verify, term_pattern


def generate(root, count, indexes=()):
    command = [
        sys.argv[1], "--type", "pdf", "--count", str(count), "--seed", "42",
        "--answer-key", "--duplicate-rate", "20", "--output-path", str(root),
    ]
    if indexes:
        command.extend(["--record-indexes", ",".join(map(str, indexes))])
    subprocess.run(command, stdout=subprocess.DEVNULL, check=True)
    return next(root.glob("*.zip")), next(root.glob("*_answer_key.json"))


def run(root, count):
    if count < 200 or count % 100:
        raise ValueError("count must be a multiple of 100 and at least 200")
    start = time.monotonic()
    archive, key = generate(root / "full", count)
    print(f"Generated {count} PDFs in {time.monotonic() - start:.1f}s", flush=True)
    answer = json.loads(key.read_bytes())
    copies = {copy["id"]: group["original"] for group in answer["duplicateGroups"] for copy in group["copies"]}
    if answer["documents"] != count or len(copies) != count // 5:
        raise AssertionError("incorrect document or copy count")
    terms = [(term_pattern(item["term"]), set(item["documents"])) for item in answer["searchTerms"]]
    if {item["term"] for item in answer["searchTerms"]} != {"heliotrope", '"amber lantern"'}:
        raise AssertionError("missing search terms")
    indexes = {1, 99, 100, 101, count // 2, count - 1, count}
    for group in (answer["duplicateGroups"][0], answer["duplicateGroups"][-1]):
        indexes.add(int(group["original"][3:]))
        indexes.update(int(copy["id"][3:]) for copy in group["copies"])
    indexes.update(int(miss["id"][3:]) for miss in answer["nearMisses"][:6])
    del answer
    hashes = {}
    with ZipFile(archive) as source:
        if len(source.filelist) != 2 * count:
            raise AssertionError("incorrect ZIP entry count")
        for index in range(1, count + 1):
            stem = f"folder_001/{index:08d}"
            control = f"DOC{index:08d}"
            pdf = source.read(stem + ".pdf")
            text = source.read(stem + ".txt").decode("utf-8")
            if extract_pdf_words(pdf) != text.split():
                raise AssertionError(f"PDF/text mismatch: {control}")
            for pattern, expected in terms:
                if pattern.search(text):
                    expected.remove(control)
            digest = hashlib.sha256(pdf).digest()
            original = copies.get(control, control)
            if hashes.setdefault(digest, original) != original:
                raise AssertionError(f"unexpected duplicate: {control}")
        if len(hashes) != count - len(copies) or any(expected for _, expected in terms):
            raise AssertionError("missing duplicates or search hits")
        replay, replay_key = generate(root / "replay", count, sorted(indexes))
        if verify(["verify", str(replay), str(replay_key)]) != 0:
            raise AssertionError("replay key mismatch")
        with ZipFile(replay) as subset:
            for index in indexes:
                for extension in ("pdf", "txt"):
                    name = f"folder_001/{index:08d}.{extension}"
                    if source.read(name) != subset.read(name):
                        raise AssertionError(f"replay changed {name}")
    print(f"PASS: {count} PDFs, {len(copies)} copies, {len(indexes)} replay records in {time.monotonic() - start:.1f}s")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(dir="results") as directory:
        run(Path(directory), int(sys.argv[2]) if len(sys.argv) > 2 else 1_000_000)
