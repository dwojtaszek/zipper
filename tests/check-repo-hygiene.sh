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
git ls-files -z -- 'src/*' | python3 -c '
import os
import sys

limit = int(sys.argv[1])
oversized = []
for path in sys.stdin.buffer.read().split(b"\0"):
    if not path or path.endswith((b".json", b".dat", b".opt")):
        continue
    try:
        if os.path.getsize(path) > limit:
            oversized.append(os.fsdecode(path))
    except FileNotFoundError:
        continue  # Tracked file deleted in the working tree.
if oversized:
    print(f"ERROR: Files exceeding {limit} bytes found:", file=sys.stderr)
    print(*oversized, sep="\n", file=sys.stderr)
    sys.exit(1)
' "$MAX_BYTES"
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
