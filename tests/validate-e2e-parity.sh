#!/usr/bin/env bash
# validate-e2e-parity.sh — detect drift between the Linux (.sh) and Windows
# (.bat) E2E orchestrators. Both must run the same inline "Test Case N" cases
# and the same sub-script suites, so a test added on one side cannot be
# silently dropped on the other (#624).
#
# Detection relies on the established invocation conventions:
#   inline cases:  run_test_case "Test Case N: ..." (both runners) and custom
#                  blocks announced via a "START: Test Case N: ..." print line
#   sub-scripts:   bash ./<repo-relative-path>.sh  |  call .\<path>.bat
# Invoke new suites in exactly these forms or the gate cannot see them.
#
# The .bat side carries one extra rule (#1040): every `call .\tests\*.bat` must be
# followed, as the next significant statement (blank lines, REM, and :: comments
# are skipped), by an `if errorlevel 1` guard that exits non-zero — either the
# single-line form `if errorlevel 1 exit /b 1` or a block containing `exit /b 1`.
# A child that returns non-zero and is not aborted is a silent pass. The .sh side
# already does this with `|| print_error`.
#
# Every registered target must exist, including platform-only exemptions.
# Usage:
#   validate-e2e-parity.sh [--strict]
#
#   --strict   Fail on any drift (CI mode). Without --strict, report only.
#
# Exit codes:
#   0  no drift (or report-only mode)
#   1  drift detected (--strict)
#   2  missing files / parse errors
#
# Portability: this script runs on the macOS E2E leg where /bin/bash is 3.2, so it must avoid
# bash 4+ constructs (mapfile, local -n).

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SH_RUNNER="$SCRIPT_DIR/run-tests.sh"
BAT_RUNNER="$SCRIPT_DIR/run-tests.bat"

# Sub-scripts that exist on one side only, by design:
#   tests/test-run-tests-fatal — Windows-only regression guard for #442
#     (cmd/batch errorlevel semantics); run-tests.sh has no
#     --meta-test-fail-only path.
#   .github/actions/coverage-gate/test-coverage-gate — self-test for the
#     Linux-only CI composite action; no Windows counterpart by design.
#   tests/test-perf-measure — Linux-only regression guard for measure.sh
#     and perf-guard / baseline-refresh integrations (#826).
#   tests/test-stress-harness — Linux/bash-only regression guard for stress
#     test runner and scenario scripts (#1114).
#   tests/test-mutation-smoke-operators — Linux/bash-only regression guard for
#     run-mutation-smoke.sh candidate selection; builds a throwaway git repo
#     with POSIX tools and has no Windows counterpart.
EXEMPT_SUBSCRIPTS=(
    tests/test-run-tests-fatal
    .github/actions/coverage-gate/test-coverage-gate
    tests/test-perf-measure
    tests/test-stress-harness
    tests/test-mutation-smoke-operators
)

STRICT=0
[[ "${1:-}" == "--strict" ]] && STRICT=1

for f in "$SH_RUNNER" "$BAT_RUNNER"; do
    if [[ ! -f "$f" ]]; then
        echo "Error: runner not found at $f" >&2
        exit 2
    fi
done

# --- Extract inline test case names ---
# Invocation strings ('run_test_case "Test Case N: ..."' on both sides) plus
# custom blocks announced via 'START: Test Case N: ...' print lines.
extract_cases_sh() {
    {
        grep -oE 'run_test_case "Test Case [^"]+"' "$SH_RUNNER" | sed 's/^run_test_case "//; s/"$//'
        grep -oE '"START: Test Case [^"]+"' "$SH_RUNNER" | sed 's/^"START: //; s/"$//'
    } | sort -u
}

extract_cases_bat() {
    {
        grep -oiE 'call :run_test_case "Test Case [^"]+"' "$BAT_RUNNER" | sed 's/^call :run_test_case "//I; s/"$//'
        grep -oE '"START: Test Case [^"]+"' "$BAT_RUNNER" | sed 's/^"START: //; s/"$//'
    } | sort -u
}

# --- Extract invoked sub-script path-stems (repo-relative, no extension) ---
# Invocation convention (both runners): `bash ./<path>.sh` / `call .\<path>.bat`.
extract_scripts_sh() {
    sed -nE 's|^[[:space:]]*(run_standalone_suite "[^"]+"[[:space:]]+)?bash \.\/([A-Za-z0-9._/-]+)\.sh([[:space:]].*)?$|\2|p;
        s|^[[:space:]]*if (! )?bash \.\/([A-Za-z0-9._/-]+)\.sh.*$|\2|p' "$SH_RUNNER" | sort -u
}

extract_scripts_bat() {
    grep -oiE '^[[:space:]]*call \.\\[A-Za-z0-9._\\/-]+\.bat' "$BAT_RUNNER" |
        sed 's|\\|/|g; s|^[[:space:]]*call \./||I; s|\.bat$||I' | sort -u
}

is_exempt() {
    local stem="$1"
    for e in "${EXEMPT_SUBSCRIPTS[@]}"; do
        [[ "$stem" == "$e" ]] && return 0
    done
    return 1
}

# Portable replacement for `mapfile` (bash 4+). This script runs on the macOS E2E leg, where
# /bin/bash is 3.2 and has no mapfile. The target variable name is passed unquoted on purpose.
read_lines_into() {
    local __target="$1"
    local __line
    eval "$__target=()"
    while IFS= read -r __line; do
        eval "$__target+=(\"\$__line\")"
    done
}

read_lines_into SH_CASES < <(extract_cases_sh)
read_lines_into BAT_CASES < <(extract_cases_bat)
read_lines_into SH_SCRIPTS < <(extract_scripts_sh)
read_lines_into BAT_SCRIPTS < <(extract_scripts_bat)

if [[ ${#SH_CASES[@]} -eq 0 || ${#BAT_CASES[@]} -eq 0 || ${#SH_SCRIPTS[@]} -eq 0 || ${#BAT_SCRIPTS[@]} -eq 0 ]]; then
    echo "Error: extraction yielded an empty set (sh cases: ${#SH_CASES[@]}, bat cases: ${#BAT_CASES[@]}, sh scripts: ${#SH_SCRIPTS[@]}, bat scripts: ${#BAT_SCRIPTS[@]})" >&2
    exit 2
fi

if [[ "${1:-}" == "--inventory" ]]; then
    case "$2" in
        sh) printf '%s\n' "${SH_CASES[@]}" | cut -d: -f1
            printf '%s\n' "${SH_SCRIPTS[@]}" ;;
        bat) printf '%s\n' "${BAT_CASES[@]}" | cut -d: -f1
             printf '%s\n' "${BAT_SCRIPTS[@]}" ;;
        *) exit 2 ;;
    esac
    exit 0
fi

DRIFT=0

check_targets() {
    local ext="$1" stem
    shift
    for stem in "$@"; do
        if [[ ! -f "$SCRIPT_DIR/../$stem.$ext" ]]; then
            echo "Missing registered suite: $stem.$ext"
            DRIFT=1
        fi
    done
}

check_targets sh "${SH_SCRIPTS[@]}"
check_targets bat "${BAT_SCRIPTS[@]}"
# Scratch files for the #1040 guard findings, removed before the script exits.
SANDBOX_REPORT="$(mktemp)"
SANDBOX_RAW="$(mktemp)"
trap 'rm -f "$SANDBOX_REPORT" "$SANDBOX_RAW"' EXIT

# `local -n` (namerefs) is bash 4.3+, so the two sides arrive as newline-delimited strings
# rather than as array references. An empty string means "no drift on this side".
report_diff() {
    local label="$1"
    local only_sh="$2"
    local only_bat="$3"

    if [[ -n "$only_sh" ]]; then
        DRIFT=1
        echo "$label present in run-tests.sh only:"
        printf '%s\n' "$only_sh" | sed 's/^/  - /'
    fi
    if [[ -n "$only_bat" ]]; then
        DRIFT=1
        echo "$label present in run-tests.bat only:"
        printf '%s\n' "$only_bat" | sed 's/^/  - /'
    fi
}

# Inline test cases
report_diff "Inline test case" \
    "$(comm -23 <(printf '%s\n' "${SH_CASES[@]}") <(printf '%s\n' "${BAT_CASES[@]}"))" \
    "$(comm -13 <(printf '%s\n' "${SH_CASES[@]}") <(printf '%s\n' "${BAT_CASES[@]}"))"

# Sub-scripts (exemptions filtered from both sides)
# Sub-scripts (exemptions filtered from both sides)
filter_exempt() {
    local s
    while IFS= read -r s; do
        [[ -z "$s" ]] && continue
        is_exempt "$s" || printf '%s\n' "$s"
    done
}

report_diff "Sub-script suite" \
    "$(comm -23 <(printf '%s\n' "${SH_SCRIPTS[@]}") <(printf '%s\n' "${BAT_SCRIPTS[@]}") | filter_exempt)" \
    "$(comm -13 <(printf '%s\n' "${SH_SCRIPTS[@]}") <(printf '%s\n' "${BAT_SCRIPTS[@]}") | filter_exempt)"

# #1040: a `call .\tests\*.bat` whose exit code is never checked is a silent pass — a child that
# exits non-zero is swallowed and the wrapper still reports success. Each child call must be
# followed, as the next significant statement, by an `if errorlevel 1` guard that itself exits
# non-zero. run-tests.sh already does this with `|| print_error`, so only the .bat side can drift.
#
# Single awk pass over the runner: it reports every offending call site, so a second unguarded
# duplicate of an already-guarded child is caught, and a REM/:: comment quoting the call text is
# not mistaken for a call.
awk '
    { line[NR] = $0 }

    function trim(s) {
        sub(/\r$/, "", s)
        gsub(/^[ \t]+/, "", s)
        return s
    }

    # Index of the next line at or after `from` that is a real statement, or 0 if none.
    # Skips blanks, REM, and :: comments.
    function next_stmt(from,   i, s) {
        for (i = from; i <= total; i++) {
            s = trim(line[i])
            if (s == "") continue
            t = tolower(s)
            if (t ~ /^rem/ || t ~ /^::/) continue
            return i
        }
        return 0
    }

    END {
        total = NR
        for (n = 1; n <= total; n++) {
            stmt = trim(line[n])
            t = tolower(stmt)
            if (t ~ /^(rem|::)/) continue
            if (match(t, /call[ \t]+\.\\tests\\[a-z0-9._-]+\.bat/) == 0) continue
            child = substr(t, RSTART, RLENGTH)
            sub(/^call[ \t]+\.\\tests\\/, "", child)

            g = next_stmt(n + 1)
            if (g == 0) { print child ": no guard after the call"; continue }
            gt = tolower(trim(line[g]))
            # The threshold must be exactly 1, so "if errorlevel 10" cannot pass as a guard.
            if (gt !~ /^if[ \t]+errorlevel[ \t]+1([ \t]|$)/) { print child ": NO_GUARD"; continue }

            # Single-line form: "if errorlevel 1 exit /b 1". Anchored on the command word so a
            # guard that merely echoes that text is not accepted.
            if (gt ~ /^if[ \t]+errorlevel[ \t]+1([ \t]|$)[ \t]*exit[ \t]+\/b[ \t]+1([ \t]|$)/) continue

            # Anything else must be a real block: the statement has to end with an opening paren.
            # Without one there is no block body to scan, so an unterminated "if" is not a guard.
            if (gt !~ /\([ \t]*$/) { print child ": NO_ABORT"; continue }

            # Block form: the body must exit non-zero before the closing paren. The scan is
            # bounded by that paren so the guard of a different child cannot satisfy this one.
            aborts = 0
            closed = 0
            for (i = g + 1; i <= total; i++) {
                b = trim(line[i])
                bl = tolower(b)
                if (!aborts && bl ~ /^exit[ \t]+\/b[ \t]+1([ \t]|$)/) aborts = 1
                if (b ~ /^\)/) { closed = 1; break }
                # A new top-level statement before the closing paren means this block is
                # malformed; stop rather than reading into whatever follows.
                if (i > g + 1 && b !~ /^[ \t)]/ && bl ~ /^(call|echo|if|set|rem)[ \t]/) break
            }
            if (!aborts) { print child ": NO_ABORT" }
            else if (!closed) { print child ": UNCLOSED_BLOCK" }
        }
    }
' "$BAT_RUNNER" > "$SANDBOX_RAW"

# Render the machine-readable reason codes from the awk pass.
while IFS= read -r raw; do
    [[ -z "$raw" ]] && continue
    case "$raw" in
        *": NO_GUARD")
            printf '  - %s — no '"'"'if errorlevel 1'"'"' guard\n' "${raw%: NO_GUARD}" >> "$SANDBOX_REPORT" ;;
        *": NO_ABORT")
            printf '  - %s — guard does not '"'"'exit /b 1'"'"'\n' "${raw%: NO_ABORT}" >> "$SANDBOX_REPORT" ;;
        *": UNCLOSED_BLOCK")
            printf '  - %s — guard block is not closed\n' "${raw%: UNCLOSED_BLOCK}" >> "$SANDBOX_REPORT" ;;
        *": no guard after the call")
            printf '  - %s — no guard after the call\n' "${raw%: no guard after the call}" >> "$SANDBOX_REPORT" ;;
        *)
            printf '  - %s\n' "$raw" >> "$SANDBOX_REPORT" ;;
    esac
done < "$SANDBOX_RAW"

if [[ -s $SANDBOX_REPORT ]]; then
    DRIFT=1
    echo "Child E2E script calls in run-tests.bat without an 'if errorlevel 1' guard that exits non-zero:"
    cat "$SANDBOX_REPORT"
elif ! grep -qiE 'call[[:space:]]+\.\\tests\\[A-Za-z0-9._-]+\.bat' "$BAT_RUNNER"; then
    echo "ERROR: no 'call .\tests\*.bat' child invocations found in $BAT_RUNNER —" >&2
    echo "the #1040 guard check could not run, so treat this validator as failed." >&2
    exit 2
fi
rm -f "$SANDBOX_REPORT" "$SANDBOX_RAW"

# #1405: run-tests.bat must have an explicit entry point: `goto :main` before any subroutine label,
# and a matching `:main` label before test cases. Without this, batch execution falls straight into
# the first helper (:print_success) and exits 0 in ~0.02s without running any tests.
first_label_line=$(awk '/^[ \t]*:[a-zA-Z0-9_]/ && !/^[ \t]*::/ { print NR; exit }' "$BAT_RUNNER")
if [[ -n "$first_label_line" ]] && ! head -n "$first_label_line" "$BAT_RUNNER" | grep -qiE '^[[:space:]]*goto[[:space:]]+:?main\b'; then
    DRIFT=1
    echo "Entry point missing in run-tests.bat: label at line $first_label_line without 'goto :main' before it (#1405)."
fi
main_line=$(grep -n -i -E '^[[:space:]]*:main([[:space:]]|$)' "$BAT_RUNNER" | head -n1 | cut -d: -f1 || true)
first_case_line=$(grep -n -i -E 'call[[:space:]]+:run_test_case[[:space:]]+"Test Case' "$BAT_RUNNER" | head -n1 | cut -d: -f1 || true)
end_of_tests_line=$(grep -n -i -E '^[[:space:]]*:end_of_tests([[:space:]]|$)' "$BAT_RUNNER" | head -n1 | cut -d: -f1 || true)
if [[ -z "$main_line" ]]; then
    DRIFT=1
    echo "Entry point missing in run-tests.bat: no ':main' label found (#1405)."
elif [[ -n "$first_case_line" && "$main_line" -ge "$first_case_line" ]]; then
    DRIFT=1
    echo "Entry point misplaced in run-tests.bat: ':main' at line $main_line appears after first test case at line $first_case_line (#1405)."
fi

if [[ -n "$main_line" && -n "$end_of_tests_line" && "$main_line" -lt "$end_of_tests_line" ]]; then
    terminating_sub=$(sed -n "$((main_line + 1)),$((end_of_tests_line - 1))p" "$BAT_RUNNER" | awk '
        /^[ \t]*:[a-zA-Z0-9_]/ && !/^[ \t]*::/ { in_sub = 1; label = $0 }
        in_sub && /^[ \t]*(goto[ \t]*:?eof|exit[ \t]*\/b|exit[ \t]+[0-9]+)/ { print label; in_sub = 0 }
    ')
    if [[ -n "$terminating_sub" ]]; then
        DRIFT=1
        echo "Terminating helper subroutine found between :main and :end_of_tests in run-tests.bat: $terminating_sub (#1405)."
    fi
fi

if [[ $DRIFT -eq 0 ]]; then
    echo "OK: run-tests.sh and run-tests.bat are in sync (${#SH_CASES[@]} inline cases, ${#SH_SCRIPTS[@]} sub-script suites, every .bat child call guarded, .bat entry point valid)."
    exit 0
fi

echo
echo "Drift detected between run-tests.sh and run-tests.bat."
echo "Add the missing test to the other runner, or add a documented exemption in $0."
[[ $STRICT -eq 1 ]] && exit 1
exit 0
