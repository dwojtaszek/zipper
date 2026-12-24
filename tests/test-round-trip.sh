#!/usr/bin/env bash
# Round-trip check E2E: generate a seeded Production Set, verify a clean copy,
# then apply each named damage class with an independent script.
set -euo pipefail

echo "========================================"
echo "Round-trip damage matrix tests"
echo "========================================"
echo

REPO_ROOT="$(pwd)"
TEST_DIR="./results/zipper-round-trip-$$"

# shellcheck source=./_zipper-cli.sh
source "$(dirname "$0")/_zipper-cli.sh"

cleanup() {
    if [[ -d "$TEST_DIR" ]]; then
        rm -rf "$TEST_DIR"
    fi
}
trap cleanup EXIT

if ! command -v zbarimg >/dev/null 2>&1; then
    if [[ "${GITHUB_ACTIONS:-}" == "true" && "$(uname -s)" == "Linux" ]]; then
        if command -v apt-get >/dev/null 2>&1; then
            sudo apt-get update -qq
            sudo apt-get install -y -qq zbar-tools
        fi
    fi
fi

ZBAR_ARGS=()
if ! command -v zbarimg >/dev/null 2>&1; then
    if [[ "${GITHUB_ACTIONS:-}" == "true" && "$(uname -s)" == "Linux" ]]; then
        echo "✗ zbarimg is required on Linux CI for page identity checks."
        exit 1
    fi
    echo "[ SKIP ] zbarimg is not installed; QR identities will not be decoded locally."
    ZBAR_ARGS=(--skip-zbar)
fi

mkdir -p "$TEST_DIR"

echo "Generating round-trip Production Set..."
zipper --type eml --count 20 --seed 42 --answer-key --duplicate-rate 20 \
    --attachment-rate 30 --production-set --round-trip-identity --with-families \
    --with-text --bates-prefix RT --output-path "$TEST_DIR/gen"

PROD_DIR=$(find "$TEST_DIR/gen" -type d -name 'PRODUCTION_*' -print -quit)
if [[ -z "$PROD_DIR" || ! -f "$PROD_DIR/DATA/loadfile.dat" ]]; then
    echo "✗ Production Set was not written."
    exit 1
fi

echo "Verifying clean delivery..."
python3 "$REPO_ROOT/tests/verify_round_trip.py" "$PROD_DIR" "${ZBAR_ARGS[@]}" --report "$TEST_DIR/clean.json"

CLASSES=(
    native-content-swapped
    extracted-text-swapped
    page-image-swapped
    extracted-text-emptied
    native-truncated
    sent-time-shifted
    custodian-blanked
    attachment-reparented
    native-deleted
    dat-row-dropped
)

for class in "${CLASSES[@]}"; do
    echo "Fail check: $class..."
    damaged="$TEST_DIR/damage-$class"
    python3 "$REPO_ROOT/tests/damage_export.py" --class "$class" --src "$PROD_DIR" --dst "$damaged"
    python3 "$REPO_ROOT/tests/verify_round_trip.py" "$damaged" --expected-class "$class" \
        "${ZBAR_ARGS[@]}" --report "$TEST_DIR/$class.json"
done

echo "✓ Round-trip damage matrix tests passed."
