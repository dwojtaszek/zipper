#!/usr/bin/env bash
# Runs TLA+ models (everystate) and Spock models (spock-cli) in specs/formal/.
# Each <Spec>.cfg must pass (exit 0); each <Spec>_mutant.cfg must violate an invariant (exit 12).
# Each <Spec>.spock must pass `spock check --json` (in-file expect=ok and expect=violation).

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
EVERYSTATE_VERSION="${EVERYSTATE_VERSION:-0.4.5}"

if command -v everystate >/dev/null 2>&1; then
    CHECKER=(everystate)
elif command -v npx >/dev/null 2>&1; then
    CHECKER=(npx --yes "everystate@${EVERYSTATE_VERSION}")
else
    echo "Error: neither 'everystate' nor 'npx' found on PATH." >&2
    exit 1
fi

checked=0
failed=0

for tla in "$SCRIPT_DIR"/*.tla; do
    [[ -f "$tla" ]] || continue
    base="${tla%.tla}"
    name="$(basename "$base")"
    cfg="${base}.cfg"
    mutant_cfg="${base}_mutant.cfg"

    if [[ ! -f "$cfg" ]]; then
        echo "ERROR: missing config $cfg for $tla" >&2
        failed=$((failed + 1))
        continue
    fi

    checked=$((checked + 1))
    set +e
    out=$("${CHECKER[@]}" -json -config "$cfg" "$tla" 2>&1)
    rc=$?
    set -e
    if [[ "$rc" -ne 0 ]]; then
        echo "FAIL: ${name} (${cfg}) exited ${rc} (expected 0)" >&2
        echo "$out" >&2
        failed=$((failed + 1))
    else
        echo "PASS: ${name} (${cfg##*/})"
    fi

    if [[ ! -f "$mutant_cfg" ]]; then
        echo "ERROR: missing mutant config $mutant_cfg for $tla" >&2
        failed=$((failed + 1))
    else
        checked=$((checked + 1))
        set +e
        mut_out=$("${CHECKER[@]}" -json -config "$mutant_cfg" "$tla" 2>&1)
        mut_rc=$?
        set -e
        if [[ "$mut_rc" -ne 12 ]]; then
            echo "FAIL: ${name} mutant (${mutant_cfg}) exited ${mut_rc} (expected 12)" >&2
            echo "$mut_out" >&2
            failed=$((failed + 1))
        else
            echo "PASS: ${name} mutant caught (${mutant_cfg##*/})"
        fi
    fi
done

if [[ "$checked" -eq 0 ]]; then
    echo "ERROR: no .tla models found in $SCRIPT_DIR" >&2
    exit 1
fi

# Spock v0.16 Typed TLA models: expect=ok plus in-file expect=invariant/property mutants.
# Pin spock-cli@0.16.0 (3-day cooldown). Do not use curl | sh.
SPOCK_CLI_VERSION="${SPOCK_CLI_VERSION:-0.16.0}"
if [[ -n "${SPOCK_BIN:-}" ]]; then
    SPOCK=("${SPOCK_BIN}")
elif command -v npx >/dev/null 2>&1; then
    SPOCK=(npx --yes --package="spock-cli@${SPOCK_CLI_VERSION}" spock)
else
    SPOCK=()
fi

spock_needed=0
for spec in "$SCRIPT_DIR"/*.spock; do
    [[ -f "$spec" ]] || continue
    spock_needed=1
    break
done

if [[ "$spock_needed" -eq 1 && ${#SPOCK[@]} -eq 0 ]]; then
    echo "ERROR: .spock models found but neither SPOCK_BIN nor npx is on PATH." >&2
    failed=$((failed + 1))
elif [[ "$spock_needed" -eq 1 ]]; then
    for spec in "$SCRIPT_DIR"/*.spock; do
        [[ -f "$spec" ]] || continue
        name="$(basename "$spec")"
        checked=$((checked + 1))
        set +e
        out=$("${SPOCK[@]}" check "$spec" --json 2>&1)
        rc=$?
        set -e
        if [[ "$rc" -ne 0 ]]; then
            echo "FAIL: ${name} exited ${rc} (expected 0)" >&2
            echo "$out" >&2
            failed=$((failed + 1))
        else
            echo "PASS: ${name}"
        fi
    done
fi

if [[ "$failed" -ne 0 ]]; then
    echo "Formal model checks failed: ${failed} failure(s) across ${checked} check(s)." >&2
    exit 1
fi

echo "Formal model checks passed: ${checked}/${checked}."
