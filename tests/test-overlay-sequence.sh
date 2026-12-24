#!/usr/bin/env bash
# Overlay Sequence E2E: generate Relativity append/overlay files and verify the SQLite oracle.
set -euo pipefail

echo "========================================"
echo "Overlay Sequence tests"
echo "========================================"
echo

REPO_ROOT="$(pwd)"
TEST_DIR="./results/zipper-overlay-sequence-$$"

# shellcheck source=./_zipper-cli.sh
source "$(dirname "$0")/_zipper-cli.sh"

cleanup() {
    if [[ -d "$TEST_DIR" ]]; then
        rm -rf "$TEST_DIR"
    fi
}
trap cleanup EXIT

echo "Generating Overlay Sequence..."
zipper --overlay-sequence --seed 42 --output-path "$TEST_DIR"

if [[ ! -f "$TEST_DIR/expected-end-states.json" || ! -f "$TEST_DIR/00-first-load.dat" ]]; then
    echo "✗ Overlay Sequence files were not written."
    exit 1
fi

echo "Pass check: SQLite oracle matches every field and rejects planted errors..."
python3 "$REPO_ROOT/tests/verify_overlay_oracle.py" "$TEST_DIR"

ORIG_JSON="$TEST_DIR/expected-end-states.json.orig"
cp "$TEST_DIR/expected-end-states.json" "$ORIG_JSON"

echo "Fail check: one field differs without being a planted bad record..."
python3 - <<PY
import json
from pathlib import Path
path = Path("$TEST_DIR/expected-end-states.json")
data = json.loads(path.read_text(encoding="utf-8"))
data["steps"][-1]["documents"]["DOC00000001"]["Subject"] = "TAMPERED"
path.write_text(json.dumps(data), encoding="utf-8")
PY

if python3 "$REPO_ROOT/tests/verify_overlay_oracle.py" "$TEST_DIR"; then
    echo "✗ Oracle accepted a tampered expected end state."
    exit 1
fi
cp "$ORIG_JSON" "$TEST_DIR/expected-end-states.json"

echo "Fail check: planted shared Overlay Identifier silently treated as a load..."
python3 - <<PY
import json
from pathlib import Path
path = Path("$TEST_DIR/expected-end-states.json")
data = json.loads(path.read_text(encoding="utf-8"))
probe = data["errorProbes"][0]
probe["overlayIdentifier"] = "Control Number"
probe["identifier"] = "DOC00000004"
path.write_text(json.dumps(data), encoding="utf-8")
PY

if python3 "$REPO_ROOT/tests/verify_overlay_oracle.py" "$TEST_DIR"; then
    echo "✗ Oracle accepted a planted bad record as a successful overlay."
    exit 1
fi
cp "$ORIG_JSON" "$TEST_DIR/expected-end-states.json"

echo "Closed flag set: --answer-key is rejected..."
if zipper --overlay-sequence --seed 42 --answer-key --output-path "$TEST_DIR/with-ak"; then
    echo "✗ --overlay-sequence accepted --answer-key."
    exit 1
fi

echo "Default generation without --overlay-sequence still requires --type..."
if zipper --count 1 --output-path "$TEST_DIR/default-run"; then
    echo "✗ Default generation omitted --type unexpectedly."
    exit 1
fi

echo "✓ Overlay Sequence tests passed."
