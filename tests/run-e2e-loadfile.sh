#!/bin/bash

# E2E tests for --loadfile-only and Chaos Engine features.
# Builds the binary ONCE and reuses it.
#
# Covers: DAT loadfile-only, OPT loadfile-only, custom delimiters, EOL,
#         chaos mode, properties JSON, dependency validation.

set -euo pipefail

# --- Configuration ---

TEST_OUTPUT_DIR="./results/e2e-loadfile"
PROJECT="src/Zipper.csproj"

# Dynamically locate the built framework directory
BUILD_DIR=$(find src/bin/Release -mindepth 1 -maxdepth 1 -type d -name "net*" -print -quit 2>/dev/null || true)
[[ -z "$BUILD_DIR" ]] && BUILD_DIR="src/bin/Release/net10.0" # Fallback

# --- Helper Functions ---

function print_success() {
  echo -e "\e[42m[ SUCCESS ]\e[0m $1"
}

function print_info() {
  echo -e "\e[44m[ INFO ]\e[0m $1"
}

function print_error() {
  echo -e "\e[41m[ ERROR ]\e[0m $1"
  exit 1
}

# --- Build Once ---

# Reuse shared CLI resolver so parent runners (like run-tests.sh) do not rebuild Release a second time.
# shellcheck source=./_zipper-cli.sh
source "$(dirname "$0")/_zipper-cli.sh"
if [[ -n "${ZIPPER_EXECUTABLE+x}" ]]; then
    BINARY=("$ZIPPER_EXECUTABLE")
elif [[ -n "${_ZIPPER_BIN:-}" && -x "${_ZIPPER_BIN}" ]]; then
    BINARY=("$_ZIPPER_BIN")
else
    BINARY=("dotnet" "run" "--project" "$PROJECT" "-c" "Release" "--")
fi
print_info "Using binary: ${BINARY[*]}"

# --- Setup ---

rm -rf "$TEST_OUTPUT_DIR"
mkdir -p "$TEST_OUTPUT_DIR"
PASSED=0
TOTAL=0

function run_test() {
    local test_name="$1"
    shift
    print_info "START: $test_name"
    "${BINARY[@]}" "$@"
    print_info "END: $test_name"
}

# ================================================================
# Test 1: Basic DAT loadfile-only generation
# ================================================================
TOTAL=$((TOTAL + 1))
run_test "DAT loadfile-only" \
    --loadfile-only --count 100 --output-path "$TEST_OUTPUT_DIR/dat_basic"

dat_file=$(find "$TEST_OUTPUT_DIR/dat_basic" -name "*.dat" -print -quit)
[[ -z "$dat_file" ]] && print_error "No .dat file found"

# Verify line count (header + 100 data rows)
line_count=$(wc -l < "$dat_file" | tr -d ' ')
[[ "$line_count" -ne 101 ]] && print_error "DAT line count: expected 101, got $line_count"
print_info "DAT line count OK ($line_count)"

# Verify no ZIP was created
zip_count=$(find "$TEST_OUTPUT_DIR/dat_basic" -name "*.zip" -print -quit | wc -l)
[[ "$zip_count" -ne 0 ]] && print_error "Expected no .zip file in loadfile-only mode"
print_info "No ZIP file created (correct)"

# Verify properties JSON
props_file=$(find "$TEST_OUTPUT_DIR/dat_basic" -name "*_properties.json" -print -quit)
[[ -z "$props_file" ]] && print_error "No _properties.json file found"
grep -q '"format"' "$props_file" || print_error "Properties JSON missing Format field"
grep -q '"totalRecords"' "$props_file" || print_error "Properties JSON missing TotalRecords field"
grep -q '"delimiters"' "$props_file" || print_error "Properties JSON missing Delimiters field"
print_info "Properties JSON structure OK"

PASSED=$((PASSED + 1))
print_success "Test 1: Basic DAT loadfile-only — PASSED"

# ================================================================
# Test 2: OPT loadfile-only (Opticon 7-column format)
# ================================================================
TOTAL=$((TOTAL + 1))
run_test "OPT loadfile-only" \
    --loadfile-only --loadfile-format opt --count 50 --output-path "$TEST_OUTPUT_DIR/opt_basic"

opt_file=$(find "$TEST_OUTPUT_DIR/opt_basic" -name "*.opt" -print -quit)
[[ -z "$opt_file" ]] && print_error "No .opt file found"

# Verify no header (OPT has no header row, and documents expand to page level)
opt_line_count=$(wc -l < "$opt_file" | tr -d ' ')
[[ "$opt_line_count" -lt 50 ]] && print_error "OPT line count: expected at least 50, got $opt_line_count"

# Verify 7-column comma-separated format (6 commas per line)
bad_lines=0
while IFS= read -r line; do
    comma_count=$(echo "$line" | tr -cd ',' | wc -c)
    [[ "$comma_count" -ne 6 ]] && bad_lines=$((bad_lines + 1))
done < "$opt_file"
[[ "$bad_lines" -ne 0 ]] && print_error "$bad_lines OPT lines don't have 6 commas (7 columns)"
print_info "All OPT lines have correct 7-column format"

# Verify first line starts with Bates Number and has Y in doc-break position
first_line=$(head -n 1 "$opt_file" | sed $'s/^\xEF\xBB\xBF//')
echo "$first_line" | grep -q "^IMG" || print_error "OPT first line doesn't start with IMG prefix"
echo "$first_line" | cut -d',' -f4 | grep -q "Y" || print_error "OPT first line missing Y for doc-break"

PASSED=$((PASSED + 1))
print_success "Test 2: OPT loadfile-only — PASSED"

# ================================================================
# Test 3: Custom delimiters with strict prefix
# ================================================================
TOTAL=$((TOTAL + 1))
run_test "Custom delimiters" \
    --loadfile-only --count 20 --output-path "$TEST_OUTPUT_DIR/dat_custom_delim" \
    --col-delim "char:|" --quote-delim "char:\"" --eol LF

dat_file=$(find "$TEST_OUTPUT_DIR/dat_custom_delim" -name "*.dat" -print -quit)
[[ -z "$dat_file" ]] && print_error "No .dat file found"

# Verify pipe delimiter is present
grep -q "|" "$dat_file" || print_error "Pipe delimiter not found in output"
print_info "Pipe delimiter found OK"

# Verify LF line ending (no CR)
if od -c "$dat_file" | grep -q '\\r'; then
    print_error "Found CR in output, expected LF-only"
fi
print_info "LF line endings OK"

PASSED=$((PASSED + 1))
print_success "Test 3: Custom delimiters — PASSED"

# ================================================================
# Test 4: Chaos mode generates anomalies
# ================================================================
TOTAL=$((TOTAL + 1))
run_test "Chaos mode" \
    --loadfile-only --count 200 --output-path "$TEST_OUTPUT_DIR/dat_chaos" \
    --chaos-mode --chaos-amount "5%" --seed 12345

props_file=$(find "$TEST_OUTPUT_DIR/dat_chaos" -name "*_properties.json" -print -quit)
[[ -z "$props_file" ]] && print_error "No _properties.json file found for chaos test"

# Verify chaos section in properties JSON
grep -q '"enabled": true' "$props_file" || print_error "ChaosMode.Enabled not true in properties"
grep -q '"totalAnomalies"' "$props_file" || print_error "ChaosMode.TotalAnomalies missing"

# Extract anomaly count and verify it's > 0
anomaly_count=$(grep -o '"totalAnomalies": [0-9]*' "$props_file" | grep -o '[0-9]*$')
[[ "$anomaly_count" -eq 0 ]] && print_error "Expected anomalies but TotalAnomalies is 0"
print_info "Chaos anomalies injected: $anomaly_count"

# Verify InjectedAnomalies array exists
grep -q '"injectedAnomalies"' "$props_file" || print_error "Missing InjectedAnomalies array"

# Verify the Chaos Expectation Sidecar is emitted next to the Audit File (REQ-242)
sidecar_file=$(find "$TEST_OUTPUT_DIR/dat_chaos" -name "*_chaos_expectations.json" -print -quit)
[[ -z "$sidecar_file" ]] && print_error "No _chaos_expectations.json sidecar found for chaos test"
grep -q '"schemaVersion": 1' "$sidecar_file" || print_error "Sidecar schemaVersion missing"
grep -q '"outcomeClass"' "$sidecar_file" || print_error "Sidecar outcomeClass missing"
grep -Eq '"outcomeClass": "(parse-fails|parse-succeeds-with-loss|silent-pass)"' "$sidecar_file" || \
    print_error "Sidecar has no known outcome class"
grep -q '"expectedDataRecords"' "$sidecar_file" || print_error "Sidecar expectedDataRecords invariant missing"
print_info "Chaos expectation sidecar OK"

PASSED=$((PASSED + 1))
print_success "Test 4: Chaos mode — PASSED"

# ================================================================
# Test 5: Chaos with specific types filter
# ================================================================
TOTAL=$((TOTAL + 1))
run_test "Chaos with type filter" \
    --loadfile-only --count 100 --output-path "$TEST_OUTPUT_DIR/dat_chaos_typed" \
    --chaos-mode --chaos-amount "10" --chaos-types "quotes,columns" --seed 12345

props_file=$(find "$TEST_OUTPUT_DIR/dat_chaos_typed" -name "*_properties.json" -print -quit)
[[ -z "$props_file" ]] && print_error "No _properties.json file found"

# Verify only specified types appear
grep -Eq '"errorType": "(quotes|columns)"' "$props_file" || \
    print_error "Expected quotes or columns chaos anomalies in filtered output"
if grep -q '"errorType": "encoding"' "$props_file"; then
    print_error "Found 'encoding' chaos type despite not being in --chaos-types filter"
fi
if grep -q '"errorType": "eol"' "$props_file"; then
    print_error "Found 'eol' chaos type despite not being in --chaos-types filter"
fi
print_info "Chaos type filtering OK"

PASSED=$((PASSED + 1))
print_success "Test 5: Chaos type filter — PASSED"

# ================================================================
# Test 6: Dependency validation
# ================================================================
TOTAL=$((TOTAL + 1))



# --chaos-amount without --chaos-mode should fail
if "${BINARY[@]}" --loadfile-only --count 10 --output-path "$TEST_OUTPUT_DIR/reject_3" --chaos-amount "5%" 2>/dev/null; then
    print_error "Should have rejected --chaos-amount without --chaos-mode"
fi
print_info "Rejected --chaos-amount without --chaos-mode"

# --loadfile-only with --target-zip-size should fail
if "${BINARY[@]}" --loadfile-only --count 10 --output-path "$TEST_OUTPUT_DIR/reject_4" --target-zip-size 100MB 2>/dev/null; then
    print_error "Should have rejected --loadfile-only with --target-zip-size"
fi
print_info "Rejected --loadfile-only with --target-zip-size"

# --col-delim without prefix should fail
if "${BINARY[@]}" --loadfile-only --count 10 --output-path "$TEST_OUTPUT_DIR/reject_5" --col-delim "20" 2>/dev/null; then
    print_error "Should have rejected --col-delim without ascii:/char: prefix"
fi
print_info "Rejected --col-delim without ascii:/char: prefix"

# CSV Chaos Engine is supported and should record a CSV-specific anomaly.
"${BINARY[@]}" --loadfile-only --loadfile-format csv --count 10 --output-path "$TEST_OUTPUT_DIR/accept_6" --chaos-mode --chaos-types csv-quote-escape --chaos-amount "100%" --seed 42
props_file=$(find "$TEST_OUTPUT_DIR/accept_6" -name "*_properties.json" -print -quit)
[[ -z "$props_file" ]] && print_error "No _properties.json file found for CSV chaos test"
grep -Eq '"errorType": "csv-quote-escape"' "$props_file" \
    || print_error "CSV Chaos Engine did not record the requested csv-quote-escape anomaly"
if grep -oE '"errorType": "[^"]+"' "$props_file" \
    | grep -Fvx '"errorType": "csv-quote-escape"' >/dev/null; then
    print_error "CSV Chaos Engine recorded an anomaly type not requested by --chaos-types"
fi
print_info "Accepted CSV chaos mode and recorded the requested anomaly"

# --chaos-amount with invalid format should fail
if "${BINARY[@]}" --loadfile-only --count 10 --output-path "$TEST_OUTPUT_DIR/reject_7" --chaos-mode --chaos-amount "abc" 2>/dev/null; then
    print_error "Should have rejected invalid --chaos-amount abc"
fi
print_info "Rejected invalid --chaos-amount abc"


PASSED=$((PASSED + 1))
print_success "Test 6: Dependency validation — PASSED"

# ================================================================
# Test 7: Deterministic output with --seed
# ================================================================
TOTAL=$((TOTAL + 1))
run_test "Deterministic run 1" \
    --loadfile-only --count 20 --output-path "$TEST_OUTPUT_DIR/seed_run1" --seed 999

run_test "Deterministic run 2" \
    --loadfile-only --count 20 --output-path "$TEST_OUTPUT_DIR/seed_run2" --seed 999

dat1=$(find "$TEST_OUTPUT_DIR/seed_run1" -name "*.dat" -print -quit)
dat2=$(find "$TEST_OUTPUT_DIR/seed_run2" -name "*.dat" -print -quit)
[[ -z "$dat1" ]] && print_error "No .dat file found for seed_run1"
[[ -z "$dat2" ]] && print_error "No .dat file found for seed_run2"

# Compare content (files may have different timestamps in names, compare content only)
if ! diff <(cat "$dat1") <(cat "$dat2") > /dev/null; then
    print_error "Deterministic runs produced different output"
fi
print_info "Deterministic output confirmed"

PASSED=$((PASSED + 1))
print_success "Test 7: Deterministic output — PASSED"

# ================================================================
# Test 8: Active subprocess cancellation in Loadfile-Only mode (DAT+OPT)
#
# A 20k DAT+OPT run finishes in ~0.3s, so on a loaded runner the process can
# finish before SIGINT lands (missed window must not count as a pass). Retry
# with escalating counts so a miss widens the next attempt's window instead of
# failing the suite. Attempts and misses are reported; the retry loop only
# costs extra runs after a miss, never on the normal single-attempt path.
# ================================================================
TOTAL=$((TOTAL + 1))
print_info "START: Active subprocess cancellation (DAT+OPT)"
CANCEL_OUT="$TEST_OUTPUT_DIR/cancel_loadfile"
CANCEL_ATTEMPTS=0
CANCEL_MISSES=0
CANCEL_PASSED=0

dump_cancel_diagnostics() {
  local attempt="$1" reason="$2"
  print_info "Cancellation diagnostics (attempt $attempt): $reason"
  print_info "  pid=${CANCEL_PID:-none} alive=$([ -n "${CANCEL_PID:-}" ] && kill -0 "$CANCEL_PID" 2>/dev/null && echo yes || echo no) signal_sent=$CANCEL_SIGNAL_SENT exit_code=${CANCEL_EXIT_CODE:-unset} elapsed_s=$SECONDS"
  print_info "  inventory: $(find "$CANCEL_OUT" -mindepth 1 -maxdepth 1 -printf '%f ' 2>/dev/null || ls "$CANCEL_OUT" 2>/dev/null)"
  print_info "  dat=$(find "$CANCEL_OUT" -name '*.dat' 2>/dev/null | wc -l) opt=$(find "$CANCEL_OUT" -name '*.opt' 2>/dev/null | wc -l) json=$(find "$CANCEL_OUT" -name '*.json' 2>/dev/null | wc -l)"
  if [[ -f "$CANCEL_OUT/sentinel.txt" ]]; then
    print_info "  sentinel=present content=$(< "$CANCEL_OUT/sentinel.txt")"
  else
    print_info "  sentinel=MISSING"
  fi
}

for CANCEL_COUNT in 20000 200000 1000000; do
  CANCEL_ATTEMPTS=$((CANCEL_ATTEMPTS + 1))
  rm -rf "$CANCEL_OUT"
  mkdir -p "$CANCEL_OUT"
  echo "sentinel data" > "$CANCEL_OUT/sentinel.txt"

  CANCEL_PID=""
  CANCEL_SIGNAL_SENT=0
  CANCEL_EXIT_CODE="unset"
  cleanup_cancel_lfo() {
    if [[ -n "$CANCEL_PID" ]]; then
      local cancel_pid="$CANCEL_PID"
      if ! kill -KILL -- "-$cancel_pid" 2>/dev/null; then
        kill -KILL "$cancel_pid" 2>/dev/null || true
      fi
      wait "$cancel_pid" 2>/dev/null || true
      CANCEL_PID=""
    fi
  }
  trap cleanup_cancel_lfo EXIT

  CANCEL_START_S=$SECONDS
  set -m
  "${BINARY[@]}" --loadfile-only --load-file-formats dat,opt --count "$CANCEL_COUNT" --output-path "$CANCEL_OUT" >/dev/null 2>&1 &
  CANCEL_PID=$!
  set +m

  CANCEL_DEADLINE=$((SECONDS + 15))
  while kill -0 "$CANCEL_PID" 2>/dev/null; do
    if compgen -G "$CANCEL_OUT/*.dat" >/dev/null && compgen -G "$CANCEL_OUT/*_properties.json" >/dev/null; then
      if kill -INT -- "-$CANCEL_PID" 2>/dev/null || kill -INT "$CANCEL_PID" 2>/dev/null; then
        CANCEL_SIGNAL_SENT=1
      fi
      break
    fi
    if [[ "$SECONDS" -ge "$CANCEL_DEADLINE" ]]; then
      dump_cancel_diagnostics "$CANCEL_ATTEMPTS" "evidence did not appear within 15s (count $CANCEL_COUNT)"
      print_error "Loadfile-only cancellation evidence did not appear within 15s"
    fi
    sleep 0.01
  done

  if [[ "$CANCEL_SIGNAL_SENT" -ne 1 ]]; then
    # Process exited before the signal could land: a miss, not a result.
    CANCEL_MISSES=$((CANCEL_MISSES + 1))
    CANCEL_EXIT_CODE=0
    wait "$CANCEL_PID" || CANCEL_EXIT_CODE=$?
    CANCEL_PID=""
    trap - EXIT
    # wait reaped the child and the EXIT trap kills the process group, so no
    # child can survive past this point; the trap is the survivor guarantee.
    print_info "Cancellation attempt $CANCEL_ATTEMPTS missed (count $CANCEL_COUNT, process finished in ~$((SECONDS - CANCEL_START_S))s before SIGINT); retrying with a wider window"
    continue
  fi

  EXIT_DEADLINE=$((SECONDS + 15))
  while kill -0 "$CANCEL_PID" 2>/dev/null; do
    if [[ "$SECONDS" -ge "$EXIT_DEADLINE" ]]; then
      if ! kill -KILL -- "-$CANCEL_PID" 2>/dev/null; then
        kill -KILL "$CANCEL_PID" 2>/dev/null || true
      fi
      dump_cancel_diagnostics "$CANCEL_ATTEMPTS" "run did not exit within 15s after SIGINT"
      print_error "Loadfile-only cancellation run did not exit within 15s"
    fi
    sleep 0.01
  done

  CANCEL_EXIT_CODE=0
  wait "$CANCEL_PID" || CANCEL_EXIT_CODE=$?
  CANCEL_PID=""
  trap - EXIT
  # wait reaped the child and the EXIT trap kills the process group on the way
  # out, so no child can survive past this point.

  if [[ "$CANCEL_EXIT_CODE" -ne 130 ]]; then
    # SIGINT sent but exit 0: distinguish "process finished first" (all outputs
    # complete — a miss, retry wider) from "signal ignored mid-flight" (failure).
    complete_dat=$(find "$CANCEL_OUT" -name '*.dat' -size +0c | wc -l)
    complete_opt=$(find "$CANCEL_OUT" -name '*.opt' -size +0c | wc -l)
    complete_json=$(find "$CANCEL_OUT" -name '*_properties.json' -size +0c | wc -l)
    if [[ "$complete_dat" -ge 1 && "$complete_opt" -ge 1 && "$complete_json" -ge 1 ]]; then
      CANCEL_MISSES=$((CANCEL_MISSES + 1))
      print_info "Cancellation attempt $CANCEL_ATTEMPTS missed (count $CANCEL_COUNT: SIGINT landed after outputs completed); retrying with a wider window"
      continue
    fi
    dump_cancel_diagnostics "$CANCEL_ATTEMPTS" "exit code $CANCEL_EXIT_CODE after SIGINT in flight with incomplete outputs"
    print_error "Loadfile-only cancellation exit code expected 130, got $CANCEL_EXIT_CODE"
  fi

  rem_dat=$(find "$CANCEL_OUT" -name "*.dat" | wc -l)
  rem_opt=$(find "$CANCEL_OUT" -name "*.opt" | wc -l)
  rem_json=$(find "$CANCEL_OUT" -name "*.json" | wc -l)
  [[ "$rem_dat" -ne 0 ]] && { dump_cancel_diagnostics "$CANCEL_ATTEMPTS" "$rem_dat leftover .dat files"; print_error "Found $rem_dat leftover .dat files after cancellation"; }
  [[ "$rem_opt" -ne 0 ]] && { dump_cancel_diagnostics "$CANCEL_ATTEMPTS" "$rem_opt leftover .opt files"; print_error "Found $rem_opt leftover .opt files after cancellation"; }
  [[ "$rem_json" -ne 0 ]] && { dump_cancel_diagnostics "$CANCEL_ATTEMPTS" "$rem_json leftover .json files"; print_error "Found $rem_json leftover .json files after cancellation"; }

  if [[ ! -f "$CANCEL_OUT/sentinel.txt" ]] || [[ "$(< "$CANCEL_OUT/sentinel.txt")" != "sentinel data" ]]; then
    dump_cancel_diagnostics "$CANCEL_ATTEMPTS" "sentinel missing or modified"
    print_error "Sentinel file was missing or modified after cancellation cleanup"
  fi

  CANCEL_PASSED=1
  print_info "Cancellation succeeded on attempt $CANCEL_ATTEMPTS (count $CANCEL_COUNT, misses $CANCEL_MISSES)"
  break
done

if [[ "$CANCEL_PASSED" -ne 1 ]]; then
  dump_cancel_diagnostics "$CANCEL_ATTEMPTS" "all $CANCEL_ATTEMPTS attempts missed the in-flight window"
  print_error "Loadfile-only cancellation never landed in flight after $CANCEL_ATTEMPTS attempts ($CANCEL_MISSES misses)"
fi

PASSED=$((PASSED + 1))
print_success "Test 8: Active subprocess cancellation — PASSED (attempts $CANCEL_ATTEMPTS, misses $CANCEL_MISSES)"

# --- Cleanup ---

print_info "Cleaning up..."
rm -rf "$TEST_OUTPUT_DIR"

print_success "All loadfile-only E2E tests passed! ($PASSED/$TOTAL)"
