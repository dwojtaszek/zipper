#!/bin/bash
# Performance measurement script for Zipper CI perf guard.
# Runs three scenarios and emits JSON with wall time, peak RSS, and workload descriptions.
#
# Usage: ./tests/perf/measure.sh [path-to-zipper-binary] [--seed N]
# Output: JSON to stdout

set -euo pipefail
shopt -s inherit_errexit 2>/dev/null || true

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"

ZIPPER=""
SEED="${PERF_SEED:-42}"

while [[ $# -gt 0 ]]; do
    case "$1" in
        --seed)
            if [[ $# -lt 2 || ! "$2" =~ ^[0-9]+$ ]]; then
                echo "Error: --seed requires a non-negative integer" >&2
                exit 1
            fi
            SEED="$2"
            shift 2
            ;;
        -*)
            echo "Error: Unknown option: $1" >&2
            exit 1
            ;;
        *)
            if [[ -z "$ZIPPER" ]]; then
                ZIPPER="$1"
            else
                echo "Error: Unexpected argument: $1" >&2
                exit 1
            fi
            shift
            ;;
    esac
done

if [[ -z "$ZIPPER" ]]; then
    ZIPPER="$REPO_ROOT/src/bin/Release/net10.0/Zipper"
fi

if [[ ! "$SEED" =~ ^[0-9]+$ ]]; then
    echo "Error: --seed must be a non-negative integer (got: '$SEED')" >&2
    exit 1
fi

if [[ ! -x "$ZIPPER" ]]; then
    echo "Error: Zipper binary not found at $ZIPPER" >&2
    echo "Build with: dotnet publish src/Zipper.csproj -c Release" >&2
    exit 1
fi

TIME_CMD="${TIME_CMD:-/usr/bin/time}"
if [[ ! -x "$TIME_CMD" ]]; then
    if [[ "$TIME_CMD" == "/usr/bin/time" ]]; then
        echo "Error: /usr/bin/time not found (required for RSS measurement)" >&2
    else
        echo "Error: Time command not found at $TIME_CMD (required for RSS measurement)" >&2
    fi
    exit 1
fi

run_scenario() {
    local scenario_name="$1"
    shift
    local out_dir time_file err_file
    mkdir -p "$REPO_ROOT/results"
    out_dir=$(mktemp -d -p "$REPO_ROOT/results" perf_XXXXXX)
    time_file=$(mktemp)
    err_file=$(mktemp)

    trap 'rm -rf "$out_dir" "$time_file" "$err_file"' EXIT INT TERM

    local exit_code=0
    "$TIME_CMD" -o "$time_file" -f '%e %M' "$ZIPPER" "$@" --output-path "$out_dir" 2>"$err_file" >/dev/null || exit_code=$?

    if [[ $exit_code -ne 0 ]]; then
        if [[ -s "$err_file" ]]; then
            cat "$err_file" >&2
        fi
        echo "Error: Scenario '$scenario_name' failed (CLI exited with code $exit_code)" >&2
        rm -rf "$out_dir" "$time_file" "$err_file"
        trap - EXIT INT TERM
        return $exit_code
    fi

    local time_output
    time_output=$(cat "$time_file" 2>/dev/null || true)

    local wall_s rss_kb
    wall_s=$(echo "$time_output" | awk '{print $1}')
    rss_kb=$(echo "$time_output" | awk '{print $2}')

    if [[ -z "$wall_s" || -z "$rss_kb" ]] || ! [[ "$wall_s" =~ ^[0-9]+(\.[0-9]+)?$ ]] || ! [[ "$rss_kb" =~ ^[0-9]+$ ]]; then
        if [[ -s "$err_file" ]]; then
            cat "$err_file" >&2
        fi
        echo "Error: Scenario '$scenario_name' failed: malformed or missing timing output (got: '$time_output')" >&2
        rm -rf "$out_dir" "$time_file" "$err_file"
        trap - EXIT INT TERM
        return 1
    fi

    rm -rf "$out_dir" "$time_file" "$err_file"
    trap - EXIT INT TERM
    python3 - "$wall_s" "$rss_kb" "$@" <<'PYJSON'
import json
import sys

wall_s, rss_kb, *args = sys.argv[1:]
workload = {"version": 1}
while args:
    field = args.pop(0).removeprefix("--").lower()
    workload[field] = args.pop(0) if args and not args[0].startswith("--") else True

workload["mode"] = (
    "loadfile-only" if workload.pop("loadfile-only", False)
    else "production-set" if workload.pop("production-set", False)
    else "standard"
)
if "types" not in workload:
    workload["type"] = workload.get("type", "pdf").lower()
for field in ("seed", "count", "folders", "attachment-rate"):
    if field in workload:
        workload[field] = int(workload[field])

# Keep mix order and weights as supplied, since order can break allocation ties.
print(json.dumps({"wall_s": float(wall_s), "rss_kb": int(rss_kb), "workload": workload}))
PYJSON
}

# --- Scenarios ---

pdf_50k=$(run_scenario "pdf_50k" \
    --type pdf --count 50000 --folders 4 --with-metadata --seed "$SEED")

eml_20k=$(run_scenario "eml_20k" \
    --type eml --count 20000 --attachment-rate 30 --seed "$SEED")

loadfile_200k=$(run_scenario "loadfile_200k" \
    --loadfile-only --count 200000 --column-profile standard --seed "$SEED")

# --- Output JSON ---

cat <<EOF
{
  "pdf_50k": $pdf_50k,
  "eml_20k": $eml_20k,
  "loadfile_200k": $loadfile_200k
}
EOF
