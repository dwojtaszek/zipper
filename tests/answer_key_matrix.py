"""Check Answer Key boundaries and replay against the independent archive reader."""

import itertools
import json
import subprocess
import sys
import tempfile
from pathlib import Path
from zipfile import ZipFile

import answer_key_golden
from verify_answer_key import main as verify


def check(types, count, rate, seed, compression="deflate", indexes=()):
    with tempfile.TemporaryDirectory(dir=sys.argv[1]) as directory:
        root = Path(directory)
        command = [
            *sys.argv[2:], "--types" if ":" in types else "--type", types,
            "--count", str(count), "--seed", str(seed), "--answer-key",
            "--duplicate-rate", str(rate), "--compression", compression,
            "--with-collection-metadata", "--output-path", directory,
        ]
        if indexes:
            command.extend(["--record-indexes", ",".join(map(str, indexes))])
        subprocess.run(command, check=True, stdout=subprocess.DEVNULL)
        archive = next(root.glob("*.zip"))
        key = next(root.glob("*_answer_key.json"))
        answer = json.loads(key.read_text(encoding="utf-8-sig"))
        expected = len(indexes) if indexes else count
        if answer["documents"] != expected or verify(["verify", str(archive), str(key)]) != 0:
            raise AssertionError(command)
        with ZipFile(archive) as source:
            natives = {name: source.read(name) for name in source.namelist() if name.endswith((".pdf", ".eml"))}
        if len(natives) != expected:
            raise AssertionError(command)
        return natives, answer


def main():
    answer_key_golden.run(sys.argv[1])
    boundaries = [(1, 0), (7, 0), (99, 20), (100, 93), (100, 98), (101, 100), (203, 50), (1000, 20)]
    cases = itertools.product(("eml", "pdf"), ("store", "deflate", "bzip2"), boundaries)
    for seed, (kind, compression, (count, rate)) in enumerate(cases, 1):
        check(kind, count, rate, seed, compression)

    for kind in ("eml", "pdf", "pdf:50,eml:50", "eml:1,pdf:99"):
        full, answer = check(kind, 100, 20, 42)
        if sum(len(group["copies"]) for group in answer["duplicateGroups"]) != 20:
            raise AssertionError(kind)
        replay, _ = check(kind, 100, 20, 42, indexes=(9, 25, 30, 42, 77))
        if any(full[name] != content for name, content in replay.items()):
            raise AssertionError(f"Replay changed native bytes: {kind}")

    for kind in ("eml", "pdf"):
        _, answer = check(kind, 100, 100, 42)
        copies = answer["duplicateGroups"][0]["copies"]
        indexes = [int(copy["id"][3:]) for copy in copies[:3]]
        _, replay = check(kind, 100, 100, 42, indexes=indexes)
        if len(replay["duplicateGroups"][0]["copies"]) != 2:
            raise AssertionError("Copies lost their group when replay omitted the original")


if __name__ == "__main__":
    main()
