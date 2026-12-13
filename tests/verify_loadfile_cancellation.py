"""Check one DAT+OPT cancellation attempt before either runner discards its output."""
import json
import os
from pathlib import Path
import subprocess
import sys


def check_audit(path, audit, records):
    data = json.loads(audit.read_text(encoding="utf-8-sig"))
    if data["fileName"] != path.name or data["totalRecords"] != records:
        raise ValueError(f"{audit.name} must describe {records} records in {path.name}")


def check_completion(root, count):
    # Stream the missed run. A million documents can produce millions of OPT pages.
    dat, = root.glob("*.dat")
    opt, = root.glob("*.opt")
    with dat.open(encoding="utf-8-sig") as rows:
        header = rows.readline()
        if not header.startswith("þControl Numberþ\x14"):
            raise ValueError("Missing DAT header")
        columns = header.count("\x14")
        documents = 0
        for documents, row in enumerate(rows, 1):
            if not row.endswith("þ\n") or row.count("\x14") != columns:
                raise ValueError(f"Incomplete DAT record {documents}")
        if documents != count:
            raise ValueError(f"Expected {count} DAT records, found {documents}")
    check_audit(dat, dat.with_name(dat.stem + "_properties.json"), count)

    pages = documents = remaining = 0
    with opt.open("rb") as rows:
        for pages, row in enumerate(rows, 1):
            fields = row.rstrip(b"\r\n").split(b",")
            if len(fields) != 7 or not row.endswith(b"\n"):
                raise ValueError(f"Incomplete OPT page {pages}")
            if fields[3] == b"Y":
                if remaining:
                    raise ValueError(f"Incomplete OPT document {documents}")
                documents += 1
                remaining = int(fields[6])
            remaining -= 1
            if remaining < 0:
                raise ValueError(f"Unexpected OPT page {pages}")
    if documents != count or remaining:
        raise ValueError(f"Expected {count} complete OPT documents, found {documents}, missing {remaining} pages")
    check_audit(opt, opt.with_name(opt.name + "_properties.json"), pages)


def check_attempt(root, count, result):
    sentinel = root / "sentinel.txt"
    if sentinel.is_symlink() or sentinel.read_bytes() != b"sentinel data" + os.linesep.encode():
        raise ValueError("Sentinel modified")
    if result == "1,130":
        if set(root.iterdir()) != {sentinel}:
            raise ValueError("Leftover output after cancellation")
    elif result in ("0,0", "1,0"):
        check_completion(root, count)
    else:
        raise ValueError(f"Unexpected signal_sent,exit_code pair {result!r}")


def restart(root, command):
    check_attempt(root, 2, "1,130")
    result = subprocess.run([*command, "--loadfile-only", "--count", "2", "--seed", "42",
                             "--load-file-formats", "dat,opt", "--output-path", str(root)],
                            capture_output=True, timeout=30, check=False)
    if result.returncode:
        raise ValueError(f"Restart exited {result.returncode}: {result.stderr[-500:]!r}")
    check_attempt(root, 2, "0,0")
    dat, = root.glob("*.dat")
    if len(list(root.iterdir())) != 5 or not dat.with_suffix(".opt").is_file():
        raise ValueError("Unexpected restart inventory")
    rows = dat.read_text(encoding="utf-8-sig").splitlines()[1:]
    if [row.split("\x14")[0] for row in rows] != ["þDOC00000001þ", "þDOC00000002þ"]:
        raise ValueError("Unexpected Control Numbers after restart")
    # Windows refuses this operation if a process still holds a non-sharing handle.
    for path in root.iterdir():
        if path.suffix in (".dat", ".opt", ".json"):
            path.unlink()
    check_attempt(root, 2, "1,130")
    print("Fresh process verified two documents after interruption")


if __name__ == "__main__":
    if sys.argv[2] == "--restart":
        restart(Path(sys.argv[1]), sys.argv[3:])
    else:
        check_attempt(Path(sys.argv[1]), int(sys.argv[2]), sys.argv[3])
