#!/usr/bin/env bash
# check-repo-hygiene.sh — repo invariants that must hold in every clone:
# no oversized files in src/ (500 KB) and no swallowed test output (#973).
# Single source for the CI `lint` job (ci.yml), `dev.sh` (all/check), and the
# pre-push hook, so a push can never pass locally what CI would fail (#973
# needed an extra PR just to read a traceback this check would have caught).
#
# Usage: bash tests/check-repo-hygiene.sh
# Exit:  0 = clean, 1 = violation found

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$REPO_ROOT"

MAX_BYTES=$((500 * 1024))  # 500 KB
# Only tracked files count: a clean CI checkout and a dirty local workspace
# (bin/, obj/, TestResults/) must see the same repo.
oversized=""
while IFS= read -r -d '' file; do
    case "$file" in
        *.json|*.dat|*.opt) continue ;;
    esac
    size=$(wc -c <"$file" 2>/dev/null || echo 0)
    if [[ "$size" -gt "$MAX_BYTES" ]]; then
        oversized+="$file"$'\n'
    fi
done < <(git ls-files -z -- 'src/*')
if [[ -n "$oversized" ]]; then
    echo "ERROR: Files exceeding ${MAX_BYTES} bytes found:" >&2
    printf '%s' "$oversized" >&2
    exit 1
fi
echo "No oversized files detected (limit: ${MAX_BYTES} bytes)."

# unittest and runner.py output must never go to /dev/null — #973 needed an
# extra PR (#974) just to read the traceback. Tee to a log and cat on
# failure instead.
swallowed=$(grep -rnE '(python3? -m unittest|runner\.py)[^|]*([12]?>>?|&>>?) */dev/null' tests/ tools/ .github/ 2>/dev/null || true)
if [[ -n "$swallowed" ]]; then
    echo "ERROR: swallowed test output detected (tee to a log instead):" >&2
    echo "$swallowed" >&2
    exit 1
fi
echo "No swallowed test output detected."
