#!/bin/bash

# Archive Test workflow E2E (tickets #844/#846): CLI interactions for
# --archive-test-suite / --archive-test-cases — publication, validation
# failures, exit codes, frozen smoke membership, replay determinism, and
# independent verification. Uses the shared zipper CLI helper.

set -euo pipefail

# shellcheck source=./_zipper-cli.sh
source "$(dirname "$0")/_zipper-cli.sh"

TEST_OUTPUT_DIR="./results/archive-test-suites"
rm -rf "$TEST_OUTPUT_DIR"
mkdir -p "$TEST_OUTPUT_DIR"

SMOKE_CASES=5    # the frozen smoke set (#834): valid-empty, valid-stored,
                 # valid-deflate, crc-both-mismatch, missing-eocd
ALL_CASES=136    # the frozen complete-catalogue size (#834, +1 #869, +1 #871, +1 #872, +2 #873, +3 #874, +2 #876, +1 #880, +1 #882, +1 #877, +1 #897, +1 #898, +1 consolidated #885/#886/#879, +2 #875, +1 #884, +1 #889, +5 #899, +6 #900, +1 #931, +5 #933, +2 #934 Zip64 descriptors, +7 #934 matrix, +1 #934 clean Unicode Path, +1 #935 nested budget, +2 #935 mixed, +1 #888, +1 #870, +2 #878, +3 #887, +1 #1276, +2 #1277, +1 #1279, +1 #1280, +1 #1281, +1 #1282, +1 #1283, +1 #1285, +1 #1286, +1 #1288, +1 #1289, +1 #1290, +2 #1465, +2 #1467, +4 #1466, +1 manifest RECORD case, +4 #1553 differential/forgery cases, +1 #1606 nested fanout, +1 #1607 extra-field BZip2 overlap, +1 #1608 quoted-overlap DEFLATE, +1 #1609 Zip64 quoted-overlap): non-opt-in Case Keys

# Stored/header-only byte goldens (#846): stored entries plus fixed timestamps
# are byte-stable across runtimes, so the Fixture IDs are frozen and asserted on
# every CI platform. Deflate has no cross-runtime promise; it is replay-checked
# for same-run identity only. Golden mirrored in ArchiveTestSuiteReplayTests.cs,
# tests/test-archive-test-suites.bat, and docs/archive-test-suites.md.
FROZEN_VALID_STORED_ID=atc-d4998f7846f15ca3c2d709a07579a0ba6723f5f7b524ca39953622407b90a24a
FROZEN_VALID_EMPTY_ID=atc-4d275f1fe266174e43c71d2cbe42084da23ce42369a17af7b84a9d165b6c489f

failures=0

function check() {
  local code="$1"
  local message="$2"
  if [[ "$code" -eq 0 ]]; then
    echo -e "\e[42m[ SUCCESS ]\e[0m $message"
  else
    echo -e "\e[41m[ ERROR ]\e[0m $message" >&2
    failures=$((failures + 1))
  fi
}

# Guarded numeric assertion (#846): a failing condition records the failure and
# keeps running the remaining checks — never a bare `[ ... ]; check $?`, which
# `set -e` aborts before the failure is recorded.
function assert_eq() {
  local actual="$1"
  local expected="$2"
  local message="$3"
  if [[ "$actual" -eq "$expected" ]]; then
    check 0 "$message"
  else
    check 1 "$message"
  fi
}

# 1. Pinned Ajv restore + prerequisite (tickets #846/#932): restore the frozen
#    Ajv CLI explicitly with `npm ci` when missing — the only network step —
#    then validate the committed frozen vector. Verification itself runs the
#    restored package via node directly and never downloads; a missing restore
#    fails instead of skipping.
if [[ ! -f tests/archive-tests/node_modules/ajv-cli/dist/index.js ]]; then
  if ! command -v npm >/dev/null 2>&1; then
    check 1 "npm must be installed to restore the pinned Ajv CLI"
  elif ! npm ci --ignore-scripts --prefix tests/archive-tests >/dev/null 2>&1; then
    check 1 "npm ci must restore the pinned Ajv CLI"
  else
    check 0 "pinned Ajv CLI restored via npm ci"
  fi
else
  check 0 "pinned Ajv CLI already restored"
fi
if python3 -c 'import importlib.util, sys
spec = importlib.util.spec_from_file_location("vf", "tests/archive-tests/verify-fixtures.py")
vf = importlib.util.module_from_spec(spec)
spec.loader.exec_module(vf)
v = vf.AjvValidator(vf.DEFAULT_SCHEMA, vf.DEFAULT_AJV)
err = v.check_prerequisite()
if err:
    sys.stderr.write(err + "\n")
    sys.exit(1)
v.validate("tests/fixtures/archive-tests/valid-empty.json")' >/dev/null 2>&1; then
  check 0 "pinned Ajv prerequisite installed and validated the frozen vector"
else
  check 1 "pinned Ajv prerequisite must be installed and validate the frozen vector"
fi

# 2. Smoke suite publication: the five frozen Case Keys as flat pairs.
OUT="$TEST_OUTPUT_DIR/smoke"
zipper --archive-test-suite smoke --seed 42 --output-path "$OUT"
files=$(find "$OUT" -type f | wc -l)
assert_eq "$files" $((SMOKE_CASES * 2)) "smoke suite published $files files ($SMOKE_CASES pairs)"

zips=$(find "$OUT" -maxdepth 1 -name '*.zip' | wc -l)
jsons=$(find "$OUT" -maxdepth 1 -name '*.json' | wc -l)
if [[ "$zips" -eq "$SMOKE_CASES" ]] && [[ "$jsons" -eq "$SMOKE_CASES" ]]; then
  check 0 "smoke suite published $SMOKE_CASES .zip and $SMOKE_CASES .json files"
else
  check 1 "smoke suite published $zips .zip and $jsons .json files (expected $SMOKE_CASES each)"
fi

flat=$(find "$OUT" -mindepth 2 -print | wc -l)
assert_eq "$flat" 0 "no subfolders or outer Archive"

names_ok=1
for json in "$OUT"/*.json; do
  base=$(basename "$json" .json)
  grep -Eq "\"fixtureId\": *\"$base\"" "$json" || names_ok=0
  grep -Eq "\"fileName\": *\"$base\.zip\"" "$json" || names_ok=0
  [[ -f "$OUT/$base.zip" ]] || names_ok=0
done
assert_eq "$names_ok" 1 "JSON fixtureId/fileName match basenames"

if [[ -f "$OUT/$FROZEN_VALID_STORED_ID.zip" ]] && [[ -f "$OUT/$FROZEN_VALID_STORED_ID.json" ]]; then
  check 0 "stored control matches the frozen cross-platform Fixture ID"
else
  check 1 "stored control must match the frozen cross-platform Fixture ID"
fi
if [[ -f "$OUT/$FROZEN_VALID_EMPTY_ID.zip" ]] && [[ -f "$OUT/$FROZEN_VALID_EMPTY_ID.json" ]]; then
  check 0 "empty control matches the frozen Fixture ID"
else
  check 1 "empty control must match the frozen Fixture ID"
fi

# 3. Unopenable Archive with a still-readable Expectation File: the missing-eocd
#    smoke member cannot be opened by a reference reader, yet its JSON parses
#    standalone — the external-sidecar rationale in practice.
ME_JSON=$(python3 -c 'import glob,json,sys
print(next((p for p in glob.glob(sys.argv[1]+"/*.json") if json.load(open(p))["caseKey"]=="missing-eocd"), ""))' "$OUT" || true)
if [[ -n "$ME_JSON" ]]; then
  if python3 -c 'import sys,zipfile; zipfile.ZipFile(sys.argv[1])' "${ME_JSON%.json}.zip" >/dev/null 2>&1; then
    check 1 "missing-eocd Archive must be unopenable by a reference reader"
  else
    check 0 "missing-eocd Archive is unopenable by a reference reader"
  fi
  if python3 -c 'import json,sys; json.load(open(sys.argv[1]))' "$ME_JSON" >/dev/null 2>&1; then
    check 0 "the Expectation File of an unopenable Archive is still readable standalone"
  else
    check 1 "the Expectation File of an unopenable Archive must be readable standalone"
  fi
else
  check 1 "smoke suite must contain the missing-eocd Case Key"
fi

# 4. Case selection: exactly the named Case Keys.
OUT="$TEST_OUTPUT_DIR/two-cases"
zipper --archive-test-suite malformed --archive-test-cases crc-both-mismatch,missing-eocd --seed 42 --output-path "$OUT"
files=$(find "$OUT" -type f | wc -l)
assert_eq "$files" 4 "case selection published exactly 2 pairs"

# 5. Replay determinism: the same selection into a new directory repeats the
#    Fixture IDs, and a full smoke replay into a fresh directory is byte-identical
#    (Archive bytes and Expectation File bytes both).
OUT2="$TEST_OUTPUT_DIR/two-cases-replay"
zipper --archive-test-suite malformed --archive-test-cases missing-eocd,crc-both-mismatch --seed 42 --output-path "$OUT2"
if diff <(ls "$OUT" | sort) <(ls "$OUT2" | sort) >/dev/null; then
  check 0 "reordered selection repeats identical Fixture IDs"
else
  check 1 "reordered selection must repeat identical Fixture IDs"
fi

SMOKE_REPLAY="$TEST_OUTPUT_DIR/smoke-replay"
zipper --archive-test-suite smoke --seed 42 --output-path "$SMOKE_REPLAY"
if python3 -c 'import os,filecmp,sys
a,b=sys.argv[1:3]
names=set(os.listdir(a))
sys.exit(0 if names==set(os.listdir(b)) and all(filecmp.cmp(os.path.join(a,n),os.path.join(b,n),shallow=False) for n in names) else 1)' \
     "$TEST_OUTPUT_DIR/smoke" "$SMOKE_REPLAY" >/dev/null 2>&1; then
  check 0 "fresh-directory smoke replay is byte-identical"
else
  check 1 "fresh-directory smoke replay must be byte-identical"
fi

# 6. Repeated run into the same directory fails (exit 1) and preserves the pairs.
if zipper --archive-test-suite smoke --output-path "$TEST_OUTPUT_DIR/smoke" >/dev/null 2>&1; then
  check 1 "repeated run into existing directory must fail"
else
  preserved=$(find "$TEST_OUTPUT_DIR/smoke" -type f | wc -l)
  assert_eq "$preserved" $((SMOKE_CASES * 2)) "failed repeated run preserved the first run"
fi

# 7. Closed flag set: a generation flag is rejected even at its default value.
if zipper --archive-test-suite smoke --folders 1 --output-path "$TEST_OUTPUT_DIR/x" >/dev/null 2>&1; then
  check 1 "generation flag alongside --archive-test-suite must fail"
else
  check 0 "generation flag alongside --archive-test-suite rejected"
fi

# 8. --benchmark / --chaos-list mixing is rejected before their early exits.
if zipper --archive-test-suite smoke --benchmark >/dev/null 2>&1; then
  check 1 "--archive-test-suite with --benchmark must fail"
else
  check 0 "--archive-test-suite with --benchmark rejected"
fi

if zipper --archive-test-suite smoke --chaos-list >/dev/null 2>&1; then
  check 1 "--archive-test-suite with --chaos-list must fail"
else
  check 0 "--archive-test-suite with --chaos-list rejected"
fi

# 9. Validation failures: unknown suite, unknown Case Key, missing --output-path.
if zipper --archive-test-suite bogus --output-path "$TEST_OUTPUT_DIR/x" >/dev/null 2>&1; then
  check 1 "unknown suite must fail"
else
  check 0 "unknown suite rejected"
fi

if zipper --archive-test-suite smoke --archive-test-cases no-such-case --output-path "$TEST_OUTPUT_DIR/x" >/dev/null 2>&1; then
  check 1 "unknown Case Key must fail"
else
  check 0 "unknown Case Key rejected"
fi

if zipper --archive-test-suite smoke >/dev/null 2>&1; then
  check 1 "missing --output-path must fail"
else
  check 0 "missing --output-path rejected"
fi

# 9.1. Negative seed validation: reject before output generation with exact error.
NEGATIVE_SEED_OUT="$TEST_OUTPUT_DIR/negative-seed"
NEGATIVE_SEED_ERR="$TEST_OUTPUT_DIR/negative-seed.stderr"
if zipper --archive-test-suite smoke --seed -1 --output-path "$NEGATIVE_SEED_OUT" >/dev/null 2>"$NEGATIVE_SEED_ERR"; then
  check 1 "negative --seed must fail"
else
  if [[ -e "$NEGATIVE_SEED_OUT" ]]; then
    check 1 "negative --seed must not create output"
  else
    check 0 "negative --seed created no output"
  fi
  if grep -Fxq "Error: --seed must be a non-negative integer." "$NEGATIVE_SEED_ERR"; then
    check 0 "negative --seed rejected with exact error"
  else
    check 1 "negative --seed must report exact error"
  fi
fi

# 10. Independent verifier: the published pairs pass cross-implementation
#     verification (schema, identity, mutation audit, reader operations; ticket
#     #845). The non-opt-in catalogue must publish exactly one pair per unique
#     Case Key and verify every pair — unsafe policy fixtures are never extracted.
if python3 tests/archive-tests/verify-fixtures.py "$TEST_OUTPUT_DIR/smoke" \
     --report "$TEST_OUTPUT_DIR/smoke-verification.json" >/dev/null 2>&1; then
  check 0 "independent verifier passed the smoke pairs"
else
  check 1 "independent verifier must pass the smoke pairs"
fi

if python3 tests/archive-tests/verify-fixtures.py "$TEST_OUTPUT_DIR/two-cases" \
     --report "$TEST_OUTPUT_DIR/two-cases-verification.json" >/dev/null 2>&1; then
  check 0 "independent verifier passed the malformed selection"
else
  check 1 "independent verifier must pass the malformed selection"
fi

# Encoding suite (tickets #887/#1283): three legacy-codec 0x5C trail-byte
# controls plus local/central codec divergence, verified by named-codec oracles.
ENCODING_OUT="$TEST_OUTPUT_DIR/encoding"
zipper --archive-test-suite encoding --seed 42 --output-path "$ENCODING_OUT"
encoding_zips=$(find "$ENCODING_OUT" -maxdepth 1 -name '*.zip' | wc -l)
encoding_jsons=$(find "$ENCODING_OUT" -maxdepth 1 -name '*.json' | wc -l)
assert_eq "$encoding_zips" 4 "encoding suite published 4 archives"
assert_eq "$encoding_jsons" 4 "encoding suite published 4 sidecars"
if python3 tests/archive-tests/verify-fixtures.py "$ENCODING_OUT" \
     --report "$TEST_OUTPUT_DIR/encoding-verification.json" >/dev/null 2>&1; then
  check 0 "encoding suite fixtures verified by the named-codec consumers"
else
  check 1 "encoding suite fixtures must verify (CP932/Big5/GBK and CP932/UTF-8)"
fi

archive_phase() {
  local name="$1"
  shift
  if [[ -n "${ZIPPER_EVIDENCE:-}" ]]; then
    python3 tests/time_suite.py "archive/$name" phase "$@"
  else
    "$@"
  fi
}

ALL_OUT="$TEST_OUTPUT_DIR/all"
if [[ -n "${ZIPPER_EVIDENCE:-}" && -n "${_ZIPPER_BIN:-}" ]]; then
  archive_phase generate "$_ZIPPER_BIN" --archive-test-suite all --seed 42 --output-path "$ALL_OUT"
else
  zipper --archive-test-suite all --seed 42 --output-path "$ALL_OUT"
fi
all_files=$(find "$ALL_OUT" -type f | wc -l)
all_zips=$(find "$ALL_OUT" -maxdepth 1 -name '*.zip' | wc -l)
all_jsons=$(find "$ALL_OUT" -maxdepth 1 -name '*.json' | wc -l)
distinct=$(python3 -c 'import glob,json,sys
print(len({json.load(open(p))["caseKey"] for p in glob.glob(sys.argv[1]+"/*.json")}))' "$ALL_OUT" || true)
distinct=${distinct:-0}
assert_eq "$distinct" "$ALL_CASES" "all suite published the frozen $ALL_CASES unique Case Keys (found $distinct)"
if [[ "$all_files" -eq $((distinct * 2)) ]] && [[ "$all_zips" -eq "$distinct" ]] && [[ "$all_jsons" -eq "$distinct" ]]; then
  check 0 "all suite published exactly one pair per unique Case Key"
else
  check 1 "all suite pair counts mismatch: $all_files files, $all_zips zips, $all_jsons jsons, $distinct Case Keys"
fi

if archive_phase fixtures python3 tests/archive-tests/verify-fixtures.py "$ALL_OUT" \
     --report "$TEST_OUTPUT_DIR/all-verification.json" >/dev/null 2>&1; then
  check 0 "independent verifier passed the non-opt-in catalogue"
else
  check 1 "independent verifier must pass the non-opt-in catalogue"
fi

# 10.1. Cancellation (REQ-215/REQ-219): cancel the longest suite only after
#     its first owned atc-*.zip appears in an atc-staging-<GUID> sibling.
#     Non-interactive Bash otherwise starts background jobs with SIGINT ignored;
#     brief job control restores normal signal disposition. Bash signals its
#     process group directly; Windows delegates Ctrl+C through a PowerShell worker.
#     The requested destination is published
#     by one final rename, so cancellation must leave no fixture files there and
#     no owned staging directory behind.
CANCEL_OUT="$TEST_OUTPUT_DIR/cancellation"
CANCEL_PID=""
CANCEL_POLL_INTERVAL=0.01
CANCEL_STAGING_TIMEOUT_SECONDS=30
CANCEL_EXIT_TIMEOUT_SECONDS=30
CANCEL_CLEANUP_TIMEOUT_SECONDS=10

cleanup_cancel_process() {
  if [[ -n "$CANCEL_PID" ]]; then
    local cancel_pid="$CANCEL_PID"
    local cleanup_deadline=$((SECONDS + CANCEL_CLEANUP_TIMEOUT_SECONDS))
    if ! kill -TERM -- "-$CANCEL_PID" 2>/dev/null; then
      kill -TERM "$CANCEL_PID" 2>/dev/null || true
    fi
    while kill -0 "$cancel_pid" 2>/dev/null && [[ "$SECONDS" -lt "$cleanup_deadline" ]]; do
      sleep "$CANCEL_POLL_INTERVAL"
    done
    if kill -0 -- "-$cancel_pid" 2>/dev/null; then
      kill -KILL -- "-$cancel_pid" 2>/dev/null || true
    elif kill -0 "$cancel_pid" 2>/dev/null; then
      kill -KILL "$cancel_pid" 2>/dev/null || true
    fi
    wait "$cancel_pid" 2>/dev/null || true
    CANCEL_PID=""
  fi
}
trap cleanup_cancel_process EXIT
trap 'cleanup_cancel_process; exit 130' INT
trap 'cleanup_cancel_process; exit 143' TERM

set -m
if [[ -n "${_ZIPPER_BIN:-}" ]] && [[ -x "${_ZIPPER_BIN}" ]]; then
  "${_ZIPPER_BIN}" --archive-test-suite all --seed 42 --output-path "$CANCEL_OUT" >/dev/null 2>&1 &
else
  dotnet run -c Release --project "${ZIPPER_PROJECT:-src/Zipper.csproj}" -- --archive-test-suite all --seed 42 --output-path "$CANCEL_OUT" >/dev/null 2>&1 &
fi
CANCEL_PID=$!
set +m

CANCEL_SIGNAL_SENT=0
CANCEL_STAGING_DEADLINE=$((SECONDS + CANCEL_STAGING_TIMEOUT_SECONDS))
while kill -0 "$CANCEL_PID" 2>/dev/null; do
  if compgen -G "$TEST_OUTPUT_DIR/atc-staging-*/atc-*.zip" >/dev/null; then
    if kill -INT -- "-$CANCEL_PID" 2>/dev/null; then
      CANCEL_SIGNAL_SENT=1
    elif kill -INT "$CANCEL_PID" 2>/dev/null; then
      CANCEL_SIGNAL_SENT=1
    fi
    break
  fi
  if [[ "$SECONDS" -ge "$CANCEL_STAGING_DEADLINE" ]]; then
    check 1 "cancellation staging evidence did not appear within ${CANCEL_STAGING_TIMEOUT_SECONDS}s"
    break
  fi
  sleep "$CANCEL_POLL_INTERVAL"
done

CANCEL_EXIT_DEADLINE=$((SECONDS + CANCEL_EXIT_TIMEOUT_SECONDS))
while kill -0 "$CANCEL_PID" 2>/dev/null; do
  if [[ "$SECONDS" -ge "$CANCEL_EXIT_DEADLINE" ]]; then
    check 1 "cancellation run did not exit within ${CANCEL_EXIT_TIMEOUT_SECONDS}s; forcing termination"
    if ! kill -KILL -- "-$CANCEL_PID" 2>/dev/null; then
      kill -KILL "$CANCEL_PID" 2>/dev/null || true
    fi
    break
  fi
  sleep "$CANCEL_POLL_INTERVAL"
done

CANCEL_EXIT_CODE=0
wait "$CANCEL_PID" || CANCEL_EXIT_CODE=$?
CANCEL_PID=""
trap - EXIT INT TERM

if [[ "$CANCEL_EXIT_CODE" -eq 0 ]]; then
  CANCEL_SIGNAL_SENT=0
fi

CANCEL_ZIPS=0
CANCEL_JSONS=0
if [[ -d "$CANCEL_OUT" ]]; then
  CANCEL_ZIPS=$(find "$CANCEL_OUT" -maxdepth 1 -type f -name 'atc-*.zip' | wc -l)
  CANCEL_JSONS=$(find "$CANCEL_OUT" -maxdepth 1 -type f -name 'atc-*.json' | wc -l)
fi
CANCEL_STAGING=$(find "$TEST_OUTPUT_DIR" -maxdepth 1 -type d -name 'atc-staging-*' | wc -l)

if [[ "$CANCEL_SIGNAL_SENT" -eq 1 ]]; then
  assert_eq "$CANCEL_EXIT_CODE" 130 "cancellation race signal-won run exited 130"
  if [[ "$CANCEL_ZIPS" -eq 0 ]] && [[ "$CANCEL_JSONS" -eq 0 ]]; then
    check 0 "cancellation race signal-won run published no Archive or Expectation File"
  else
    check 1 "cancellation race signal-won run published $CANCEL_ZIPS Archives and $CANCEL_JSONS Expectation Files (expected zero each)"
  fi
else
  assert_eq "$CANCEL_EXIT_CODE" 0 "cancellation race finished-first run exited 0"
  if [[ "$CANCEL_ZIPS" -eq "$ALL_CASES" ]] && [[ "$CANCEL_JSONS" -eq "$ALL_CASES" ]]; then
    check 0 "cancellation race finished-first run published all $ALL_CASES pairs"
  else
    check 1 "cancellation race finished-first run published $CANCEL_ZIPS Archives and $CANCEL_JSONS Expectation Files (expected $ALL_CASES each)"
  fi
fi
assert_eq "$CANCEL_STAGING" 0 "cancellation left no owned staging directory"

# 11. Tamper detection: one flipped Archive byte must fail verification.
TAMPER="$TEST_OUTPUT_DIR/tamper"
mkdir -p "$TAMPER"
cp "$TEST_OUTPUT_DIR"/smoke/* "$TAMPER/" || check 1 "tamper preparation copy failed"
FIRST_ZIP=$(find "$TAMPER" -name '*.zip' | sort | head -n 1)
if [[ -n "$FIRST_ZIP" ]] && python3 tests/archive-tests/flip-last-byte.py "$FIRST_ZIP"; then
  if python3 tests/archive-tests/verify-fixtures.py "$TAMPER" \
       --report "$TEST_OUTPUT_DIR/tamper-verification.json" >/dev/null 2>&1; then
    check 1 "tampered Archive byte must fail verification"
  else
    check 0 "tampered Archive byte rejected by the verifier"
  fi
else
  check 1 "tamper preparation failed"
fi

# 12. Verifier self-test module (tamper reasons, sleeper deadline, prerequisites).
if python3 tests/archive-tests/test_verify_fixtures.py >/dev/null 2>&1; then
  check 0 "verifier self-test module passed"
else
  check 1 "verifier self-test module must pass"
fi

# 13. Run the 7-Zip actions declared by each Expectation File. Malformed
#     Archives are tested with `t`, never extracted as a whole. Missing optional
#     readers are reported as skips, not failures.
SEVEN_ZIP=""
if command -v 7zz >/dev/null 2>&1; then
  SEVEN_ZIP="7zz"
elif command -v 7z >/dev/null 2>&1; then
  SEVEN_ZIP="7z"
fi
SEVEN_ZIP_REPORT="$TEST_OUTPUT_DIR/all-7zip-verification.json"
if [[ -z "$SEVEN_ZIP" ]]; then
  echo "[ SKIP ] 7zip: neither 7zz nor 7z is installed"
  if [[ -n "${ZIPPER_EVIDENCE:-}" ]]; then echo unavailable > "$ZIPPER_EVIDENCE.7zip"; fi
else
  SEVEN_VERSION=$("$SEVEN_ZIP" 2>&1 | grep -m1 '7-Zip' || true)
  if [[ -z "$SEVEN_VERSION" ]]; then
    check 1 "7-Zip adapter must report its version"
  else
    check 0 "7-Zip full-codec adapter present: $SEVEN_VERSION"
  fi
  if python3 tests/archive-tests/test_verify_7zip_adapter.py; then
    check 0 "7-Zip adapter self-test passed"
  else
    check 1 "7-Zip adapter self-test must pass"
  fi
  if archive_phase 7zip python3 tests/archive-tests/verify-7zip-adapter.py "$ALL_OUT" "$SEVEN_ZIP" \
       --report "$SEVEN_ZIP_REPORT"; then
    check 0 "7-Zip verified all declared adapter checks"
    if [[ -n "${ZIPPER_EVIDENCE:-}" ]]; then echo checked > "$ZIPPER_EVIDENCE.7zip"; fi
  else
    check 1 "7-Zip must satisfy every declared adapter check"
  fi
fi

# 13.1. N-reader differential matrix: Python zipfile plus each available CLI
#       Reader Adapter Profile; per-fixture agreement (and accepted splits) is printed.
MATRIX_TEST_LOG="$TEST_OUTPUT_DIR/reader-matrix-contract-tests.log"
if python3 tests/archive-tests/test_verify_reader_matrix.py >"$MATRIX_TEST_LOG" 2>&1; then
  check 0 "reader matrix contract tests passed"
else
  cat "$MATRIX_TEST_LOG" >&2
  check 1 "reader matrix contract tests must pass"
fi
mkdir -p "$TEST_OUTPUT_DIR/dotnet-reference"
DOTNET_REPORT_DIR="$(cd "$TEST_OUTPUT_DIR/dotnet-reference" && pwd)"
DOTNET_REPORT_LOG="$TEST_OUTPUT_DIR/dotnet-reference-tests.log"
# The reference harness regenerates the same fixtures, so it must be built with
# the same version as the CLI that produced the catalogue; a differing
# generatorVersion changes the Expectation File bytes and fails the hash check.
DOTNET_BUILD_FLAGS=""
if [[ "${ZIPPER_RELEASE_HARNESS:-}" == 1 ]]; then
  DOTNET_BUILD_FLAGS="-c Release --no-build"
fi
DOTNET_VERSION_FLAG=""
if [[ -n "${BUILD_VERSION:-}" ]]; then
  DOTNET_VERSION_FLAG="-p:Version=${BUILD_VERSION}"
fi
# shellcheck disable=SC2086  # deliberate word-splitting: an empty flag must expand to zero arguments.
if ZIPPER_ATC_DOTNET_REPORT_DIR="$DOTNET_REPORT_DIR" \
     archive_phase dotnet dotnet test src/Zipper.Tests/Zipper.Tests.csproj \
       --filter 'FullyQualifiedName~ArchiveReferenceReaderTests.ReadOperations_AllCases_OutcomesMatchExpectationFile' \
       $DOTNET_BUILD_FLAGS $DOTNET_VERSION_FLAG \
       --nologo >"$DOTNET_REPORT_LOG" 2>&1; then
  check 0 ".NET reference Reader Adapter Profile produced per-fixture outcomes"
else
  cat "$DOTNET_REPORT_LOG" >&2
  check 1 ".NET reference Reader Adapter Profile must produce per-fixture outcomes"
fi
MATRIX_ARGS=()
if [[ -f "$SEVEN_ZIP_REPORT" ]]; then
  MATRIX_ARGS+=(--seven-zip-report "$SEVEN_ZIP_REPORT")
fi
MATRIX_ARGS+=(--dotnet-report-dir "$DOTNET_REPORT_DIR")
if archive_phase matrix python3 tests/archive-tests/verify-reader-matrix.py "$ALL_OUT" \
     "$TEST_OUTPUT_DIR/all-verification.json" \
     --report "$TEST_OUTPUT_DIR/all-reader-agreement.json" "${MATRIX_ARGS[@]}"; then
  check 0 "reader matrix passed and reported per-fixture agreement"
else
  check 1 "reader matrix must pass and report per-fixture agreement"
fi

# 14. Offline verification (ticket #932): with an empty npm cache and an
#     unreachable registry, the full catalogue still verifies — proving
#     verification downloads nothing. The pinned CLI runs via node directly,
#     so these settings cannot affect it; they only turn any attempted
#     download into a loud failure.
OFFLINE_CACHE="$TEST_OUTPUT_DIR/npm-cache-empty"
rm -rf "$OFFLINE_CACHE"
mkdir -p "$OFFLINE_CACHE"
if npm_config_cache="$OFFLINE_CACHE" npm_config_registry=http://127.0.0.1:9/ python3 tests/archive-tests/verify-fixtures.py "$ALL_OUT" \
     --report "$TEST_OUTPUT_DIR/all-offline-verification.json" >/dev/null 2>&1; then
  check 0 "offline verification passed the non-opt-in catalogue without downloads"
else
  check 1 "offline verification must pass the non-opt-in catalogue without downloads"
fi

# 15. AES-256 ZIP interoperability fixtures (#1472): unit test + independent verifier.
AES_INTEROP_DIR="$TEST_OUTPUT_DIR/aes-interop"
rm -rf "$AES_INTEROP_DIR"
mkdir -p "$AES_INTEROP_DIR"
AES_INTEROP_DIR="$(cd "$AES_INTEROP_DIR" && pwd)"
if python3 tests/archive-tests/test_verify_aes_fixtures.py >"$TEST_OUTPUT_DIR/aes-interop-selftest.log" 2>&1; then
  check 0 "AES interoperability verifier self-test passed"
else
  cat "$TEST_OUTPUT_DIR/aes-interop-selftest.log" >&2
  check 1 "AES interoperability verifier self-test must pass"
fi
# shellcheck disable=SC2086  # deliberate word-splitting: an empty flag must expand to zero arguments.
if ZIPPER_AES_INTEROP_DIR="$AES_INTEROP_DIR" \
     archive_phase aes dotnet test src/Zipper.Tests/Zipper.Tests.csproj \
       --filter 'FullyQualifiedName~AesZipInteroperabilityFixturesTests.VerifyWithCapableReader_ExactPassword_VerifiesAllEntriesAndHashes' \
       $DOTNET_BUILD_FLAGS $DOTNET_VERSION_FLAG \
       --nologo >"$TEST_OUTPUT_DIR/aes-interop-dotnet.log" 2>&1; then
  check 0 "AES interoperability fixtures generated and verified in .NET"
else
  cat "$TEST_OUTPUT_DIR/aes-interop-dotnet.log" >&2
  check 1 "AES interoperability fixtures must generate and verify in .NET"
fi
AES_VERIFY_ARGS=(--passwords-json "$AES_INTEROP_DIR/passwords.json" --report "$TEST_OUTPUT_DIR/aes-interop-verification.json")
if [[ -n "$SEVEN_ZIP" ]]; then
  AES_VERIFY_ARGS+=(--seven-zip "$SEVEN_ZIP" --require-7zip)
fi
if python3 tests/archive-tests/verify-aes-fixtures.py "$AES_INTEROP_DIR" "${AES_VERIFY_ARGS[@]}"; then
  check 0 "independent AES interoperability verifier passed"
else
  check 1 "independent AES interoperability verifier must pass"
fi

if [[ "$failures" -ne 0 ]]; then
  echo -e "\e[41m[ ERROR ]\e[0m Archive Test E2E failed with $failures errors." >&2
  exit 1
fi

echo -e "\e[42m[ SUCCESS ]\e[0m Archive Test E2E passed."
exit 0
