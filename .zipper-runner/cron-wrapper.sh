#!/bin/bash
# Autonomous Runner Cron Wrapper
# Configures a clean shell environment for headless cron execution.

export HOME="${HOME:-/home/$(whoami)}"
export USER="${USER:-$(whoami)}"

RUNNER_BASE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
LOGS_DIR="$RUNNER_BASE/logs"
cd "$RUNNER_BASE/.." || exit 1

export PATH="/home/linuxbrew/.linuxbrew/bin:$HOME/.opencode/bin:$HOME/.gemini/antigravity-cli/bin:$HOME/.local/bin:${DOTNET_ROOT:-$HOME/.dotnet}:$HOME/dotnet:$HOME/bin:/usr/local/bin:/usr/bin:/bin:$PATH"

if [[ -z "${DOTNET_ROOT:-}" ]]; then
    RUNNER_DOTNET_EXE=$(command -v dotnet || true)
    if [[ -n "$RUNNER_DOTNET_EXE" ]]; then
        _RESOLVED_DOTNET=$(readlink -f "$RUNNER_DOTNET_EXE" 2>/dev/null || python3 -c 'import os, sys; print(os.path.realpath(sys.argv[1]))' "$RUNNER_DOTNET_EXE")
        DOTNET_ROOT="$(dirname "$_RESOLVED_DOTNET")"
        export DOTNET_ROOT
    fi
fi

if [[ "${RUNNER_LOG_TO_JOURNAL_ONLY:-0}" == "1" && " $* " != *" --preflight "* ]]; then
    echo "==== Starting Autonomous Runner Cron Run: $(date) ===="
    /usr/bin/env python3 -u "$RUNNER_BASE/runner.py" "$@"
    RUNNER_EXIT_CODE=$?
    echo "==== Finished Autonomous Runner Cron Run: $(date) with exit code $RUNNER_EXIT_CODE ===="
    exit $RUNNER_EXIT_CODE
fi

mkdir -p "$LOGS_DIR"
# Throttle log-directory scans to once per hour and prune both run_* and deploy_* logs.
PRUNE_STAMP="$LOGS_DIR/.last-prune"
if [[ ! -f "$PRUNE_STAMP" ]] || [[ -n "$(find "$PRUNE_STAMP" -mmin +60 2>/dev/null)" ]]; then
    touch "$PRUNE_STAMP" 2>/dev/null || true
    find "$LOGS_DIR" -maxdepth 1 -type f \( -name "run_*.log" -o -name "deploy_*.log" \) -mtime +7 -delete 2>/dev/null || true
fi

TIMESTAMP=$(date +"%Y%m%d_%H%M%S")
# The intake and babysit timers can fire in the same minute, so a name built
# from the timestamp alone makes two processes append to one file: interleaved
# output, duplicated banners, and an exit line that reports the other run's
# duration. Mode and PID keep every invocation's log distinct.
MODE="intake"
for arg in "$@"; do
    case "$arg" in
        --babysit-only) MODE="babysit" ;;
        *) ;;  # any other flag leaves the mode alone
    esac
done
LOG_FILE="$LOGS_DIR/run_${TIMESTAMP}_${MODE}_$$.log"

echo "==== Starting Autonomous Runner Cron Run: $(date) ====" >> "$LOG_FILE"
/usr/bin/env python3 -u "$RUNNER_BASE/runner.py" "$@" >> "$LOG_FILE" 2>&1
RUNNER_EXIT_CODE=$?
echo "==== Finished Autonomous Runner Cron Run: $(date) with exit code $RUNNER_EXIT_CODE ====" >> "$LOG_FILE"
if [[ " $* " == *" --preflight "* ]]; then
    tail -n 40 "$LOG_FILE"
fi
exit $RUNNER_EXIT_CODE
