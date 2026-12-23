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

echo "Generating Answer Key archive..."
zipper --type eml --count 100 --seed 42 --answer-key --duplicate-rate 20 --attachment-rate 30 --output-path "$TEST_DIR"

ZIP_FILE=$(find "$TEST_DIR" -maxdepth 1 -name '*.zip' | head -n 1)
ANSWER_FILE=$(find "$TEST_DIR" -maxdepth 1 -name '*_answer_key.json' | head -n 1)

if [[ -z "$ZIP_FILE" || -z "$ANSWER_FILE" ]]; then
    echo "✗ Archive or Answer Key sidecar was not written."
    exit 1
fi

echo "Verifying duplicate groups..."
python3 "$REPO_ROOT/tests/verify_answer_key.py" "$ZIP_FILE" "$ANSWER_FILE"

COPIES=$(python3 -c "import json,sys; d=json.load(open(sys.argv[1])); print(sum(len(g['copies']) for g in d['duplicateGroups']))" "$ANSWER_FILE")
if [[ "$COPIES" -ne 20 ]]; then
    echo "✗ Expected 20 extra copies, found $COPIES"
    exit 1
fi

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

echo "✓ Answer Key tests passed."
