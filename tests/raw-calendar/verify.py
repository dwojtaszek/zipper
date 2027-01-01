"""Probe the published binary without relying on the host's timezone database."""

import os
import subprocess
import sys
import tempfile
import unicodedata
import zipfile
from datetime import datetime, timezone
from pathlib import Path


def vectors():
    for zone, instant, before, after in (
        ("America/New_York", (3, 10, 7), -5, -4),
        ("America/New_York", (11, 3, 6), -4, -5),
        ("Europe/Berlin", (3, 31, 1), 1, 2),
        ("Europe/Berlin", (10, 27, 1), 2, 1),
    ):
        epoch = int(datetime(2024, *instant, tzinfo=timezone.utc).timestamp())
        yield f"{zone} {epoch - 1} {before * 3600}"
        yield f"{zone} {epoch} {after * 3600}"
    for zone, minutes in (
        ("UTC", 0),
        ("Asia/Tokyo", 540),
        ("Asia/Shanghai", 480),
        ("Asia/Singapore", 480),
        ("Asia/Kolkata", 330),
        ("Asia/Kathmandu", 345),
    ):
        yield f"{zone} 1704067200 {minutes * 60}"
    yield f"gap-seconds {143 * 3600}"
    # UTC expectations are fixed independently of the embedded and host zone data.
    for zone, date, start, stop, fits in (
        ("America/New_York", "2024-03-10", "2024-03-10T05", "2024-03-11T04", True),
        ("America/New_York", "2024-11-03", "2024-11-03T04", "2024-11-04T05", True),
        ("Asia/Tokyo", "2024-02-29", "2024-02-28T15", "2024-02-29T15", True),
        ("Asia/Tokyo", "1980-01-01", "1979-12-31T15", "1980-01-01T15", False),
        ("UTC", "1980-01-01", "1980-01-01T00", "1980-01-02T00", True),
        ("UTC", "2038-01-18", "2038-01-18T00", "2038-01-19T00", True),
        ("America/New_York", "2038-01-18", "2038-01-18T05", "2038-01-19T05", False),
        ("UTC", "2038-01-19", "2038-01-19T00", "2038-01-20T00", False),
    ):
        begin, end = (
            int(datetime.fromisoformat(value).replace(tzinfo=timezone.utc).timestamp())
            for value in (start, stop)
        )
        yield f"day {zone} {date} {begin} {end} {fits}"
    yield "anchor 2024-03-08 2024-03-09 False"
    yield "anchor 2024-03-09 2024-03-09 True"
    yield "anchor 2024-03-14 2024-03-15 True"
    yield "anchor 2024-03-15 2024-03-15 False"


def without_zone_data(binary, root):
    """Linux only: run with the system zone directory replaced by an empty one."""
    return [
        "bwrap",
        *("--ro-bind", "/", "/", "--dev", "/dev", "--proc", "/proc"),
        *("--bind", str(root), str(root), "--tmpfs", "/usr/share/zoneinfo"),
        "--unshare-net",
        *("sh", "-c", 'test -z "$(ls -A /usr/share/zoneinfo)" && exec "$0"'),
        str(binary),
    ]


def run(binary, host, isolated=False):
    with tempfile.TemporaryDirectory() as work:
        root = Path(work)
        for i, title in enumerate(("Cafe\u0301", "Café"), 1):
            (root / f"title-{i}.txt").write_text(
                unicodedata.normalize("NFC", title), encoding="utf-8"
            )
        env = dict(os.environ, TZ=host, TZDIR=str(root / "absent"))
        lines = subprocess.check_output(
            without_zone_data(binary, root) if isolated else [binary],
            cwd=root,
            env=env,
            text=True,
            timeout=30,
        ).splitlines()
        expected = list(vectors())
        if lines[1:-3] != expected:
            raise ValueError(f"{host}: expected {expected}, observed {lines}")
        nfc = ["normalized C3A9", "normalized C3A9", "normalized C3A8"]
        noop = ["normalized 65CC81", "normalized C3A9", "normalized 65CC80"]
        if lines[-3:] not in (nfc, noop):
            raise ValueError(f"Unexpected normalization: {lines[-3:]}")
        print(
            host,
            lines[0],
            "runtime NFC:",
            "PASS" if lines[-3:] == nfc else "UNAVAILABLE (no-op)",
        )
        archive = root / "names.zip"
        with zipfile.ZipFile(archive) as z:
            names = ["owner/Documents/Café-1.txt", "owner/Documents/Café-2.txt"]
            if z.namelist() != names:
                raise ValueError(f"Unexpected paths: {z.namelist()}")
            for name in names:
                extracted = Path(z.extract(name, root))
                if extracted.read_text(encoding="utf-8") != name:
                    raise ValueError(f"Incorrect payload for {name}")
            if (root / names[0]).samefile(root / names[1]):
                raise ValueError("Equivalent titles collided")
        return lines, archive.read_bytes()


if __name__ == "__main__":
    executable = Path(sys.argv[1]).resolve(strict=True)
    first = run(executable, "UTC")
    if first != run(executable, "Pacific/Honolulu"):
        raise ValueError("Host-dependent output")
    if sys.argv[2:] == ["--without-zone-data"]:
        if first != run(executable, "Europe/Berlin", isolated=True):
            raise ValueError("Output depends on system zone data")
        print("Same output with an empty system zone directory.")
    print(
        "Offsets, civil intervals, cross-zone anchors, 143-hour gap, author-time NFC, extraction and replay passed."
    )
