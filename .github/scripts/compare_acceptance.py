"""Compare ordered seeded Standard deliveries across native release candidates."""
import hashlib
import json
from pathlib import Path
import re
import sys

ASSETS = ("zipper-linux-x64", "zipper-win-x64.exe", "zipper-osx-arm64")
EXPECTED_ARGS = [
    "--type", "pdf", "--count", "3", "--seed", "42",
    "--load-file-format", "csv", "--with-text",
]
SHA256_RE = re.compile(r"[a-f0-9]{64}")


def valid_entries(entries):
    if not isinstance(entries, list) or not entries:
        return False
    for entry in entries:
        if (not isinstance(entry, list) or len(entry) != 2
                or not isinstance(entry[0], str) or not entry[0]
                or not isinstance(entry[1], str) or not SHA256_RE.fullmatch(entry[1])):
            return False
    return len({entry[0] for entry in entries}) == len(entries)


def valid_rows(rows):
    if not isinstance(rows, list) or not rows:
        return False
    for row in rows:
        if (not isinstance(row, list) or len(row) != 3
                or not all(isinstance(value, str) and value for value in row)):
            return False
    return all(len({row[i] for row in rows}) == len(rows) for i in range(3))


def _load_sample(directory, name, sha, expected_version):
    matches = [p for p in directory.rglob(name) if p.is_file()]
    if len(matches) != 1:
        raise ValueError(f"Incomplete evidence for {name}")
    candidate = matches[0]
    evidence_path = candidate.with_name("acceptance.json")
    try:
        record = json.loads(evidence_path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError) as error:
        raise ValueError(f"Incomplete evidence for {name}: {error}") from error
    sample = record.get("standard") if isinstance(record, dict) else None
    if (not isinstance(record, dict) or record.get("file") != name
            or record.get("source_sha") != sha
            or record.get("sha256") != hashlib.sha256(candidate.read_bytes()).hexdigest()
            or not record.get("version")
            or (expected_version and record["version"] != expected_version)
            or not isinstance(sample, dict)
            or sample.get("seed") != 42
            or sample.get("args") != EXPECTED_ARGS
            or not isinstance(sample.get("os"), str) or not sample["os"]
            or not isinstance(sample.get("reader"), str) or not sample["reader"]):
        raise ValueError(f"Incomplete or mixed-revision evidence for {name}")
    entries = sample.get("entries")
    rows = sample.get("rows")
    if not valid_entries(entries) or not valid_rows(rows):
        raise ValueError(f"Incomplete or malformed Standard summary for {name}")
    return record["version"], sample


def _check_inventory_relationships(name, sample):
    entries = sample["entries"]
    rows = sample["rows"]
    pdfs = {e[0] for e in entries if e[0].endswith(".pdf")}
    txts = {e[0] for e in entries if e[0].endswith(".txt")}
    row_pdfs = {r[1] for r in rows}
    row_txts = {r[2] for r in rows}
    if row_pdfs != pdfs or row_txts != txts:
        raise ValueError(
            f"{name} Standard path relationships differ from archive inventory: "
            f"pdf_rows={sorted(row_pdfs)!r} vs pdf_entries={sorted(pdfs)!r}, "
            f"txt_rows={sorted(row_txts)!r} vs txt_entries={sorted(txts)!r}"
        )


def _diff_sequence(name, label, expected_items, actual_items):
    if len(expected_items) != len(actual_items):
        expected_keys = [item[0] for item in expected_items]
        actual_keys = [item[0] for item in actual_items]
        missing = [k for k in expected_keys if k not in actual_keys]
        extra = [k for k in actual_keys if k not in expected_keys]
        raise ValueError(
            f"{name} Standard {label} count differs ({len(expected_items)} vs {len(actual_items)}): "
            f"missing={missing!r} extra={extra!r}"
        )
    for index, (expected, actual) in enumerate(zip(expected_items, actual_items), 1):
        if actual != expected:
            raise ValueError(f"{name} Standard {label} {index} differs: {expected!r} vs {actual!r}")


def compare(directory, sha):
    # Validate every candidate's provenance and schema before comparing deliveries so
    # missing or mixed-revision evidence on a later asset is never masked by an earlier diff.
    loaded = []
    version = None
    for name in ASSETS:
        version, sample = _load_sample(directory, name, sha, version)
        loaded.append((name, version, sample))

    for name, ver, sample in loaded:
        print(f"{name} version={ver} os={sample['os']} reader={sample['reader']}")

    baseline_name, _, baseline = loaded[0]
    _check_inventory_relationships(baseline_name, baseline)
    if len(baseline["entries"]) != 6 or len(baseline["rows"]) != 3:
        raise ValueError(
            f"{baseline_name} Standard baseline count unexpected: "
            f"entries={len(baseline['entries'])} rows={len(baseline['rows'])}"
        )
    for name, _, sample in loaded[1:]:
        _diff_sequence(name, "entry", baseline["entries"], sample["entries"])
        _diff_sequence(name, "row", baseline["rows"], sample["rows"])
        _check_inventory_relationships(name, sample)


if __name__ == "__main__":
    if len(sys.argv) != 3:
        raise SystemExit("Usage: compare_acceptance.py <artifacts-dir> <source-sha>")
    compare(Path(sys.argv[1]), sys.argv[2])
