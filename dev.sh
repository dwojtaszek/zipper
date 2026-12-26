#!/usr/bin/env bash
# Smart local developer CLI wrapper for Zipper.
# Inspects git diff against base branch (default: main) and runs only the affected
# local verification gates, reusing a single Release build across all steps.

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$REPO_ROOT"

COMMAND="check"
BASE_REF="${DEV_BASE_REF:-main}"
EXPLICIT_BASE=0
if [[ -n "${DEV_BASE_REF:-}" ]]; then
    EXPLICIT_BASE=1
fi
DRY_RUN=0
FULL_E2E=0
ALL_TESTS=0
FILES_OVERRIDE=""
EXTRA_ARGS=()
_DEV_SESSION_LOG_DIR=""

usage() {
    cat <<'EOF'
Usage: ./dev.sh [command] [options]

Commands:
  check       Run only verification gates affected by current changes (default)
  test        Build Release once and run unit + property tests (--all includes analyzers)
  e2e         Run E2E smoke suite (--full runs full tests/run-tests.sh suite)
  mutation    Run Roslyn incremental mutation smoke (tests/run-mutation-smoke.sh)
  stryker     Run targeted Stryker mutation test (./dev.sh stryker <src-relative-file> [test-filter])
  formal      Run TLA+ and Spock formal model checks (specs/formal/run-formal-checks.sh)
  lint        Run dotnet format verification, shell/Python/workflow lint, and E2E script parity validation
  coverage    Run Release unit tests with XPlat coverage and enforce the per-file coverage floor
  sonar       Query SonarCloud quality gate and open issues for a PR (./dev.sh sonar <PR>)
  hooks       Install/sync local Git hooks (setup-hook.sh)
  all         Run all required pre-PR gates (build once, lint, unit/analyzer tests, mutation, E2E smoke)
  help        Show this help message

Options:
  --base <ref>     Base Git ref for diff detection (default: main)
  --files <list>   Comma- or newline-separated file list override (for testing/CI)
  --dry-run        Print selected gates without executing them
  --full           With 'e2e', run full ./tests/run-tests.sh instead of basic smoke
  --all            With 'test', also run Zipper.Analyzers.Tests
EOF
}

if [[ $# -gt 0 ]]; then
    case "$1" in
        check|test|e2e|mutation|stryker|formal|lint|coverage|sonar|hooks|all|help|-h|--help)
            COMMAND="$1"
            shift
            ;;
        -*)
            ;;
        *)
            echo "Error: Unknown command '$1'." >&2
            usage >&2
            exit 1
            ;;
    esac
fi

while [[ $# -gt 0 ]]; do
    case "$1" in
        --base)
            if [[ $# -lt 2 || -z "${2:-}" ]]; then
                echo "Error: --base requires a Git ref argument" >&2
                exit 1
            fi
            BASE_REF="$2"
            EXPLICIT_BASE=1
            shift 2
            ;;
        --files)
            if [[ $# -lt 2 ]]; then
                echo "Error: --files requires a comma-separated file list" >&2
                exit 1
            fi
            FILES_OVERRIDE="$2"
            shift 2
            ;;
        --dry-run)
            DRY_RUN=1
            shift
            ;;
        --full)
            FULL_E2E=1
            shift
            ;;
        --all)
            ALL_TESTS=1
            shift
            ;;
        -h|--help)
            COMMAND="help"
            shift
            ;;
        *)
            EXTRA_ARGS+=("$1")
            shift
            ;;
    esac
done

if [[ "$COMMAND" == "help" ]]; then
    usage
    exit 0
fi

run_step() {
    local label="$1"
    shift
    if [[ "$DRY_RUN" -eq 1 ]]; then
        echo "[dry-run] $label -> $*"
        return 0
    fi
    echo "==> [dev] $label"
    local log_dir="${DEV_CHECK_LOG_DIR:-}"
    if [[ -z "$log_dir" ]]; then
        if [[ -z "${_DEV_SESSION_LOG_DIR:-}" ]]; then
            _DEV_SESSION_LOG_DIR=$(mktemp -d "${TMPDIR:-/tmp}/zipper-dev.XXXXXX") || return 1
        fi
        log_dir="$_DEV_SESSION_LOG_DIR"
    fi
    mkdir -p "$log_dir" || return 1
    local log_file
    log_file=$(mktemp "$log_dir/check.XXXXXX") || return 1
    python3 .github/scripts/run-check.py --log "$log_file" -- "$@"
}

check_dotnet_sdk() {
    if [[ "$DRY_RUN" -eq 1 || ! -f "$REPO_ROOT/global.json" ]]; then
        return 0
    fi
    local required_sdk
    required_sdk=$(python3 -c 'import json, sys; print(json.load(open(sys.argv[1], encoding="utf-8")).get("sdk", {}).get("version", ""))' "$REPO_ROOT/global.json" 2>/dev/null || true)
    if [[ -z "$required_sdk" ]]; then
        return 0
    fi
    if ! command -v dotnet >/dev/null 2>&1; then
        echo "Error: dotnet CLI not found. Required .NET SDK ${required_sdk} (from global.json)." >&2
        echo "Install it with: curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh && bash /tmp/dotnet-install.sh --version ${required_sdk} --install-dir \"\$HOME/.dotnet\"" >&2
        return 1
    fi
    if ! dotnet --list-sdks 2>/dev/null | grep -Fq "${required_sdk} "; then
        echo "Error: Required .NET SDK ${required_sdk} (from global.json) is not installed." >&2
        echo "Install it with: curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh && bash /tmp/dotnet-install.sh --version ${required_sdk} --install-dir \"\$HOME/.dotnet\"" >&2
        return 1
    fi
}

ensure_release_build() {
    if [[ "${_DEV_BUILT_RELEASE:-0}" -eq 1 ]]; then
        return 0
    fi
    check_dotnet_sdk
    run_step "Build solution (Release)" dotnet build zipper.sln -c Release
    _DEV_BUILT_RELEASE=1
}

resolve_zipper_binary() {
    if [[ "$DRY_RUN" -eq 1 ]]; then
        ZIPPER_EXECUTABLE="$REPO_ROOT/src/bin/Release/net10.0/Zipper"
        export ZIPPER_EXECUTABLE
        return 0
    fi
    ensure_release_build
    # shellcheck source=tests/_zipper-cli.sh
    source "$REPO_ROOT/tests/_zipper-cli.sh"
    export ZIPPER_EXECUTABLE="${_ZIPPER_BIN}"
}

collect_changed_files() {
    if [[ -n "$FILES_OVERRIDE" ]]; then
        printf '%s\n' "$FILES_OVERRIDE" | tr ',' '\n' | sed '/^[[:space:]]*$/d' | sort -u
        return 0
    fi

    local base_commit=""
    if git rev-parse --verify "${BASE_REF}^{commit}" >/dev/null 2>&1; then
        base_commit="$BASE_REF"
    elif git rev-parse --verify "origin/${BASE_REF}^{commit}" >/dev/null 2>&1; then
        base_commit="origin/${BASE_REF}"
    elif [[ "$EXPLICIT_BASE" -eq 0 ]] && git rev-parse --verify "HEAD~1^{commit}" >/dev/null 2>&1; then
        echo "Warning: Default base ref '${BASE_REF}' not found; falling back to 'HEAD~1'." >&2
        base_commit="HEAD~1"
    elif [[ "$EXPLICIT_BASE" -eq 0 ]] && git rev-parse --verify "HEAD^{commit}" >/dev/null 2>&1; then
        echo "Warning: Default base ref '${BASE_REF}' not found; falling back to 'HEAD'." >&2
        base_commit="HEAD"
    else
        echo "Error: Cannot resolve base ref '${BASE_REF}' (checked '${BASE_REF}' and 'origin/${BASE_REF}')." >&2
        return 1
    fi

    local committed staged working untracked
    committed=$(git diff --name-only --no-renames "${base_commit}...HEAD") || return 1
    staged=$(git diff --cached --name-only --no-renames) || return 1
    working=$(git diff --name-only --no-renames) || return 1
    untracked=$(git ls-files --others --exclude-standard) || return 1
    printf '%s\n' "$committed" "$staged" "$working" "$untracked" | sed '/^[[:space:]]*$/d' | sort -u
}


run_check() {
    local raw_files
    if ! raw_files="$(collect_changed_files)"; then
        return 1
    fi
    if [[ -f tools/knowledge.py || -f docs/architecture.md ]]; then
        run_step "Validate knowledge graph and show change impact" python3 tools/knowledge.py --check --paths <<< "$raw_files"
    fi
    local changed_files=()
    while IFS= read -r _f; do
        [[ -n "$_f" ]] && changed_files+=("$_f")
    done <<< "$raw_files"
    if [[ "${#changed_files[@]}" -eq 0 ]]; then
        echo "[dev] No changed files detected relative to '$BASE_REF'. Nothing to run."
        return 0
    fi

    # Cheap contract gates the CI `lint` job runs unconditionally. Running
    # them on every local change keeps local-green/CI-red divergence (the
    # post-push babysit loop) from starting here.
    if [[ -f tests/check-repo-hygiene.sh ]]; then
        run_step "Check repo hygiene (oversized files, swallowed output)" bash tests/check-repo-hygiene.sh
    fi
    if [[ -f tests/validate-req-traceability.sh ]]; then
        run_step "Validate requirement traceability" bash tests/validate-req-traceability.sh --strict
    fi
    if [[ -f tools/typesafe-audit/checks/requirements/prechecks.py ]] && git rev-parse --verify -q origin/main >/dev/null 2>&1; then
        run_step "Check immutable requirement IDs" python3 tools/typesafe-audit/checks/requirements/prechecks.py origin/main
    fi

    local need_build=0
    local need_format=0
    local need_unit_tests=0
    local need_docs_drift=0
    local need_analyzer_tests=0
    local need_mutation=0
    local need_formal=0
    local need_e2e_smoke=0
    local need_parity=0
    local need_ci_tests=0
    local need_runner_tests=0
    local need_typesafe_audit=0
    local need_python_lint=0
    local need_shell_lint=0
    local need_workflow_lint=0
    local need_complexity=0
    local specific_e2e_scripts=()

    local scope
    scope=$(printf '%s\0' "${changed_files[@]}" | python3 .github/scripts/change-scope.py)
    if [[ "$scope" == *"only_runner=true"* ]]; then
        need_runner_tests=1
        need_docs_drift=1
        need_python_lint=1
        need_complexity=1
    else
    for file in "${changed_files[@]}"; do
        scope=$(printf '%s\0' "$file" | python3 .github/scripts/change-scope.py)
        if [[ "$scope" == *"only_docs=true"* ]]; then
            need_docs_drift=1
            continue
        fi

        case "$file" in
            src/Zipper.Analyzers/*|src/Zipper.Analyzers.Tests/*)
                need_build=1
                need_format=1
                need_analyzer_tests=1
                if [[ "$file" == src/Zipper.Analyzers/*.cs || "$file" == src/Zipper.Analyzers/*/*.cs ]]; then
                    need_complexity=1
                fi
                ;;
            src/Zipper.Tests/*)
                need_build=1
                need_format=1
                need_unit_tests=1
                ;;
            src/*)
                need_build=1
                need_format=1
                need_unit_tests=1
                if [[ "$file" == *.cs ]]; then
                    need_mutation=1
                    need_e2e_smoke=1
                    need_complexity=1
                fi
                case "$file" in
                    src/ParallelFileGenerator.cs|src/ZipArchiveSink.cs|src/DiskBackedFileDataList.cs|src/ArchiveTests/ArchiveTestSuiteGenerator.cs)
                        need_formal=1
                        ;;
                    *)
                        ;;
                esac
                ;;
            specs/formal/*)
                need_formal=1
                if [[ "$file" == *.sh ]]; then
                    need_shell_lint=1
                fi
                ;;
            Directory.Build.props|.editorconfig|zipper.sln|BannedSymbols.txt|BannedSyntaxes.txt|global.json)
                need_build=1
                need_format=1
                need_unit_tests=1
                need_analyzer_tests=1
                need_parity=1
                ;;
            tools/ephyra-harness/*.rs|tools/ephyra-harness/*.toml|tools/ephyra-harness/Cargo.lock)
                need_complexity=1
                need_ci_tests=1
                need_docs_drift=1
                ;;
            .github/workflows/*|.github/scripts/*|.github/actions/*|tools/*|tests/ci/*|tests/perf/*)
                need_ci_tests=1
                need_docs_drift=1
                if [[ "$file" == .github/workflows/* ]]; then
                    need_workflow_lint=1
                fi
                if [[ "$file" == tools/typesafe-audit/* || "$file" == .github/workflows/typesafe-*.yml ]]; then
                    need_typesafe_audit=1
                fi
                if [[ "$file" == *.py ]]; then
                    need_python_lint=1
                    need_complexity=1
                fi
                ;;
            .github/hooks/*|setup-hook.sh|setup-hook.bat|dev.sh|dev.bat)
                need_parity=1
                need_ci_tests=1
                need_docs_drift=1
                if [[ "$file" != *.bat ]]; then
                    need_shell_lint=1
                fi
                ;;
            .zipper-runner/*)
                need_runner_tests=1
                need_docs_drift=1
                if [[ "$file" == *.py ]]; then
                    need_python_lint=1
                    need_complexity=1
                fi
                ;;
            .pi-lens.json)
                ;;
            ruff.toml)
                need_python_lint=1
                ;;
            tests/wait-for-reviews.sh|tests/test-unified-workflow.sh|tests/test-unified-workflow.bat|tests/test-artifact-handling.sh|tests/test-ci-build-props.sh|tests/validate-*.sh|tests/validate-*.bat)
                need_ci_tests=1
                need_parity=1
                need_docs_drift=1
                if [[ "$file" == tests/wait-for-reviews.sh ]]; then
                    need_shell_lint=1
                fi
                if [[ "$file" =~ ^tests/(test-[a-zA-Z0-9._-]+|run-e2e-[a-zA-Z0-9._-]+)\.sh$ ]]; then
                    specific_e2e_scripts+=("$file")
                fi
                ;;
            tests/*)
                need_parity=1
                need_docs_drift=1
                if [[ "$file" == *.py ]]; then
                    need_python_lint=1
                fi
                if [[ "$file" =~ ^tests/(test-[a-zA-Z0-9._-]+|run-e2e-[a-zA-Z0-9._-]+)\.sh$ ]]; then
                    specific_e2e_scripts+=("$file")
                fi
                ;;
            *)
                need_build=1
                need_unit_tests=1
                ;;
        esac
    done

    fi

    # Full unit test suite already includes DocsDriftTests
    if [[ "$need_unit_tests" -eq 1 ]]; then
        need_docs_drift=0
    fi

    if [[ "$need_parity" -eq 1 ]]; then
        run_step "Validate E2E .sh/.bat parity" bash tests/validate-e2e-parity.sh --strict
        run_step "Validate build properties contract" bash tests/test-ci-build-props.sh
    fi

    if [[ "$need_ci_tests" -eq 1 ]]; then
        run_step "Run CI workflow contract tests" python3 -m unittest discover -s tests/ci -p "test_*.py"
        run_step "Run workflow artifact handling check" bash tests/test-artifact-handling.sh
        run_step "Run coverage gate action tests" bash .github/actions/coverage-gate/test-coverage-gate.sh
    fi

    if [[ "$need_build" -eq 1 || "$need_unit_tests" -eq 1 || "$need_docs_drift" -eq 1 || "$need_analyzer_tests" -eq 1 || "$need_e2e_smoke" -eq 1 || "${#specific_e2e_scripts[@]}" -gt 0 ]]; then
        ensure_release_build
        if [[ "$need_ci_tests" -eq 1 ]]; then
            run_step "Verify SDK hook synchronization" env PYTHONPATH=tests/ci python3 -m unittest test_dev_cli.DevCliAndLocalWorkflowTests.test_directory_build_props_msbuild_sync_git_hooks_targets_succeed
        fi
    fi

    if [[ "$need_format" -eq 1 ]]; then
        run_step "Verify code formatting" dotnet format --verify-no-changes zipper.sln --no-restore
    fi

    if [[ "$need_python_lint" -eq 1 ]]; then
        if command -v ruff >/dev/null 2>&1; then
            run_step "Run Python lint (ruff)" ruff check
        else
            echo "Warning: ruff not found on PATH; skipping local Python lint." >&2
        fi
    fi

    if [[ "$need_shell_lint" -eq 1 ]]; then
        if command -v shellcheck >/dev/null 2>&1; then
            run_step "Run shell lint (shellcheck)" shellcheck -S warning tests/wait-for-reviews.sh dev.sh setup-hook.sh tests/check-repo-hygiene.sh .github/hooks/pre-commit .github/hooks/pre-push .github/hooks/post-commit specs/formal/run-formal-checks.sh
        else
            echo "Warning: shellcheck not found on PATH; skipping local shell lint." >&2
        fi
    fi

    if [[ "$need_workflow_lint" -eq 1 ]]; then
        if command -v actionlint >/dev/null 2>&1; then
            run_step "Run workflow lint (actionlint)" actionlint
        else
            echo "Warning: actionlint not found on PATH; skipping local workflow lint." >&2
        fi
    fi

    if [[ "$need_complexity" -eq 1 && -f .github/scripts/check-complexity.py ]]; then
        if [[ -n "$FILES_OVERRIDE" ]]; then
            run_step "Check diff complexity" python3 .github/scripts/check-complexity.py --files "$FILES_OVERRIDE"
        else
            run_step "Check diff complexity" python3 .github/scripts/check-complexity.py --base "$BASE_REF"
        fi
    fi


    if [[ "$need_runner_tests" -eq 1 ]]; then
        run_step "Run zipper-runner tests" python3 -m unittest discover -s .zipper-runner/tests -p "test_*.py"
    fi

    if [[ "$need_typesafe_audit" -eq 1 ]]; then
        local already_queued=0
        for script in ${specific_e2e_scripts[@]+"${specific_e2e_scripts[@]}"}; do
            if [[ "$script" == "tests/test-typesafe-audit.sh" ]]; then
                already_queued=1
                break
            fi
        done
        if [[ "$already_queued" -eq 0 && -f tests/test-typesafe-audit.sh ]]; then
            run_step "Run TypeSafe audit E2E check" bash tests/test-typesafe-audit.sh
        fi
    fi

    if [[ "$need_docs_drift" -eq 1 ]]; then
        run_step "Run DocsDriftTests" dotnet test src/Zipper.Tests/Zipper.Tests.csproj --no-build -c Release --filter "FullyQualifiedName~DocsDriftTests"
    fi

    if [[ "$need_unit_tests" -eq 1 ]]; then
        run_step "Run unit + property tests" dotnet test src/Zipper.Tests/Zipper.Tests.csproj --no-build -c Release
    fi

    if [[ "$need_analyzer_tests" -eq 1 ]]; then
        run_step "Run Roslyn analyzer tests" dotnet test src/Zipper.Analyzers.Tests/Zipper.Analyzers.Tests.csproj --no-build -c Release
    fi

    if [[ "$need_formal" -eq 1 ]]; then
        if command -v everystate >/dev/null 2>&1 || command -v npx >/dev/null 2>&1; then
            run_step "Run formal model checks" bash specs/formal/run-formal-checks.sh
        else
            echo "Warning: neither everystate nor npx found on PATH; skipping local formal model checks." >&2
        fi
    fi

    if [[ "$need_mutation" -eq 1 ]]; then
        run_step "Run incremental mutation smoke" bash tests/run-mutation-smoke.sh
    fi

    if [[ "$need_e2e_smoke" -eq 1 || "${#specific_e2e_scripts[@]}" -gt 0 ]]; then
        resolve_zipper_binary
    fi
    if [[ "$need_e2e_smoke" -eq 1 ]]; then
        run_step "Run basic E2E smoke" bash tests/run-e2e-basic.sh
    fi
    for script in ${specific_e2e_scripts[@]+"${specific_e2e_scripts[@]}"}; do
        if [[ "$need_e2e_smoke" -eq 1 && "$script" == "tests/run-e2e-basic.sh" ]]; then
            continue
        fi
        if [[ -f "$script" ]]; then
            run_step "Run modified E2E script ($script)" bash "$script"
        fi
    done
}

case "$COMMAND" in
    check)
        run_check
        ;;
    test)
        ensure_release_build
        run_step "Run unit + property tests" dotnet test src/Zipper.Tests/Zipper.Tests.csproj --no-build -c Release ${EXTRA_ARGS[@]+"${EXTRA_ARGS[@]}"}
        if [[ "$ALL_TESTS" -eq 1 ]]; then
            run_step "Run Roslyn analyzer tests" dotnet test src/Zipper.Analyzers.Tests/Zipper.Analyzers.Tests.csproj --no-build -c Release
        fi
        ;;
    e2e)
        resolve_zipper_binary
        if [[ "$FULL_E2E" -eq 1 ]]; then
            run_step "Run full E2E suite" bash tests/run-tests.sh
        else
            run_step "Run basic E2E smoke" bash tests/run-e2e-basic.sh
        fi
        ;;
    mutation)
        run_step "Run incremental mutation smoke" bash tests/run-mutation-smoke.sh ${EXTRA_ARGS[@]+"${EXTRA_ARGS[@]}"}
        ;;
    stryker)
        if [[ ${#EXTRA_ARGS[@]} -lt 1 ]]; then
            echo "Error: stryker requires a src-relative file path (e.g. ./dev.sh stryker PathValidator.cs 'FullyQualifiedName~PathValidatorTests')" >&2
            exit 1
        fi
        stryker_target="${EXTRA_ARGS[0]#src/}"
        stryker_filter="${EXTRA_ARGS[1]:-}"
        if [[ "$DRY_RUN" -eq 1 ]]; then
            stryker_dry="dotnet stryker --mutate '$stryker_target'"
            if [[ -n "$stryker_filter" ]]; then
                stryker_dry+=" --test-case-filter '$stryker_filter'"
            fi
            echo "[dry-run] Run Stryker mutation test -> $stryker_dry"
        else
            check_dotnet_sdk
            stryker_cfg=$(mktemp "${TMPDIR:-/tmp}/zipper-stryker.XXXXXX.json")
            python3 - "$stryker_cfg" "$stryker_target" "$stryker_filter" <<'PY'
import json, sys
cfg_path, target, test_filter = sys.argv[1], sys.argv[2], sys.argv[3]
data = {
    "stryker-config": {
        "project": "Zipper.csproj",
        "test-projects": ["Zipper.Tests/Zipper.Tests.csproj"],
        "mutate": [target],
        "concurrency": 6,
        "reporters": ["progress", "cleartext"],
    }
}
if test_filter:
    data["stryker-config"]["test-case-filter"] = test_filter
with open(cfg_path, "w", encoding="utf-8") as fh:
    json.dump(data, fh, indent=2)
PY
            stryker_rc=0
            (cd "$REPO_ROOT/src" && dotnet stryker --config-file "$stryker_cfg" --skip-version-check) || stryker_rc=$?
            rm -f "$stryker_cfg"
            exit "$stryker_rc"
        fi
        ;;
    formal)
        run_step "Run formal model checks" bash specs/formal/run-formal-checks.sh
        ;;
    lint)
        run_step "Verify code formatting" dotnet format --verify-no-changes zipper.sln
        run_step "Validate E2E .sh/.bat parity" bash tests/validate-e2e-parity.sh --strict
        if command -v ruff >/dev/null 2>&1; then
            run_step "Run Python lint (ruff)" ruff check
        else
            echo "Warning: ruff not found on PATH; skipping local Python lint." >&2
        fi
        if command -v shellcheck >/dev/null 2>&1; then
            run_step "Run shell lint (shellcheck)" shellcheck -S warning tests/wait-for-reviews.sh dev.sh setup-hook.sh tests/check-repo-hygiene.sh .github/hooks/pre-commit .github/hooks/pre-push .github/hooks/post-commit specs/formal/run-formal-checks.sh
        else
            echo "Warning: shellcheck not found on PATH; skipping local shell lint." >&2
        fi
        if command -v actionlint >/dev/null 2>&1; then
            run_step "Run workflow lint (actionlint)" actionlint
        else
            echo "Warning: actionlint not found on PATH; skipping local workflow lint." >&2
        fi
        ;;
    coverage)
        ensure_release_build
        run_step "Run unit tests with XPlat coverage" dotnet test src/Zipper.Tests/Zipper.Tests.csproj --no-build -c Release --collect:"XPlat Code Coverage" --results-directory ./TestResults ${EXTRA_ARGS[@]+"${EXTRA_ARGS[@]}"}
        run_step "Enforce per-file coverage floor (50%)" python3 .github/actions/coverage-gate/check-per-file-coverage.py --reports "TestResults/*/coverage.cobertura.xml" --min-coverage 50 --min-lines 20
        ;;
    sonar)
        if [[ "$DRY_RUN" -eq 1 ]]; then
            echo "[dry-run] Query SonarCloud quality gate -> python3 .github/scripts/check-sonar.py ${EXTRA_ARGS[*]:-}"
        else
            python3 .github/scripts/check-sonar.py ${EXTRA_ARGS[@]+"${EXTRA_ARGS[@]}"}
        fi
        ;;
    hooks)
        run_step "Sync local Git hooks" bash setup-hook.sh
        ;;
    all)
        run_step "Validate knowledge graph" python3 tools/knowledge.py --check
        run_step "Validate E2E .sh/.bat parity" bash tests/validate-e2e-parity.sh --strict
        run_step "Validate build properties contract" bash tests/test-ci-build-props.sh
        run_step "Check repo hygiene (oversized files, swallowed output)" bash tests/check-repo-hygiene.sh
        run_step "Validate requirement traceability" bash tests/validate-req-traceability.sh --strict
        if git rev-parse --verify -q origin/main >/dev/null 2>&1; then
            run_step "Check immutable requirement IDs" python3 tools/typesafe-audit/checks/requirements/prechecks.py origin/main
        else
            run_step "Check immutable requirement IDs" python3 tools/typesafe-audit/checks/requirements/prechecks.py main
        fi
        run_step "Run CI workflow contract tests" python3 -m unittest discover -s tests/ci -p "test_*.py"
        run_step "Run golden helper and runner tests" python3 -m unittest discover -s tests/goldens/lib/_test -p 'test_*.py'
        run_step "Run zipper-runner tests" python3 -m unittest discover -s .zipper-runner/tests -p "test_*.py"
        run_step "Run workflow artifact handling check" bash tests/test-artifact-handling.sh
        run_step "Run coverage gate action tests" bash .github/actions/coverage-gate/test-coverage-gate.sh
        run_step "Validate candidate Git hooks" python3 .github/scripts/validate-hooks.py
        if command -v ruff >/dev/null 2>&1; then
            run_step "Run Python lint (ruff)" ruff check
        else
            echo "Warning: ruff not found on PATH; skipping local Python lint." >&2
        fi
        if command -v shellcheck >/dev/null 2>&1; then
            run_step "Run shell lint (shellcheck)" shellcheck -S warning tests/wait-for-reviews.sh dev.sh setup-hook.sh tests/check-repo-hygiene.sh .github/hooks/pre-commit .github/hooks/pre-push .github/hooks/post-commit specs/formal/run-formal-checks.sh
        else
            echo "Warning: shellcheck not found on PATH; skipping local shell lint." >&2
        fi
        if command -v actionlint >/dev/null 2>&1; then
            run_step "Run workflow lint (actionlint)" actionlint
        else
            echo "Warning: actionlint not found on PATH; skipping local workflow lint." >&2
        fi
        if [[ -f .github/scripts/check-complexity.py ]]; then
            run_step "Check diff complexity" python3 .github/scripts/check-complexity.py --base "$BASE_REF"
        fi
        ensure_release_build
        run_step "Verify SDK hook synchronization" env PYTHONPATH=tests/ci python3 -m unittest test_dev_cli.DevCliAndLocalWorkflowTests.test_directory_build_props_msbuild_sync_git_hooks_targets_succeed
        run_step "Verify code formatting" dotnet format --verify-no-changes zipper.sln --no-restore
        run_step "Run unit + property tests" dotnet test src/Zipper.Tests/Zipper.Tests.csproj --no-build -c Release
        run_step "Run Roslyn analyzer tests" dotnet test src/Zipper.Analyzers.Tests/Zipper.Analyzers.Tests.csproj --no-build -c Release
        if command -v everystate >/dev/null 2>&1 || command -v npx >/dev/null 2>&1; then
            run_step "Run formal model checks" bash specs/formal/run-formal-checks.sh
        else
            echo "Warning: neither everystate nor npx found on PATH; skipping local formal model checks." >&2
        fi
        run_step "Run incremental mutation smoke" bash tests/run-mutation-smoke.sh
        resolve_zipper_binary
        run_step "Run basic E2E smoke" bash tests/run-e2e-basic.sh
        ;;
esac
