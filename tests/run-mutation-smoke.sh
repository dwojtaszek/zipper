#!/bin/bash
# tests/run-mutation-smoke.sh — Lightweight mutation smoke for pre-push.
#
# Applies simple operator mutations to changed lines in .cs source files
# (vs merge-base with main) plus string-literal mutations to value producers,
# builds and runs unit tests to check if the mutation is caught.  Not a
# replacement for full Stryker analysis (which runs weekly in CI via
# typesafe-quality-audit.yml).
#
# Value producers are SyntheticRowValues, Load File composers, collection
# metadata values, column value generators, and profile data tables.  Mutating
# a literal there exposes tests that only assert a column exists instead of
# asserting its value.
#
# Speed:  0 s when no source .cs files changed.
#         ~3 s per compile-error mutation; ~45 s per test-run mutation.
#         Default max 3 mutations → worst case ~2.5 min.
#
# Exit:   0  all killed / nothing to mutate / skipped
#         1  surviving mutants found
#
# Env:    MUTATION_SMOKE_MAX=N       max mutations (default 3)
#         MUTATION_SMOKE_TIMEOUT=N   overall timeout in seconds (default 240)
#         MUTATION_SMOKE_CACHE=0|1   enable content-hash mutant cache (default 1)
#         MUTATION_CACHE_DIR=PATH    override cache directory (default .git/zipper-hooks/mutation-cache)
#         MUTATION_SMOKE_BUILD_TIMEOUT=N  per-mutant build timeout in seconds (default 30)
#         MUTATION_SMOKE_TEST_TIMEOUT=N   per-mutant test timeout in seconds (default 120)
#
# Args:   --list-candidates   print the selected candidates and exit (no build)
#         --max N             max mutations (default 3)
#         --base REF          explicit merge base
#         --no-cache          bypass the mutant result cache

set -u

MAX="${MUTATION_SMOKE_MAX:-3}"
OVERALL_TIMEOUT="${MUTATION_SMOKE_TIMEOUT:-240}"
USE_CACHE="${MUTATION_SMOKE_CACHE:-1}"
BUILD_TIMEOUT="${MUTATION_SMOKE_BUILD_TIMEOUT:-30}"
TEST_TIMEOUT="${MUTATION_SMOKE_TEST_TIMEOUT:-120}"
EXPLICIT_BASE="${MUTATION_SMOKE_BASE:-}"
LIST_CANDIDATES=0

while [[ $# -gt 0 ]]; do
    case "$1" in
        --no-cache)
            USE_CACHE=0
            shift
            ;;
        --list-candidates)
            LIST_CANDIDATES=1
            shift
            ;;
        --max)
            if [[ $# -lt 2 || ! "${2:-}" =~ ^[0-9]+$ || "$2" -lt 1 ]]; then
                echo "Error: --max requires a positive integer" >&2
                exit 1
            fi
            MAX="$2"
            shift 2
            ;;
        --base)
            if [[ $# -lt 2 || -z "${2:-}" ]]; then
                echo "Error: --base requires a Git ref" >&2
                exit 1
            fi
            EXPLICIT_BASE="$2"
            shift 2
            ;;
        *)
            echo "Unknown option: $1" >&2
            exit 1
            ;;
    esac
done

compute_sha256() {
    local out
    if command -v sha256sum >/dev/null 2>&1; then
        out=$(sha256sum "$@") || return $?
        printf '%s\n' "$out" | awk '{print $1}'
    elif command -v shasum >/dev/null 2>&1; then
        out=$(shasum -a 256 "$@") || return $?
        printf '%s\n' "$out" | awk '{print $1}'
    else
        python3 -c 'import hashlib,sys; h=hashlib.sha256(); [h.update(open(f,"rb").read()) for f in sys.argv[1:]] if len(sys.argv)>1 else h.update(sys.stdin.buffer.read()); print(h.hexdigest())' "$@"
    fi
}

CURRENT_FILE=""
BACKUP_FILE=""
MUTANT_HASH_FILE=""
TMP_FILE=""
BASELINE_VERIFIED=0
BUILD_OUTPUTS_CLEANED=0
RESTORE_TOUCH_FAILED=0
STALE_RECOVERY_INVALIDATE=0
MUTATION_LOCK_DIR=""
LOCK_MODE=""
LOCK_ACQUIRED=0
STALE_BUILD_MARKER=""

mark_stale_build() {
    STALE_RECOVERY_INVALIDATE=1
    if [[ -n "$STALE_BUILD_MARKER" ]]; then
        : > "$STALE_BUILD_MARKER" 2>/dev/null || true
    fi
}

# Replace the mutant with its backup while preserving any editor save that
# lands around the restore. Requires a recorded mutant hash: without it the
# current source cannot be proven to be the script's mutant.
restore_backup_safely() {
    local orig="$1" bak="$2" hash_file="$3"
    local displaced="${orig}.mutation-displaced"
    local recorded_hash actual_hash
    recorded_hash=$(cat "$hash_file" 2>/dev/null || echo "")
    if [[ -z "$recorded_hash" ]]; then
        echo "Warning: cannot verify mutant hash for $orig; leaving $orig and $bak intact" >&2
        return 1
    fi

    # Move the current source aside atomically, then verify what was displaced.
    if ! mv -f "$orig" "$displaced"; then
        echo "Warning: failed to restore $orig: cannot move it aside; leaving $bak intact" >&2
        return 1
    fi
    actual_hash=$(compute_sha256 "$displaced" || echo "")
    if [[ -z "$actual_hash" || "$actual_hash" != "$recorded_hash" ]]; then
        if ! mv -f "$displaced" "$orig"; then
            echo "Warning: failed to restore $orig; newer contents preserved at $displaced" >&2
        fi
        echo "Warning: $orig changed during mutation; leaving $bak intact" >&2
        return 1
    fi

    # -n keeps an editor save that appeared after the move above.
    mv -n "$bak" "$orig" 2>/dev/null || true
    if [[ -f "$bak" ]]; then
        if [[ -e "$orig" ]]; then
            rm -f "$displaced"
            echo "Warning: $orig changed during mutation; leaving $bak intact" >&2
        elif ! mv -f "$displaced" "$orig"; then
            echo "Warning: failed to restore $orig; mutant contents preserved at $displaced" >&2
        else
            echo "Warning: failed to restore $orig from $bak; leaving $bak intact" >&2
        fi
        return 1
    fi
    rm -f "$displaced"
    [[ -n "$hash_file" ]] && rm -f "$hash_file"
    if ! touch "$orig" >/dev/null 2>&1; then
        RESTORE_TOUCH_FAILED=1
    fi
    return 0
}

restore() {
    local rc=0
    if [[ -n "$TMP_FILE" && -f "$TMP_FILE" ]]; then
        rm -f "$TMP_FILE"
    fi
    TMP_FILE=""
    if [[ -n "$BACKUP_FILE" && -f "$BACKUP_FILE" ]]; then
        if [[ -z "$MUTANT_HASH_FILE" || ! -s "$MUTANT_HASH_FILE" || ! -f "$CURRENT_FILE" ]]; then
            echo "Warning: cannot verify $CURRENT_FILE; leaving $CURRENT_FILE and $BACKUP_FILE intact" >&2
            return 1
        fi
        if restore_backup_safely "$CURRENT_FILE" "$BACKUP_FILE" "$MUTANT_HASH_FILE"; then
            BACKUP_FILE=""
            CURRENT_FILE=""
            MUTANT_HASH_FILE=""
        else
            rc=1
        fi
    else
        [[ -n "$MUTANT_HASH_FILE" ]] && rm -f "$MUTANT_HASH_FILE"
        CURRENT_FILE=""
        BACKUP_FILE=""
        MUTANT_HASH_FILE=""
    fi
    return "$rc"
}

invalidate_mutant_build_outputs() {
    dotnet clean "${TEST_PROJ:-src/Zipper.Tests/Zipper.Tests.csproj}" --nologo -v quiet >/dev/null 2>&1 || true
    rm -rf src/bin src/Zipper.Tests/bin src/obj/Release src/Zipper.Tests/obj/Release 2>/dev/null || true
    [[ ! -e src/bin && ! -e src/Zipper.Tests/bin && ! -e src/obj/Release && ! -e src/Zipper.Tests/obj/Release ]]
}

finalize_build_outputs() {
    if [[ "${BASELINE_VERIFIED:-0}" -ne 1 || "${BUILD_OUTPUTS_CLEANED:-0}" -eq 1 ]]; then
        return 0
    fi
    if [[ -z "$BACKUP_FILE" && "${RESTORE_TOUCH_FAILED:-0}" -eq 0 ]]; then
        if ! dotnet build "$TEST_PROJ" "${BUILD_FLAGS[@]}" >/dev/null 2>&1; then
            echo "Warning: final rebuild after mutation smoke failed; invalidating build outputs" >&2
            if ! invalidate_mutant_build_outputs; then
                mark_stale_build
            fi
        fi
    elif ! invalidate_mutant_build_outputs; then
        # Leave a durable marker so the next run retries before compiling anything.
        mark_stale_build
    fi
    BUILD_OUTPUTS_CLEANED=1
}

release_mutation_lock() {
    if [[ "${LOCK_ACQUIRED:-0}" -eq 1 ]]; then
        if [[ "${LOCK_MODE:-}" == "flock" ]]; then
            flock -u 9 2>/dev/null || true
            exec 9>&-
        elif [[ -n "${MUTATION_LOCK_DIR:-}" ]]; then
            rm -rf "$MUTATION_LOCK_DIR" 2>/dev/null || true
        fi
        LOCK_ACQUIRED=0
    fi
}

cleanup_and_finalize() {
    local exit_code=$?
    restore || true
    finalize_build_outputs
    release_mutation_lock
    if [[ "$exit_code" -ne 0 ]]; then
        exit "$exit_code"
    fi
}
trap cleanup_and_finalize EXIT
trap 'exit 1' INT TERM HUP QUIT

# Acquire worktree-wide lock before scanning/modifying backups or source files.
# Prefer an OS-held flock (released on process death); fall back to a directory
# lock with no automatic stale reclamation so one run cannot delete a
# replacement lock based on an earlier dead-PID observation.
MUTATION_LOCK_DIR="$(git rev-parse --git-path zipper-hooks/mutation-smoke.lock 2>/dev/null || echo "")"
if [[ -n "$MUTATION_LOCK_DIR" ]]; then
    mkdir -p "$(dirname "$MUTATION_LOCK_DIR")" 2>/dev/null || true
    STALE_BUILD_MARKER="$(dirname "$MUTATION_LOCK_DIR")/mutation-stale-build"
    if [[ -d "$MUTATION_LOCK_DIR" ]]; then
        echo "Error: another mutation smoke run is active in this worktree ($MUTATION_LOCK_DIR)" >&2
        echo "If no run is active, remove that stale directory and retry." >&2
        exit 1
    fi
    if command -v flock >/dev/null 2>&1; then
        exec 9>"$MUTATION_LOCK_DIR"
        if flock -n 9; then
            LOCK_ACQUIRED=1
            LOCK_MODE=flock
        else
            echo "Error: another mutation smoke run is active in this worktree ($MUTATION_LOCK_DIR)" >&2
            exit 1
        fi
    elif mkdir "$MUTATION_LOCK_DIR" 2>/dev/null; then
        printf '%s\n' "$$" > "$MUTATION_LOCK_DIR/pid"
        LOCK_ACQUIRED=1
        LOCK_MODE=dir
    elif [[ -f "$MUTATION_LOCK_DIR" ]]; then
        echo "Error: lock file $MUTATION_LOCK_DIR exists from a flock-based run and flock is unavailable." >&2
        echo "Verify no mutation run is active, then remove that file and retry." >&2
        exit 1
    elif [[ -d "$MUTATION_LOCK_DIR" ]]; then
        echo "Error: another mutation smoke run is active in this worktree ($MUTATION_LOCK_DIR)" >&2
        echo "If no run is active, remove that stale directory and retry." >&2
        exit 1
    else
        echo "Error: cannot acquire mutation lock $MUTATION_LOCK_DIR" >&2
        exit 1
    fi
fi

# Clean up / restore any stale backup or temp files from prior interrupted runs
if [[ -d src ]]; then
    find_status=1
    while IFS= read -r -d '' bak; do
        if [[ "$bak" == __FIND_STATUS__* ]]; then
            find_status="${bak#__FIND_STATUS__}"
            continue
        fi
        orig="${bak%.mutation-bak}"
        hash_file="${orig}.mutation-hash"
        mark_stale_build
        if [[ ! -f "$orig" ]]; then
            echo "Error: stale backup $bak exists without source $orig; retaining recovery metadata" >&2
            exit 1
        fi
        if cmp -s "$orig" "$bak"; then
            if ! rm -f "$bak"; then
                echo "Error: failed to remove stale backup $bak" >&2
                exit 1
            fi
            rm -f "$hash_file"
        elif [[ -s "$hash_file" ]]; then
            recorded_hash=$(cat "$hash_file")
            actual_hash=$(compute_sha256 "$orig" || echo "")
            if [[ -n "$recorded_hash" && -n "$actual_hash" && "$actual_hash" == "$recorded_hash" ]]; then
                if ! restore_backup_safely "$orig" "$bak" "$hash_file"; then
                    echo "Error: failed to restore stale backup $bak to $orig" >&2
                    exit 1
                fi
            else
                echo "Error: $orig has edits that differ from recorded mutant; leaving $orig and $bak intact" >&2
                exit 1
            fi
        else
            echo "Error: $orig has edits that differ from recorded mutant; leaving $orig and $bak intact" >&2
            exit 1
        fi
    done < <(find src -name '*.mutation-bak' -print0; printf '__FIND_STATUS__%d\0' $?)
    if [[ "$find_status" -ne 0 ]]; then
        echo "Error: startup backup scan failed (find exited $find_status)" >&2
        exit 1
    fi

    find_tmp_status=1
    while IFS= read -r -d '' tmp; do
        if [[ "$tmp" == __FIND_STATUS__* ]]; then
            find_tmp_status="${tmp#__FIND_STATUS__}"
            continue
        fi
        if [[ "$tmp" == *.mutation-hash ]]; then
            hash_orig="${tmp%.mutation-hash}"
            hash_bak="${hash_orig}.mutation-bak"
            mark_stale_build
            if [[ -e "$hash_bak" ]]; then
                echo "Error: recovery sidecar $tmp exists alongside $hash_bak; leaving intact" >&2
                exit 1
            fi
            if [[ ! -f "$hash_orig" ]]; then
                echo "Error: recovery sidecar $tmp exists without source $hash_orig; retaining recovery metadata" >&2
                exit 1
            fi
            touch "$hash_orig" >/dev/null 2>&1 || true
        fi
        [[ -f "$tmp" ]] && rm -f "$tmp"
    done < <(find src \( -name '*.mutation-tmp' -o -name '*.mutation-hash' \) -print0; printf '__FIND_STATUS__%d\0' $?)
    if [[ "$find_tmp_status" -ne 0 ]]; then
        echo "Error: startup temp-file scan failed (find exited $find_tmp_status)" >&2
        exit 1
    fi
fi

# A previous run may have left mutant build outputs behind. Invalidate them
# before any candidate/cache path can exit, and keep a durable marker if the
# cleanup cannot be completed.
if [[ -n "$STALE_BUILD_MARKER" && -f "$STALE_BUILD_MARKER" ]]; then
    STALE_RECOVERY_INVALIDATE=1
fi
if [[ "${STALE_RECOVERY_INVALIDATE:-0}" -eq 1 ]]; then
    if ! invalidate_mutant_build_outputs; then
        mark_stale_build
        echo "Error: failed to invalidate mutant build outputs; remove src/bin, src/Zipper.Tests/bin, and their obj/Release outputs before retrying" >&2
        exit 1
    fi
    [[ -n "$STALE_BUILD_MARKER" ]] && rm -f "$STALE_BUILD_MARKER"
    STALE_RECOVERY_INVALIDATE=0
fi

# ── Guards ────────────────────────────────────────────────────
BRANCH=$(git rev-parse --abbrev-ref HEAD 2>/dev/null || echo "")
if [[ -n "$EXPLICIT_BASE" ]]; then
    MERGE_BASE=$(git rev-parse "$EXPLICIT_BASE" 2>/dev/null || echo "")
else
    MERGE_BASE=$(git merge-base HEAD origin/main 2>/dev/null || git merge-base HEAD main 2>/dev/null || echo "")
fi

if [[ -z "$EXPLICIT_BASE" && ( "$BRANCH" == "main" || "$BRANCH" == "HEAD" ) ]]; then
    # Allow running mutation smoke against uncommitted working-tree changes on main
    UNCOMMITTED_CS=$(git diff --name-only HEAD -- 'src/*.cs' 2>/dev/null || echo "")
    if [[ -z "$UNCOMMITTED_CS" ]]; then
        echo "  ✓ On main / detached HEAD with no uncommitted C# edits; mutation smoke skipped."
        exit 0
    fi
    MERGE_BASE="HEAD"
elif [[ -z "$MERGE_BASE" ]]; then
    echo "  ⚠ Cannot find merge-base with main or origin/main; mutation smoke skipped."
    exit 0
fi

# ── Changed source files ──────────────────────────────────────
FILES=()
while IFS= read -r f; do
    [[ -n "$f" ]] && FILES+=("$f")
done < <(
    git diff --name-only --diff-filter=ACMR "$MERGE_BASE" -- 'src/*.cs' |
    grep -v '/Zipper\.Tests/' |
    grep -v '/Zipper\.Analyzers' |
    grep -v '/bin/' |
    grep -v '/obj/' |
    grep -v '\.g\.cs$' || true
)

if [[ ${#FILES[@]} -eq 0 ]]; then
    echo "  ✓ No source .cs files changed; mutation smoke skipped."
    exit 0
fi

echo "  Changed source files: ${#FILES[@]}"

# ── Changed line numbers from unified diff ────────────────────
changed_lines() {
    git diff -U0 "$MERGE_BASE" -- "$1" |
    grep '^@@' |
    sed -n 's/^@@ -[-0-9,]* +\([0-9][0-9]*\)\(,\([0-9]*\)\)\{0,1\} .*/\1 \3/p' |
    while read -r start count; do
        count=${count:-1}
        [[ "$count" -eq 0 ]] && continue
        for ((i = start; i < start + count; i++)); do
            echo "$i"
        done
    done
}

# ── Mutation operators ────────────────────────────────────────
PATTERNS=(
    's/==/!=/'
    's/!=/==/'
    's/&&/||/'
    's/\|\|/\&\&/'
    's/(^|[^[:alnum:]_])true([^[:alnum:]_]|$)/\1false\2/'
    's/(^|[^[:alnum:]_])false([^[:alnum:]_]|$)/\1true\2/'
    's/>=/>/'
    's/<=/</'
)
DESCS=(
    '== → !='
    '!= → =='
    '&& → ||'
    '|| → &&'
    'true → false'
    'false → true'
    '>= → >'
    '<= → <'
)

OPERATOR_COUNT=${#PATTERNS[@]}
PATTERNS+=('s/"(\\"|[^"])*"/"MUTATED"/')
DESCS+=('string literal → "MUTATED"')
STRING_IDX=$(( ${#PATTERNS[@]} - 1 ))

apply_mutation() {
    local idx="$1" address="${2:-}" pattern
    pattern="${PATTERNS[$idx]}"
    case "${DESCS[$idx]}" in
        'true → false'|'false → true')
            # Temporarily mask only the scheduling argument so other booleans still mutate.
            sed -E -e "${address}{" \
                -e $'s/(\\.ConfigureAwait[[:space:]]*\\([[:space:]]*(continueOnCapturedContext:[[:space:]]*)?)true([[:space:]]*\\))/\\1\001\\3/g' \
                -e $'s/(\\.ConfigureAwait[[:space:]]*\\([[:space:]]*(continueOnCapturedContext:[[:space:]]*)?)false([[:space:]]*\\))/\\1\002\\3/g' \
                -e "$pattern" -e $'s/\001/true/g; s/\002/false/g' -e '}'
            ;;
        *) sed -E "${address}$pattern" ;;
    esac
}

# String-literal mutants only make sense for value producers. Mutating a log
# line or an unscoped file would report a survivor that no test should kill.
is_value_producer_file() {
    case "$1" in
        src/LoadFiles/SyntheticRowValues.cs|src/LoadFiles/*Composer*.cs|src/LoadFiles/CollectionMetadataValues.cs|src/Profiles/Generation/*.cs|src/Profiles/Data/*.cs) return 0 ;;
        *) return 1 ;;
    esac
}

# ── Collect candidates ────────────────────────────────────────
CANDIDATES=()
STRING_CANDIDATES=()
for file in "${FILES[@]}"; do
    [[ -f "$file" ]] || continue
    LINES=()
    while IFS= read -r ln; do
        [[ -n "$ln" ]] && LINES+=("$ln")
    done < <(changed_lines "$file")

    for ln in ${LINES[@]+"${LINES[@]}"}; do
        content=$(sed -n "${ln}p" "$file" 2>/dev/null) || continue
        # Skip comments, attributes, using directives, blanks
        [[ "$content" =~ ^[[:space:]]*// ]] && continue
        [[ "$content" =~ ^[[:space:]]*/\* ]] && continue
        [[ "$content" =~ ^[[:space:]]*\* ]] && continue
        [[ "$content" =~ ^[[:space:]]*\[.* ]] && continue
        [[ "$content" =~ ^[[:space:]]*using[[:space:]] ]] && continue

        # Strip inline comments before candidate matching
        code_only="${content%%//*}"
        trimmed="${code_only// /}"
        [[ -z "$trimmed" ]] && continue

        for ((idx = 0; idx < OPERATOR_COUNT; idx++)); do
            mutated=$(printf '%s\n' "$code_only" | apply_mutation "$idx" 2>/dev/null) || continue
            if [[ "$mutated" != "$code_only" ]]; then
                CANDIDATES+=("${file}|${ln}|${idx}")
            fi
        done

        if is_value_producer_file "$file" && [[ "$code_only" == *'"'* ]]; then
            case "$code_only" in
                *'"""'*|*Console.*|*"throw "*|*Debug.*|*Trace.*|*".Log"*|*"nameof("*|*Assert.*) ;;
                *)
                    # A bare continuation literal (e.g. a multi-line throw message) is not a
                    # value producer and no test asserts it.
                    if [[ "$trimmed" != \"* ]]; then
                        mutated=$(printf '%s\n' "$code_only" | sed -E "${PATTERNS[$STRING_IDX]}" 2>/dev/null) || continue
                        if [[ "$mutated" != "$code_only" ]]; then
                            STRING_CANDIDATES+=("${file}|${ln}|${STRING_IDX}")
                        fi
                    fi
                    ;;
            esac
        fi
    done
done

if [[ ${#CANDIDATES[@]} -eq 0 && ${#STRING_CANDIDATES[@]} -eq 0 ]]; then
    echo "  ✓ No mutable patterns on changed lines; mutation smoke skipped."
    exit 0
fi

TOTAL=$(( ${#CANDIDATES[@]} + ${#STRING_CANDIDATES[@]} ))

# Reserve a slot for string-literal value mutants, so a weak "column exists"
# test cannot hide behind operator candidates, then fill the remaining budget.
SELECTED=()
if [[ ${#STRING_CANDIDATES[@]} -gt 0 && $MAX -ge 1 ]]; then
    SELECTED+=("${STRING_CANDIDATES[0]}")
fi
for ((i = 0; i < ${#CANDIDATES[@]} && ${#SELECTED[@]} < MAX; i++)); do
    SELECTED+=("${CANDIDATES[$i]}")
done
for ((i = 1; i < ${#STRING_CANDIDATES[@]} && ${#SELECTED[@]} < MAX; i++)); do
    SELECTED+=("${STRING_CANDIDATES[$i]}")
done
CANDIDATES=(${SELECTED[@]+"${SELECTED[@]}"})

if [[ "$LIST_CANDIDATES" == "1" ]]; then
    for candidate in "${CANDIDATES[@]}"; do
        IFS='|' read -r file ln idx <<< "$candidate"
        printf '%s:%s %s\n' "$file" "$ln" "${DESCS[$idx]}"
    done
    exit 0
fi

echo "  Testing ${#CANDIDATES[@]} of $TOTAL candidate mutations (max $MAX)"

# ── Timeout command (portable: Linux timeout / macOS gtimeout) ─
TCMD=""
if command -v timeout >/dev/null 2>&1; then
    TCMD="timeout"
elif command -v gtimeout >/dev/null 2>&1; then
    TCMD="gtimeout"
fi

TEST_PROJ="src/Zipper.Tests/Zipper.Tests.csproj"
T0=$(date +%s)

# ── Content-hash mutant result cache ──────────────────────────
CACHE_DIR="${MUTATION_CACHE_DIR:-$(git rev-parse --git-path zipper-hooks/mutation-cache 2>/dev/null || echo "")}"
if [[ "$USE_CACHE" == "1" && -n "$CACHE_DIR" ]]; then
    mkdir -p "$CACHE_DIR" 2>/dev/null || USE_CACHE=0
else
    USE_CACHE=0
fi

hash_stdin_files() {
    local file_hashes=""
    if command -v sha256sum >/dev/null 2>&1; then
        file_hashes=$(xargs -0 sha256sum 2>/dev/null || true)
        if [[ -n "$file_hashes" && "$file_hashes" != *"  -" ]]; then
            printf '%s\n' "$file_hashes" | sha256sum | awk '{print $1}'
        fi
    elif command -v shasum >/dev/null 2>&1; then
        file_hashes=$(xargs -0 shasum -a 256 2>/dev/null || true)
        if [[ -n "$file_hashes" && "$file_hashes" != *"  -" ]]; then
            printf '%s\n' "$file_hashes" | shasum -a 256 | awk '{print $1}'
        fi
    elif command -v python3 >/dev/null 2>&1; then
        python3 -c 'import hashlib,sys
h=hashlib.sha256()
count=0
for p in sys.stdin.buffer.read().split(b"\0"):
    if p:
        count += 1
        h.update(p + b"\0")
        with open(p, "rb") as f: h.update(f.read())
if count > 0:
    print(h.hexdigest())' 2>/dev/null || true
    fi
}

PROD_TREE_HASH=""
TESTS_TREE_HASH=""
if [[ "$USE_CACHE" == "1" ]]; then
    PROD_TREE_HASH=$(
        (find src Directory.Build.props global.json BannedSymbols.txt -type f \
            -not -path '*/Zipper.Tests/*' \
            -not -path '*/Zipper.Analyzers.Tests/*' \
            -not -path '*/bin/*' \
            -not -path '*/obj/*' \
            -not -name '*.mutation-*' \
            -print0 2>/dev/null | sort -z | hash_stdin_files) || true
    )
    TESTS_TREE_HASH=$(
        (find src/Zipper.Tests -type f \
            -not -path '*/bin/*' \
            -not -path '*/obj/*' \
            -not -name '*.mutation-*' \
            -print0 2>/dev/null | sort -z | hash_stdin_files) || true
    )
    if [[ -z "$PROD_TREE_HASH" || -z "$TESTS_TREE_HASH" ]]; then
        echo "  ⚠ Mutant cache hashing unavailable; falling back to uncached mutation smoke."
        USE_CACHE=0
    fi
fi

# Disable Roslyn analyzers during mutation smoke builds: static analyzers
# (especially CA5403/CA5390 security dataflow rules) already run in standard
# builds/pre-commit, and skipping them cuts per-mutant compile time from ~46s
# down to ~1.1s while ensuring mutants are only skipped on real C# compiler errors.
BUILD_FLAGS=(--nologo -v quiet -p:RunAnalyzers=false -p:RunAnalyzersDuringBuild=false)
if [[ -f "src/Zipper.Tests/obj/project.assets.json" ]]; then
    BUILD_FLAGS+=(--no-restore)
fi

BASELINE_VERIFIED=0
ensure_baseline_verified() {
    if [[ "$BASELINE_VERIFIED" -eq 1 ]]; then
        return 0
    fi

    # Verify baseline build before mutating (enforce baseline timeout)
    BUILD=(dotnet build "$TEST_PROJ" "${BUILD_FLAGS[@]}")
    [[ -n "$TCMD" ]] && BUILD=("$TCMD" 60 "${BUILD[@]}")
    if ! "${BUILD[@]}" >/dev/null 2>&1; then
        # Fallback once with full restore in case packages changed
        BUILD_FALLBACK=(dotnet build "$TEST_PROJ" --nologo -v quiet -p:RunAnalyzers=false -p:RunAnalyzersDuringBuild=false)
        [[ -n "$TCMD" ]] && BUILD_FALLBACK=("$TCMD" 60 "${BUILD_FALLBACK[@]}")
        if ! "${BUILD_FALLBACK[@]}" >/dev/null 2>&1; then
            echo "  ❌ Baseline build failed before mutation smoke; check compilation errors." >&2
            exit 1
        fi
    fi

    # Skip redundant 20s baseline test run when caller (pre-push) or fresh pre-commit.ok already verified HEAD
    SKIP_BASELINE="${MUTATION_SMOKE_SKIP_BASELINE:-0}"
    if [[ "$SKIP_BASELINE" != "1" ]]; then
        MARKER_FILE="$(git rev-parse --git-path zipper-hooks 2>/dev/null || echo "")/pre-commit.ok"
        if [[ -f "$MARKER_FILE" ]] && git diff --quiet 2>/dev/null && git diff --cached --quiet 2>/dev/null; then
            MARKER_TS=$(grep '^timestamp=' "$MARKER_FILE" 2>/dev/null | cut -d= -f2)
            MARKER_HEAD=$(grep '^head=' "$MARKER_FILE" 2>/dev/null | cut -d= -f2)
            CURRENT_HEAD=$(git rev-parse HEAD 2>/dev/null || echo "")
            NOW_TS=$(date +%s)
            if [[ -n "$MARKER_TS" && -n "$MARKER_HEAD" && "$MARKER_HEAD" == "$CURRENT_HEAD" ]] && (( NOW_TS - MARKER_TS < 600 )); then
                SKIP_BASELINE=1
            fi
        fi
    fi

    if [[ "$SKIP_BASELINE" == "1" ]]; then
        echo "  ✓ Baseline unit tests already verified — skipping duplicate baseline test run."
    else
        TEST=(dotnet test "$TEST_PROJ" --nologo --no-build)
        [[ -n "$TCMD" ]] && TEST=("$TCMD" "$TEST_TIMEOUT" "${TEST[@]}")
        baseline_exit=0
        "${TEST[@]}" >/dev/null 2>&1 || baseline_exit=$?
        if [[ $baseline_exit -eq 124 ]]; then
            echo "  ❌ Baseline tests timed out after ${TEST_TIMEOUT}s before mutation smoke; raise MUTATION_SMOKE_TEST_TIMEOUT or check for hangs." >&2
            exit 1
        elif [[ $baseline_exit -ne 0 ]]; then
            echo "  ❌ Baseline tests failed before mutation smoke; unit tests must pass before mutation smoke." >&2
            exit 1
        fi
    fi

    BASELINE_VERIFIED=1
}

# ── Run mutations ─────────────────────────────────────────────
SURVIVORS=()
KILLED=0
SKIPPED=0
CACHED=0
TESTED=0

for candidate in "${CANDIDATES[@]}"; do
    NOW=$(date +%s)
    if [[ $((NOW - T0)) -ge $OVERALL_TIMEOUT ]]; then
        echo "  ⏱ Overall timeout (${OVERALL_TIMEOUT}s) reached after $TESTED of ${#CANDIDATES[@]} mutations."
        SURVIVORS+=("TIMED_OUT: overall timeout reached before all candidates were tested ($TESTED/${#CANDIDATES[@]} tested)")
        break
    fi

    IFS='|' read -r file ln idx <<< "$candidate"
    desc="${DESCS[$idx]}"
    TESTED=$((TESTED + 1))

    # Generate mutated candidate into temporary file first so we can check content-hash cache
    TMP_FILE="${file}.mutation-tmp"
    apply_mutation "$idx" "$ln" < "$file" > "$TMP_FILE"

    stem=$(basename "$file" .cs)
    stem_test_file=$(find src/Zipper.Tests -name "${stem}Tests.cs" -print -quit 2>/dev/null || echo "")
    compile_key=""
    targeted_key=""
    full_key=""

    if [[ "$USE_CACHE" == "1" ]]; then
        mutated_hash=$(compute_sha256 "$TMP_FILE")
        compile_key=$(printf '%s:%s:%s\n' "$PROD_TREE_HASH" "$file" "$mutated_hash" | compute_sha256)
        full_key=$(printf '%s:%s\n' "$compile_key" "$TESTS_TREE_HASH" | compute_sha256)
        targeted_key="$full_key"

        if [[ -f "$CACHE_DIR/compile_${compile_key}" ]]; then
            printf "  [%d/%d] %s:%s %s ... skipped (compile error, cached)\n" \
                "$TESTED" "${#CANDIDATES[@]}" "$(basename "$file")" "$ln" "$desc"
            SKIPPED=$((SKIPPED + 1))
            CACHED=$((CACHED + 1))
            rm -f "$TMP_FILE"
            TMP_FILE=""
            continue
        elif [[ -n "$targeted_key" && -f "$CACHE_DIR/killed_targeted_${targeted_key}" ]] || [[ -f "$CACHE_DIR/killed_full_${full_key}" ]]; then
            printf "  [%d/%d] %s:%s %s ... killed ✓ (cached)\n" \
                "$TESTED" "${#CANDIDATES[@]}" "$(basename "$file")" "$ln" "$desc"
            KILLED=$((KILLED + 1))
            CACHED=$((CACHED + 1))
            rm -f "$TMP_FILE"
            TMP_FILE=""
            continue
        fi
    fi

    ensure_baseline_verified

    printf "  [%d/%d] %s:%s %s ... " \
        "$TESTED" "${#CANDIDATES[@]}" "$(basename "$file")" "$ln" "$desc"

    # Backup and apply mutation (touch ensures mtime is newer than baseline build outputs)
    CURRENT_FILE="$file"
    BACKUP_FILE="${file}.mutation-bak"
    MUTANT_HASH_FILE="${file}.mutation-hash"
    if [[ -e "$BACKUP_FILE" || -e "$MUTANT_HASH_FILE" ]]; then
        echo "Error: existing mutation backup found at $BACKUP_FILE; restore or remove it before retrying" >&2
        BACKUP_FILE=""
        CURRENT_FILE=""
        MUTANT_HASH_FILE=""
        exit 1
    fi
    if ! cp "$file" "$BACKUP_FILE"; then
        rm -f "$BACKUP_FILE"
        BACKUP_FILE=""
        MUTANT_HASH_FILE=""
        echo "mutation backup failed for $file:$ln" >&2
        exit 1
    fi
    if ! compute_sha256 "$TMP_FILE" > "$MUTANT_HASH_FILE" || ! mv "$TMP_FILE" "$file" || ! touch "$file"; then
        echo "mutation apply failed for $file:$ln" >&2
        exit 1
    fi
    TMP_FILE=""

    # Phase 1: build — compile error = invalid mutant, skip
    BUILD=(dotnet build "$TEST_PROJ" "${BUILD_FLAGS[@]}")
    [[ -n "$TCMD" ]] && BUILD=("$TCMD" "$BUILD_TIMEOUT" "${BUILD[@]}")
    build_exit=0
    "${BUILD[@]}" >/dev/null 2>&1 || build_exit=$?
    if [[ $build_exit -eq 124 ]]; then
        echo "timeout (build >${BUILD_TIMEOUT}s) ⚠"
        SURVIVORS+=("$file:$ln — $desc (build timed out)")
        restore || exit 1
        continue
    elif [[ $build_exit -ne 0 ]]; then
        echo "skipped (compile error)"
        SKIPPED=$((SKIPPED + 1))
        if [[ "$USE_CACHE" == "1" && -n "$compile_key" ]]; then
            touch "$CACHE_DIR/compile_${compile_key}" 2>/dev/null || true
        fi
        restore || exit 1
        continue
    fi

    # Phase 2a: fast-path targeted test class (<FileStem>Tests) when present (~1.5 s)
    targeted_killed=0
    if [[ -n "$stem_test_file" ]]; then
        FAST_TEST=(dotnet test "$TEST_PROJ" --nologo --no-build --filter "FullyQualifiedName~${stem}Tests")
        [[ -n "$TCMD" ]] && FAST_TEST=("$TCMD" "$TEST_TIMEOUT" "${FAST_TEST[@]}")
        fast_exit=0
        "${FAST_TEST[@]}" >/dev/null 2>&1 || fast_exit=$?
        if [[ $fast_exit -ne 0 && $fast_exit -ne 124 ]]; then
            echo "killed ✓"
            KILLED=$((KILLED + 1))
            targeted_killed=1
            if [[ "$USE_CACHE" == "1" && -n "$targeted_key" ]]; then
                touch "$CACHE_DIR/killed_targeted_${targeted_key}" 2>/dev/null || true
            fi
        fi
    fi

    if [[ $targeted_killed -eq 1 ]]; then
        restore || exit 1
        continue
    fi

    # Phase 2b: fallback to full unit test suite (~31 s)
    TEST=(dotnet test "$TEST_PROJ" --nologo --no-build)
    [[ -n "$TCMD" ]] && TEST=("$TCMD" "$TEST_TIMEOUT" "${TEST[@]}")
    test_exit=0
    "${TEST[@]}" >/dev/null 2>&1 || test_exit=$?
    if [[ $test_exit -eq 124 ]]; then
        echo "timeout (test >${TEST_TIMEOUT}s) ⚠"
        SURVIVORS+=("$file:$ln — $desc (test timed out)")
    elif [[ $test_exit -ne 0 ]]; then
        echo "killed ✓"
        KILLED=$((KILLED + 1))
        if [[ "$USE_CACHE" == "1" && -n "$full_key" ]]; then
            touch "$CACHE_DIR/killed_full_${full_key}" 2>/dev/null || true
        fi
    else
        echo "SURVIVED ⚠"
        SURVIVORS+=("$file:$ln — $desc")
    fi

    restore || exit 1
done

# If any mutant was compiled, restore clean build outputs so subsequent --no-build runs never see a mutated DLL
finalize_build_outputs

# ── Summary ───────────────────────────────────────────────────
echo ""
echo "  Mutation smoke: $KILLED killed, ${#SURVIVORS[@]} survived, $SKIPPED skipped ($TESTED tested, $CACHED cached)"

if [[ ${#SURVIVORS[@]} -gt 0 ]]; then
    echo ""
    echo "  Surviving mutants (tests did not catch these changes):"
    for s in "${SURVIVORS[@]}"; do
        echo "    ⚠ $s"
    done
    echo ""
    echo "  How to fix: Add targeted unit tests in src/Zipper.Tests/ to assert the"
    echo "  behavior of the surviving conditions/operators until all mutants are killed."
    echo "  Verify locally with: bash tests/run-mutation-smoke.sh"
    exit 1
fi

exit 0
