#!/usr/bin/env python3
"""Search a Shape File and optional regenerated delivery for source values.

Pass: zero source values of four characters or more appear, except header names
the human approved (the Shape File columns[].name list). Fail: one value found.

Usage:
  check-shape-leaks.py SOURCE_DELIVERY SHAPE_FILE [REGENERATED_DELIVERY]
"""

from __future__ import annotations

import hashlib
import json
import sys
from pathlib import Path


def extract_values(data: bytes) -> list[str]:
    text = data.decode("utf-8", errors="replace")
    if text.startswith("\ufeff"):
        text = text[1:]
    values: list[str] = []
    field: list[str] = []
    in_quotes = False
    quote = None
    # DAT thorn / CSV quote
    for ch in text:
        if quote is None and ch in ('"', "\xfe"):
            quote = ch
            in_quotes = True
            continue
        if in_quotes and quote is not None:
            if ch == quote:
                in_quotes = False
                quote = None
            else:
                field.append(ch)
            continue
        if ch in (",", "\x14", "\n", "\r"):
            values.append("".join(field))
            field = []
            continue
        field.append(ch)
    if field:
        values.append("".join(field))
    return values


def main(argv: list[str]) -> int:
    if len(argv) not in (3, 4):
        print("Usage: check-shape-leaks.py SOURCE_DELIVERY SHAPE_FILE [REGENERATED_DELIVERY]", file=sys.stderr)
        return 2

    source = Path(argv[1]).read_bytes()
    shape_path = Path(argv[2])
    shape_text = shape_path.read_text(encoding="utf-8")
    shape = json.loads(shape_text)
    approved = {column.get("name", "") for column in shape.get("columns", [])}

    secrets = []
    for value in extract_values(source):
        if len(value) >= 4 and value not in approved:
            secrets.append(value)

    # Unique, longest first so a nested leak is still named.
    seen: set[str] = set()
    ordered: list[str] = []
    for secret in sorted(set(secrets), key=len, reverse=True):
        if secret not in seen:
            seen.add(secret)
            ordered.append(secret)

    targets = [("shape", shape_text)]
    if len(argv) == 4:
        targets.append(("regenerated delivery", Path(argv[3]).read_text(encoding="utf-8", errors="replace")))

    leaked = False
    for label, haystack in targets:
        for secret in ordered:
            if secret and secret in haystack:
                digest = hashlib.sha256(secret.encode("utf-8", errors="replace")).hexdigest()[:12]
                print(
                    f"FAIL: source value leaked into {label}: len={len(secret)} sha256={digest}",
                    file=sys.stderr,
                )
                leaked = True

    if leaked:
        return 1

    print(f"PASS: {len(ordered)} source values of 4+ characters absent from shape"
          + (" and regenerated delivery" if len(argv) == 4 else "")
          + f"; {len(approved)} approved header names.")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
