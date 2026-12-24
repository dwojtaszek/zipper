#!/usr/bin/env python3
"""Independent SQLite oracle for Overlay Sequence end states (REQ-290).

Usage:
    python3 tests/verify_overlay_oracle.py SEQUENCE_DIR

Applies each Concordance DAT step with INSERT (append), UPDATE (overlay) or
INSERT/UPDATE (append-overlay), then compares the documents table to
expected-end-states.json. Planted error probes must be rejected with their
expected class. Python standard library sqlite3 only.
"""

from __future__ import annotations

import json
import sqlite3
import sys
from pathlib import Path

COL = "\x14"
QUOTE = "\xfe"
NEWLINE = "\xae"
CONTROL = "Control Number"
TAGS = "Tags"


def parse_dat(path: Path) -> tuple[list[str], list[dict[str, str]]]:
    raw = path.read_bytes()
    if raw.startswith(b"\xef\xbb\xbf"):
        raw = raw[3:]
    text = raw.decode("utf-8")
    lines = text.split("\r\n")
    if lines and lines[-1] == "":
        lines.pop()
    parsed = [parse_line(line) for line in lines]
    if not parsed:
        raise SystemExit(f"Empty load file: {path}")
    header = parsed[0]
    records = [dict(zip(header, row, strict=True)) for row in parsed[1:]]
    return header, records


def parse_line(line: str) -> list[str]:
    fields: list[str] = []
    i = 0
    length = len(line)
    while i < length:
        if line[i] != QUOTE:
            raise SystemExit(f"Expected quote delimiter at {i} in {line!r}")
        i += 1
        buf: list[str] = []
        while i < length:
            if line[i] == QUOTE:
                if i + 1 < length and line[i + 1] == QUOTE:
                    buf.append(QUOTE)
                    i += 2
                    continue
                i += 1
                break
            buf.append(line[i])
            i += 1
        fields.append("".join(buf).replace(NEWLINE, "\n"))
        if i < length:
            if line[i] != COL:
                raise SystemExit(f"Expected column delimiter at {i} in {line!r}")
            i += 1
    return fields


def quoted(name: str) -> str:
    return '"' + name.replace('"', '""') + '"'


def create_table(conn: sqlite3.Connection, columns: list[str]) -> None:
    cols = ", ".join(f"{quoted(col)} TEXT NOT NULL" for col in columns)
    conn.execute(f"CREATE TABLE documents ({cols})")


def fetch_all(conn: sqlite3.Connection, columns: list[str]) -> dict[str, dict[str, str]]:
    order = quoted(CONTROL)
    col_sql = ", ".join(quoted(col) for col in columns)
    rows = conn.execute(f"SELECT {col_sql} FROM documents ORDER BY {order} COLLATE BINARY").fetchall()
    result: dict[str, dict[str, str]] = {}
    for row in rows:
        record = {columns[i]: row[i] for i in range(len(columns))}
        result[record[CONTROL]] = record
    return result


def split_tags(value: str) -> list[str]:
    if not value:
        return []
    return value.split(";")


def merge_tags(existing: str, incoming: str) -> str:
    seen: set[str] = set()
    result: list[str] = []
    for part in split_tags(existing) + split_tags(incoming):
        if part and part not in seen:
            seen.add(part)
            result.append(part)
    return ";".join(result)


def overlay_values(
    existing: dict[str, str],
    incoming: dict[str, str],
    columns: list[str],
    multi_value: str | None,
) -> dict[str, str]:
    updated = {col: incoming.get(col, "") for col in columns}
    if multi_value == "merge":
        updated[TAGS] = merge_tags(existing.get(TAGS, ""), incoming.get(TAGS, ""))
    return updated


def insert_row(conn: sqlite3.Connection, columns: list[str], record: dict[str, str]) -> None:
    placeholders = ", ".join("?" for _ in columns)
    col_sql = ", ".join(quoted(col) for col in columns)
    conn.execute(
        f"INSERT INTO documents ({col_sql}) VALUES ({placeholders})",
        [record.get(col, "") for col in columns],
    )


def update_row(
    conn: sqlite3.Connection,
    columns: list[str],
    overlay_id: str,
    identifier: str,
    record: dict[str, str],
) -> None:
    assignments = ", ".join(f"{quoted(col)} = ?" for col in columns)
    conn.execute(
        f"UPDATE documents SET {assignments} WHERE {quoted(overlay_id)} = ?",
        [record.get(col, "") for col in columns] + [identifier],
    )


def matches(conn: sqlite3.Connection, overlay_id: str, identifier: str) -> list[sqlite3.Row]:
    return conn.execute(
        f"SELECT {quoted(CONTROL)} FROM documents WHERE {quoted(overlay_id)} = ?",
        (identifier,),
    ).fetchall()


def apply_records(
    conn: sqlite3.Connection,
    columns: list[str],
    records: list[dict[str, str]],
    mode: str,
    overlay_id: str,
    multi_value: str | None,
) -> list[tuple[str, str]]:
    errors: list[tuple[str, str]] = []
    seen: dict[str, int] = {}
    skip: set[int] = set()
    for index, record in enumerate(records):
        ident = record.get(overlay_id, "")
        if ident in seen:
            errors.append((ident, "identifier-duplicate-in-file"))
            skip.add(index)
        else:
            seen[ident] = index

    for index, record in enumerate(records):
        if index in skip:
            continue
        ident = record.get(overlay_id, "")
        if ident == "":
            errors.append((ident, "identifier-empty"))
            continue
        found = matches(conn, overlay_id, ident)
        if mode == "append":
            if found:
                errors.append((ident, "identifier-already-exists"))
                continue
            insert_row(conn, columns, record)
        elif mode == "overlay":
            if len(found) == 0:
                errors.append((ident, "identifier-not-in-workspace"))
                continue
            if len(found) > 1:
                errors.append((ident, "shared-overlay-identifier"))
                continue
            existing = fetch_all(conn, columns)[found[0][0]]
            update_row(conn, columns, overlay_id, ident, overlay_values(existing, record, columns, multi_value))
        elif mode == "append-overlay":
            if len(found) > 1:
                errors.append((ident, "shared-overlay-identifier"))
                continue
            if len(found) == 0:
                insert_row(conn, columns, record)
            else:
                existing = fetch_all(conn, columns)[found[0][0]]
                update_row(conn, columns, overlay_id, ident, overlay_values(existing, record, columns, multi_value))
        else:
            raise SystemExit(f"Unknown import mode {mode!r}")
    return errors


def compare_documents(actual: dict[str, dict[str, str]], expected: dict[str, dict[str, str]], label: str) -> None:
    extra = sorted(set(actual) - set(expected))
    missing = sorted(set(expected) - set(actual))
    if extra or missing:
        raise SystemExit(f"{label}: document set mismatch extra={extra} missing={missing}")
    for doc_id, expected_row in expected.items():
        actual_row = actual[doc_id]
        for field, value in expected_row.items():
            if actual_row.get(field, "") != value:
                raise SystemExit(
                    f"{label}: {doc_id} field {field!r} expected {value!r} got {actual_row.get(field, '')!r}"
                )


def verify(sequence_dir: Path) -> None:
    manifest_path = sequence_dir / "expected-end-states.json"
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    if manifest.get("schemaVersion") != 1:
        raise SystemExit("expected-end-states.json schemaVersion must be 1")
    columns: list[str] = manifest["headerColumns"]
    conn = sqlite3.connect(":memory:")
    conn.row_factory = sqlite3.Row
    create_table(conn, columns)

    for step in manifest["steps"]:
        _header, records = parse_dat(sequence_dir / step["file"])
        errors = apply_records(
            conn,
            columns,
            records,
            step["mode"],
            step.get("overlayIdentifier") or manifest["overlayIdentifier"],
            step.get("multiValueOverlay"),
        )
        if errors:
            raise SystemExit(f"step {step['id']}: unexpected errors {errors}")
        compare_documents(fetch_all(conn, columns), step["documents"], f"step {step['id']}")

    snapshot = fetch_all(conn, columns)
    for probe in manifest["errorProbes"]:
        _header, records = parse_dat(sequence_dir / probe["file"])
        conn.execute("SAVEPOINT probe")
        errors = apply_records(
            conn,
            columns,
            records,
            probe["mode"],
            probe["overlayIdentifier"],
            multi_value=None,
        )
        conn.execute("ROLLBACK TO SAVEPOINT probe")
        conn.execute("RELEASE SAVEPOINT probe")
        classes = [cls for _ident, cls in errors]
        if probe["class"] not in classes:
            raise SystemExit(
                f"probe {probe['id']}: expected error class {probe['class']!r}, got {errors!r}"
            )
        if fetch_all(conn, columns) != snapshot:
            raise SystemExit(f"probe {probe['id']}: planted bad record silently loaded")

    print(
        f"REQ-290 overlay oracle: {len(manifest['steps'])} steps matched, "
        f"{len(manifest['errorProbes'])} probes rejected"
    )


def main() -> int:
    if len(sys.argv) != 2:
        print("Usage: python3 tests/verify_overlay_oracle.py SEQUENCE_DIR", file=sys.stderr)
        return 2
    verify(Path(sys.argv[1]))
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except SystemExit:
        raise
    except Exception as exc:
        print(f"Oracle failed: {exc}", file=sys.stderr)
        sys.exit(1)
