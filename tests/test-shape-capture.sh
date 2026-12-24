#!/usr/bin/env bash
# Shape Capture E2E: capture a failing delivery, refuse leaks, regenerate, reproduce.
set -euo pipefail

echo "========================================"
echo "Shape Capture tests"
echo "========================================"
echo

REPO_ROOT="$(pwd)"
TEST_DIR="./results/zipper-shape-capture-$$"

# shellcheck source=./_zipper-cli.sh
source "$(dirname "$0")/_zipper-cli.sh"

cleanup() {
    if [[ -d "$TEST_DIR" ]]; then
        rm -rf "$TEST_DIR"
    fi
}
trap cleanup EXIT

mkdir -p "$TEST_DIR"
cd "$TEST_DIR"

python3 - <<'PY'
from pathlib import Path
col = "\x14"
quote = "\xfe"
def row(*fields):
    return col.join(quote + f + quote for f in fields)
secret = "AcmeCorpSecretClientName"
text = row("CONTROL NUMBER", "FILE PATH") + "\r\n" + row("DOC00000001", secret) + col + quote + "PrivyWitnessExhibit" + quote + "\r\n"
Path("failing.dat").write_bytes(text.encode("utf-8"))
PY

echo "Capturing shape from failing delivery..."
CAPTURE_OUT="$(zipper --capture-shape failing.dat --shape-output failing.shape.json)"
echo "$CAPTURE_OUT"
if [[ ! -f failing.shape.json ]]; then
    echo "✗ Shape File was not written."
    exit 1
fi
if [[ "$CAPTURE_OUT" != *"Shape Review"* ]]; then
    echo "✗ Capture did not print the Shape Review reminder."
    exit 1
fi

echo "Checking Shape File for leaked source values..."
python3 "$REPO_ROOT/tests/check-shape-leaks.py" failing.dat failing.shape.json

echo "Regeneration without Shape Review must fail..."
if zipper --regenerate-from-shape failing.shape.json --seed 42 --output-path ./synthetic-denied; then
    echo "✗ Regeneration succeeded without Shape Review."
    exit 1
fi

echo "Regenerating synthetic delivery..."
zipper --regenerate-from-shape failing.shape.json --shape-reviewed --seed 42 --output-path ./synthetic
SYNTH=$(find ./synthetic -maxdepth 1 -type f | head -n 1)
if [[ -z "$SYNTH" ]]; then
    echo "✗ Synthetic delivery was not written."
    exit 1
fi

python3 "$REPO_ROOT/tests/check-shape-leaks.py" failing.dat failing.shape.json "$SYNTH"

echo "Default generation without shape flags still writes an Archive..."
zipper --type pdf --count 1 --seed 42 --output-path ./default-gen
if ! find ./default-gen -maxdepth 1 -name '*.zip' | grep -q .; then
    echo "✗ Default generation produced no Archive."
    exit 1
fi

echo "✓ Shape Capture tests passed."
