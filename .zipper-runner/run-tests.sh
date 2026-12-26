#!/usr/bin/env bash
# Run independent modules in separate interpreters so temporary globals stay isolated.
set -euo pipefail
cd "$(dirname "$0")/.."
suite=${1:-.zipper-runner/tests}
modules=("$suite"/test*.py)
[[ -f "${modules[0]}" ]] || { echo "No test modules found in $suite" >&2; exit 1; }
printf '%s\0' "${modules[@]##*/}" |
    xargs -0 -n 1 -P 4 python3 -m unittest discover -s "$suite" -p
