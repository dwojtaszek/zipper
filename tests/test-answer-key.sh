#!/usr/bin/env bash
# Answer Key E2E: generate a seeded EML archive and verify Relativity/EDRM groups.
set -euo pipefail

echo "========================================"
echo "Answer Key tests"
echo "========================================"
echo

REPO_ROOT="$(pwd)"
TEST_DIR="./results/zipper-answer-key-$$"

# shellcheck source=./_zipper-cli.sh
source "$(dirname "$0")/_zipper-cli.sh"

cleanup() {
    if [[ -d "$TEST_DIR" ]]; then
        rm -rf "$TEST_DIR"
    fi
}
trap cleanup EXIT

mkdir -p "$TEST_DIR"

if [[ -n "${_ZIPPER_BIN:-}" ]]; then
    python3 tests/answer_key_matrix.py "$TEST_DIR" "$_ZIPPER_BIN"
else
    python3 tests/answer_key_matrix.py "$TEST_DIR" dotnet run -c Release --project "$_zipper_project" --
fi

echo "Generating Answer Key archive..."
zipper --type eml --count 100 --seed 42 --answer-key --duplicate-rate 20 --attachment-rate 30 --with-collection-metadata --output-path "$TEST_DIR"

ZIP_FILE=$(find "$TEST_DIR" -maxdepth 1 -name '*.zip' | head -n 1)
ANSWER_FILE=$(find "$TEST_DIR" -maxdepth 1 -name '*_answer_key.json' | head -n 1)

if [[ -z "$ZIP_FILE" || -z "$ANSWER_FILE" ]]; then
    echo "✗ Archive or Answer Key sidecar was not written."
    exit 1
fi

echo "Verifying duplicate groups, near misses, and search terms..."
python3 "$REPO_ROOT/tests/verify_answer_key.py" "$ZIP_FILE" "$ANSWER_FILE"

COPIES=$(python3 -c "import json,sys; d=json.load(open(sys.argv[1])); print(sum(len(g['copies']) for g in d['duplicateGroups']))" "$ANSWER_FILE")
if [[ "$COPIES" -ne 20 ]]; then
    echo "✗ Expected 20 extra copies, found $COPIES"
    exit 1
fi

NEAR=$(python3 -c "import json,sys; d=json.load(open(sys.argv[1])); print(len(d['nearMisses']))" "$ANSWER_FILE")
if [[ "$NEAR" -ne 6 ]]; then
    echo "✗ Expected 6 near misses, found $NEAR"
    exit 1
fi

ORIG_ANSWER="$TEST_DIR/answer.orig.json"
cp "$ANSWER_FILE" "$ORIG_ANSWER"

echo "Fail check: dropping one copy from the Answer Key..."
python3 - <<PY
import json
from pathlib import Path
path = Path("$ANSWER_FILE")
data = json.loads(path.read_text(encoding="utf-8"))
for group in data["duplicateGroups"]:
    if group["copies"]:
        group["copies"].pop()
        break
path.write_text(json.dumps(data), encoding="utf-8")
PY

if python3 "$REPO_ROOT/tests/verify_answer_key.py" "$ZIP_FILE" "$ANSWER_FILE"; then
    echo "✗ Checker accepted a tampered Answer Key."
    exit 1
fi
cp "$ORIG_ANSWER" "$ANSWER_FILE"

echo "Fail check: adding a near miss to a duplicate group..."
python3 - <<PY
import json
from pathlib import Path
path = Path("$ANSWER_FILE")
data = json.loads(path.read_text(encoding="utf-8"))
nm = data["nearMisses"][0]["id"]
data["duplicateGroups"][0]["copies"].append({"id": nm, "kind": "ExactCopy"})
path.write_text(json.dumps(data), encoding="utf-8")
PY

if python3 "$REPO_ROOT/tests/verify_answer_key.py" "$ZIP_FILE" "$ANSWER_FILE"; then
    echo "✗ Checker accepted a near miss added to a duplicate group."
    exit 1
fi
cp "$ORIG_ANSWER" "$ANSWER_FILE"

echo "Fail check: deleting one document from a search-term list..."
python3 - <<PY
import json
from pathlib import Path
path = Path("$ANSWER_FILE")
data = json.loads(path.read_text(encoding="utf-8"))
data["searchTerms"][0]["documents"].pop()
path.write_text(json.dumps(data), encoding="utf-8")
PY

if python3 "$REPO_ROOT/tests/verify_answer_key.py" "$ZIP_FILE" "$ANSWER_FILE"; then
    echo "✗ Checker accepted a truncated search-term list."
    exit 1
fi
cp "$ORIG_ANSWER" "$ANSWER_FILE"

echo "Fail check: swapping one member between two groups..."
python3 - <<PY
import json
from pathlib import Path
path = Path("$ANSWER_FILE")
data = json.loads(path.read_text(encoding="utf-8"))
groups = [g for g in data["duplicateGroups"] if g["copies"]]
a, b = groups[0], groups[1]
a_copy, b_copy = a["copies"].pop(), b["copies"].pop()
a["copies"].append(b_copy)
b["copies"].append(a_copy)
path.write_text(json.dumps(data), encoding="utf-8")
PY

if python3 "$REPO_ROOT/tests/verify_answer_key.py" "$ZIP_FILE" "$ANSWER_FILE"; then
    echo "✗ Checker accepted swapped duplicate-group members."
    exit 1
fi
cp "$ORIG_ANSWER" "$ANSWER_FILE"

DAT_FILE=$(find "$TEST_DIR" -maxdepth 1 -name '*.dat' | head -n 1)
if [[ -z "$DAT_FILE" ]]; then
    echo "✗ DAT Load File was not written."
    exit 1
fi

echo "Fail check: blanking one grouped Dedupe Group ID in the DAT..."
ORIG_DAT="$TEST_DIR/loadfile.orig.dat"
cp "$DAT_FILE" "$ORIG_DAT"
python3 - <<PY
from pathlib import Path
col, quote = "\x14", "\xfe"
path = Path("$DAT_FILE")
lines = path.read_text(encoding="utf-8").splitlines()
header = [part.strip(quote) for part in lines[0].split(col)]
group_idx = header.index("Dedupe Group ID")
out = [lines[0]]
blanked = False
for line in lines[1:]:
    cells = line.split(col)
    raw = cells[group_idx].strip(quote)
    if not blanked and raw:
        cells[group_idx] = quote + quote if cells[group_idx].startswith(quote) else ""
        blanked = True
    out.append(col.join(cells))
path.write_text("\n".join(out) + "\n", encoding="utf-8")
if not blanked:
    raise SystemExit("no grouped Dedupe Group ID to blank")
PY

if python3 "$REPO_ROOT/tests/verify_answer_key.py" "$ZIP_FILE" "$ANSWER_FILE"; then
    echo "✗ Checker accepted a DAT with a blank grouped Dedupe Group ID."
    exit 1
fi
cp "$ORIG_DAT" "$DAT_FILE"

echo "Generating Answer Key PDF archive..."
PDF_DIR="$TEST_DIR/pdf"
mkdir -p "$PDF_DIR"
zipper --type pdf --count 1000 --seed 42 --answer-key --duplicate-rate 20 --with-text --output-path "$PDF_DIR"

PDF_ZIP=$(find "$PDF_DIR" -maxdepth 1 -name '*.zip' | head -n 1)
PDF_ANSWER=$(find "$PDF_DIR" -maxdepth 1 -name '*_answer_key.json' | head -n 1)
if [[ -z "$PDF_ZIP" || -z "$PDF_ANSWER" ]]; then
    echo "✗ PDF Archive or Answer Key sidecar was not written."
    exit 1
fi

echo "Verifying PDF duplicate groups and Extracted Text..."
python3 "$REPO_ROOT/tests/verify_answer_key.py" "$PDF_ZIP" "$PDF_ANSWER"

PDF_COPIES=$(python3 -c "import json,sys; d=json.load(open(sys.argv[1])); print(sum(len(g['copies']) for g in d['duplicateGroups']))" "$PDF_ANSWER")
if [[ "$PDF_COPIES" -ne 200 ]]; then
    echo "✗ Expected 200 extra PDF copies, found $PDF_COPIES"
    exit 1
fi

echo "Fail check: blanking one PDF Extracted Text entry..."
BLANK_ZIP="$PDF_DIR/blanked.zip"
python3 - <<PY
import zipfile
src, dst = "$PDF_ZIP", "$BLANK_ZIP"
with zipfile.ZipFile(src) as zin, zipfile.ZipFile(dst, "w") as zout:
    blanked = False
    for info in zin.infolist():
        data = zin.read(info)
        name = info.filename.replace("\\\\", "/").lower()
        if not blanked and name.endswith(".txt") and "_attachment" not in name:
            data = b""
            blanked = True
        zout.writestr(info, data)
PY

if python3 "$REPO_ROOT/tests/verify_answer_key.py" "$BLANK_ZIP" "$PDF_ANSWER"; then
    echo "✗ Checker accepted a PDF archive with blank Extracted Text."
    exit 1
fi

echo "✓ Answer Key tests passed."
