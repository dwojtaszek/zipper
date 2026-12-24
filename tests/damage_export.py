#!/usr/bin/env python3
"""Copy a clean Production Set and apply one named round-trip damage class.

Independent of Zipper source. Usage:
    python3 tests/damage_export.py --class native-content-swapped --src DIR --dst DIR
"""

from __future__ import annotations

import argparse
import shutil
import sys
from datetime import datetime, timedelta
from pathlib import Path

COL = "\x14"
QUOTE = "\xfe"
DAMAGE_CLASSES = (
    "native-content-swapped",
    "extracted-text-swapped",
    "page-image-swapped",
    "extracted-text-emptied",
    "native-truncated",
    "sent-time-shifted",
    "custodian-blanked",
    "attachment-reparented",
    "native-deleted",
    "dat-row-dropped",
)


def strip_cell(value: str) -> str:
    if value.startswith(QUOTE) and value.endswith(QUOTE) and len(value) >= 2:
        return value[1:-1]
    return value


def wrap_cell(value: str, quoted: bool) -> str:
    if quoted:
        return f"{QUOTE}{value}{QUOTE}"
    return value


def parse_dat(path: Path) -> tuple[list[str], list[list[str]], list[str]]:
    text = path.read_text(encoding="utf-8-sig")
    lines = text.splitlines()
    if not lines:
        raise SystemExit(f"empty DAT: {path}")
    header_raw = lines[0].split(COL)
    header = [strip_cell(part) for part in header_raw]
    quoted = [part.startswith(QUOTE) for part in header_raw]
    rows = [line.split(COL) for line in lines[1:] if line]
    return header, rows, quoted


def write_dat(path: Path, header: list[str], rows: list[list[str]], quoted: list[bool]) -> None:
    def render(cells: list[str]) -> str:
        return COL.join(wrap_cell(cell, quoted[i] if i < len(quoted) else True) for i, cell in enumerate(cells))

    body = [render(header)] + [render(row) for row in rows]
    path.write_text("\n".join(body) + "\n", encoding="utf-8")


def files_under(root: Path, folder: str, suffix: str | None = None) -> list[Path]:
    directory = root / folder
    if not directory.is_dir():
        return []
    found = [path for path in directory.rglob("*") if path.is_file()]
    if suffix:
        found = [path for path in found if path.suffix.lower() == suffix.lower()]
    return sorted(found)


def distinct_pair(paths: list[Path]) -> tuple[Path, Path]:
    for i, left in enumerate(paths):
        left_bytes = left.read_bytes()
        for right in paths[i + 1 :]:
            if right.read_bytes() != left_bytes:
                return left, right
    raise SystemExit("need two files with different bytes")


def col_index(header: list[str], *names: str) -> int:
    upper = {name.upper(): i for i, name in enumerate(header)}
    for name in names:
        if name.upper() in upper:
            return upper[name.upper()]
    raise SystemExit(f"DAT missing column {names}")


def swap_files(left: Path, right: Path) -> None:
    first, second = left.read_bytes(), right.read_bytes()
    left.write_bytes(second)
    right.write_bytes(first)


def apply_damage(root: Path, damage: str) -> None:
    dat_path = root / "DATA" / "loadfile.dat"
    if damage == "native-content-swapped":
        natives = files_under(root, "NATIVES", ".eml") or files_under(root, "NATIVES")
        swap_files(*distinct_pair(natives))
        return
    if damage == "extracted-text-swapped":
        texts = files_under(root, "TEXT", ".txt")
        swap_files(*distinct_pair(texts))
        return
    if damage == "page-image-swapped":
        images = files_under(root, "IMAGES", ".tif")
        swap_files(*distinct_pair(images))
        return
    if damage == "extracted-text-emptied":
        texts = files_under(root, "TEXT", ".txt")
        if not texts:
            raise SystemExit("no Extracted Text files")
        texts[0].write_bytes(b"")
        return
    if damage == "native-truncated":
        natives = files_under(root, "NATIVES")
        if not natives:
            raise SystemExit("no Native Files")
        blob = natives[0].read_bytes()
        natives[0].write_bytes(blob[: max(1, len(blob) // 2)])
        return
    if damage == "native-deleted":
        natives = files_under(root, "NATIVES")
        if not natives:
            raise SystemExit("no Native Files")
        natives[0].unlink()
        return

    header, rows, quoted = parse_dat(dat_path)
    if damage == "sent-time-shifted":
        idx = col_index(header, "EmailSentDate", "Date Sent")
        shifted = False
        for row in rows:
            raw = strip_cell(row[idx])
            if not raw:
                continue
            parsed = datetime.strptime(raw, "%Y-%m-%d %H:%M:%S")
            row[idx] = (parsed + timedelta(hours=5)).strftime("%Y-%m-%d %H:%M:%S")
            shifted = True
            break
        if not shifted:
            raise SystemExit("no EmailSentDate to shift")
        write_dat(dat_path, header, rows, quoted)
        return
    if damage == "custodian-blanked":
        idx = col_index(header, "CUSTODIAN", "Custodian")
        blanked = 0
        for row in rows:
            if strip_cell(row[idx]):
                row[idx] = ""
                blanked += 1
            if blanked >= 10:
                break
        if blanked == 0:
            raise SystemExit("no CUSTODIAN values to blank")
        write_dat(dat_path, header, rows, quoted)
        return
    if damage == "attachment-reparented":
        parent_idx = col_index(header, "PARENTDOCID")
        beg_idx = col_index(header, "BEGATTACH")
        bates_idx = col_index(header, "BATES_NUMBER", "DOCID")
        parents = [strip_cell(row[bates_idx]) for row in rows if not strip_cell(row[parent_idx])]
        if len(parents) < 2:
            raise SystemExit("need two family parents to reparent")
        moved = False
        for row in rows:
            parent = strip_cell(row[parent_idx])
            if parent and parent == parents[0]:
                row[parent_idx] = parents[1]
                row[beg_idx] = parents[1]
                moved = True
                break
        if not moved:
            raise SystemExit("no child row to reparent")
        write_dat(dat_path, header, rows, quoted)
        return
    if damage == "dat-row-dropped":
        if not rows:
            raise SystemExit("no DAT rows to drop")
        write_dat(dat_path, header, rows[:-1], quoted)
        return
    raise SystemExit(f"unknown damage class: {damage}")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--class", dest="damage", required=True, choices=DAMAGE_CLASSES)
    parser.add_argument("--src", required=True, type=Path)
    parser.add_argument("--dst", required=True, type=Path)
    args = parser.parse_args()
    if not args.src.is_dir():
        print(f"source is not a directory: {args.src}", file=sys.stderr)
        return 1
    if args.dst.exists():
        shutil.rmtree(args.dst)
    shutil.copytree(args.src, args.dst)
    apply_damage(args.dst, args.damage)
    print(f"applied {args.damage} -> {args.dst}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
