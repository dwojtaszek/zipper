#!/bin/bash

# Exit immediately if a command exits with a non-zero status, use unset variable as error, and fail on pipe failures.
set -euo pipefail

# shellcheck source=./_zipper-cli.sh
source "$(dirname "$0")/_zipper-cli.sh"

# --- Test Configuration ---

TEST_OUTPUT_DIR="./results/production-sets"
PROJECT="src/Zipper.csproj"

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

# --- Test Setup ---

print_info "Running Production Sets E2E Test"

# Clean up previous test results
rm -rf "$TEST_OUTPUT_DIR"
mkdir -p "$TEST_OUTPUT_DIR"

# --- Test Case 1: Basic Production Set ---

print_info "Test Case 1: Basic production set generation"

zipper \
  --production-set \
  --count 10 \
  --output-path "$TEST_OUTPUT_DIR/test1" \
  --bates-prefix "PROD" \
  --volume-size 3

# Find production dir
prod_dir=$(find "$TEST_OUTPUT_DIR/test1" -type d -name "PRODUCTION_*" -print -quit)

if [[ -z "$prod_dir" ]]; then
  print_error "Test 1: No production directory found."
fi

# Verify structure
if [[ ! -d "$prod_dir/DATA" ]]; then print_error "Missing DATA dir"; fi
if [[ ! -d "$prod_dir/NATIVES" ]]; then print_error "Missing NATIVES dir"; fi
if [[ ! -d "$prod_dir/IMAGES" ]]; then print_error "Missing IMAGES dir"; fi
if [[ ! -d "$prod_dir/TEXT" ]]; then print_error "Missing TEXT dir"; fi

# Verify load files exist
if [[ ! -f "$prod_dir/DATA/loadfile.dat" ]]; then print_error "Missing DAT load file"; fi
if [[ ! -f "$prod_dir/DATA/loadfile.opt" ]]; then print_error "Missing OPT load file"; fi
if [[ ! -f "$prod_dir/_manifest.json" ]]; then print_error "Missing manifest JSON"; fi
if [[ ! -f "$prod_dir/_validation_report.json" ]]; then print_error "Missing validation report"; fi

# Verify volumes (10 docs / 3 = 4 volumes)
vol1=$(find "$prod_dir/NATIVES" -name "VOL001" -print -quit)
vol4=$(find "$prod_dir/NATIVES" -name "VOL004" -print -quit)
if [[ -z "$vol1" ]]; then print_error "Missing VOL001"; fi
if [[ -z "$vol4" ]]; then print_error "Missing VOL004"; fi

# Verify DAT contents
if ! grep -q "PROD00000001" "$prod_dir/DATA/loadfile.dat"; then
  print_error "Bates start not found in DAT"
fi

# Production Metadata limits
MAX_BATES_PREFIX_BYTES=200
MAX_PRODUCTION_ID_BYTES=250

# Verify manifest metadata block (Azure-safe contract, REQ-225)
python3 - "$prod_dir" <<'PY'
import json
import pathlib
import sys

root = pathlib.Path(sys.argv[1])
metadata = json.loads((root / "_manifest.json").read_text()).get("metadata")
validation = json.loads((root / "_validation_report.json").read_text())
if validation.get("status") != "passed" or validation.get("errorCount") != 0:
    raise SystemExit("Production Set validation report did not pass")
if validation["checks"].get("production.dat-opt") != "checked":
    raise SystemExit("Production Set DAT/OPT check did not run")
if validation["aggregateCounts"].get("datParents") != {"expected": 10, "observed": 10}:
    raise SystemExit("Production Set DAT parent counts differ from the request")
if not isinstance(metadata, dict):
    raise SystemExit("manifest metadata block missing or not an object")
for key in ("production_id", "bates_number_start", "bates_number_end", "volume_count"):
    if key not in metadata:
        raise SystemExit(f"manifest metadata missing key: {key}")
total = 0
for key, value in metadata.items():
    if not isinstance(value, str):
        raise SystemExit(f"metadata value for '{key}' must be a string")
    total += len(key.encode()) + len(value.encode())
    if any(c > "\x7f" for c in key):
        raise SystemExit(f"metadata key '{key}' contains a non-ASCII character")
    if any(c != "\t" and not (0x20 <= ord(c) <= 0x7e) for c in value):
        raise SystemExit(f"metadata value for '{key}' contains a character outside tab or 0x20-0x7E")
if total > 8192:
    raise SystemExit(f"metadata block exceeds 8,192 bytes: {total}")
PY

print_success "Test Case 1: Basic production set passed"


# --- Test Case 1a: --bates-prefix maximum length ---

print_info "Test Case 1a: --bates-prefix over ${MAX_BATES_PREFIX_BYTES} UTF-8 bytes is rejected"

long_bates_prefix=""
for ((i = 0; i <= MAX_BATES_PREFIX_BYTES; i++)); do
  long_bates_prefix="${long_bates_prefix}X"
done
long_bates_prefix_error="$TEST_OUTPUT_DIR/test1a.err"

if zipper \
  --production-set \
  --count 1 \
  --output-path "$TEST_OUTPUT_DIR/test1a" \
  --bates-prefix "$long_bates_prefix" 2> "$long_bates_prefix_error"; then
  print_error "Test 1a: --bates-prefix over ${MAX_BATES_PREFIX_BYTES} UTF-8 bytes succeeded but should have failed."
fi
if ! grep -q "Error: --bates-prefix must not exceed ${MAX_BATES_PREFIX_BYTES} UTF-8 bytes" "$long_bates_prefix_error"; then
  print_error "Test 1a: rejection message does not contain the ${MAX_BATES_PREFIX_BYTES}-UTF-8-byte limit"
fi

print_success "Test Case 1a: --bates-prefix over ${MAX_BATES_PREFIX_BYTES} UTF-8 bytes rejected"


# --- Test Case 1b: --production-id maximum length ---

print_info "Test Case 1b: --production-id over ${MAX_PRODUCTION_ID_BYTES} UTF-8 bytes is rejected"

long_production_id=""
for ((i = 0; i <= MAX_PRODUCTION_ID_BYTES; i++)); do
  long_production_id="${long_production_id}X"
done
long_production_id_error="$TEST_OUTPUT_DIR/test1b.err"

if zipper \
  --production-set \
  --count 1 \
  --output-path "$TEST_OUTPUT_DIR/test1b" \
  --bates-prefix PROD \
  --production-id "$long_production_id" 2> "$long_production_id_error"; then
  print_error "Test 1b: --production-id over ${MAX_PRODUCTION_ID_BYTES} UTF-8 bytes succeeded but should have failed."
fi
if ! grep -q "Error: --production-id must not exceed ${MAX_PRODUCTION_ID_BYTES} UTF-8 bytes" "$long_production_id_error"; then
  print_error "Test 1b: rejection message does not contain the ${MAX_PRODUCTION_ID_BYTES}-UTF-8-byte limit"
fi

print_success "Test Case 1b: --production-id over ${MAX_PRODUCTION_ID_BYTES} UTF-8 bytes rejected"


# --- Test Case 1c: --production-id must be a single safe path segment ---

print_info "Test Case 1c: --production-id rejects path separators, dot segments, and empty values"

# Each value is a Production ID that must be rejected before any output is written.
unsafe_production_ids=(
  "../escape"
  "nested/id"
  "..\\escape"
  "id with:colon"
  "id/../.."
  "."
  ".."
  ".. "
  "PROD "
  "PROD."
  "CON"
  "nul"
  "COM1"
  "AUX"
  "CON.txt"
)

for unsafe_id in "${unsafe_production_ids[@]}"; do
  unsafe_error="$TEST_OUTPUT_DIR/test1c.err"
  rm -f "$unsafe_error"
  if zipper \
    --production-set \
    --count 1 \
    --output-path "$TEST_OUTPUT_DIR/test1c" \
    --bates-prefix PROD \
    --production-id "$unsafe_id" 2> "$unsafe_error"; then
    print_error "Test 1c: --production-id '$unsafe_id' succeeded but should have failed."
  fi
  if ! grep -q "Error: --production-id must be a Safe Path Segment" "$unsafe_error"; then
    print_error "Test 1c: --production-id '$unsafe_id' did not report the Safe Path Segment error."
    cat "$unsafe_error"
  fi
  if [ -e "$TEST_OUTPUT_DIR/test1c" ]; then
    print_error "Test 1c: --production-id '$unsafe_id' created output under --output-path despite failing validation."
  fi
done

empty_error="$TEST_OUTPUT_DIR/test1c-empty.err"
if zipper \
  --production-set \
  --count 1 \
  --output-path "$TEST_OUTPUT_DIR/test1c-empty" \
  --bates-prefix PROD \
  --production-id "" 2> "$empty_error"; then
  print_error "Test 1c: --production-id with an empty value succeeded but should have failed."
fi
if ! grep -q "Error: --production-id cannot be empty" "$empty_error"; then
  print_error "Test 1c: empty --production-id did not report the empty-value error."
  cat "$empty_error"
fi

no_set_error="$TEST_OUTPUT_DIR/test1c-noset.err"
if zipper \
  --count 1 \
  --output-path "$TEST_OUTPUT_DIR/test1c-noset" \
  --bates-prefix PROD \
  --type pdf \
  --production-id PROD_001 2> "$no_set_error"; then
  print_error "Test 1c: --production-id without --production-set succeeded but should have failed."
fi
if ! grep -q "Error: --production-id requires --production-set" "$no_set_error"; then
  print_error "Test 1c: --production-id without --production-set did not report the requires error."
  cat "$no_set_error"
fi

print_success "Test Case 1c: --production-id rejects unsafe path segments, dot segments, and empty values"

# --- Test Case 1d: Rolling flags require --production-set ---

print_info "Test Case 1d: Rolling flags require --production-set"

rolling_count_no_set_error="$TEST_OUTPUT_DIR/test1d-rolling-count.err"
if zipper \
  --count 1 \
  --output-path "$TEST_OUTPUT_DIR/test1d-rolling-count" \
  --type pdf \
  --rolling-count 2 2> "$rolling_count_no_set_error"; then
  print_error "Test 1d: --rolling-count without --production-set succeeded but should have failed."
fi
if ! grep -q "Error: --rolling-count requires --production-set" "$rolling_count_no_set_error"; then
  print_error "Test 1d: --rolling-count without --production-set did not report the requires error."
  cat "$rolling_count_no_set_error"
fi

rolling_mode_no_set_error="$TEST_OUTPUT_DIR/test1d-rolling-mode.err"
if zipper \
  --count 1 \
  --output-path "$TEST_OUTPUT_DIR/test1d-rolling-mode" \
  --type pdf \
  --rolling-bates-mode restart 2> "$rolling_mode_no_set_error"; then
  print_error "Test 1d: --rolling-bates-mode without --production-set succeeded but should have failed."
fi
if ! grep -q "Error: --rolling-bates-mode requires --production-set" "$rolling_mode_no_set_error"; then
  print_error "Test 1d: --rolling-bates-mode without --production-set did not report the requires error."
  cat "$rolling_mode_no_set_error"
fi

print_success "Test Case 1d: Rolling flags require --production-set"

# --- Test Case 2: Production ZIP ---

print_info "Test Case 2: Production set with --production-zip"

zipper \
  --production-set \
  --production-zip \
  --count 5 \
  --output-path "$TEST_OUTPUT_DIR/test2" \
  --bates-prefix "ZIP"

zip_file=$(find "$TEST_OUTPUT_DIR/test2" -name "*.zip" -print -quit)

if [[ -z "$zip_file" ]]; then
  print_error "Test 2: No ZIP archive generated."
fi

if ! unzip -t -q "$zip_file"; then
  print_error "Test 2: ZIP archive integrity test failed (unzip -t)."
fi

# Make sure manifest exists and matches
prod_dir=$(find "$TEST_OUTPUT_DIR/test2" -type d -name "PRODUCTION_*" -print -quit)
if [[ ! -f "$prod_dir/_manifest.json" ]]; then print_error "Missing manifest JSON"; fi

print_success "Test Case 2: Production ZIP passed"

# --- Test Case 3: Production Set Line Ending and manifest counts ---

print_info "Test Case 3: Production set LF line endings and Attachment counts"

zipper \
  --production-set \
  --type eml \
  --count 5 \
  --output-path "$TEST_OUTPUT_DIR/test3" \
  --bates-prefix "FAM" \
  --attachment-rate 100 \
  --with-families \
  --seed 42 \
  --eol LF

prod_dir=$(find "$TEST_OUTPUT_DIR/test3" -type d -name "PRODUCTION_*" -print -quit)
if [[ -z "$prod_dir" ]]; then
  print_error "Test 3: No production directory found."
fi

python3 - "$prod_dir" <<'PY'
import json
import pathlib
import sys

root = pathlib.Path(sys.argv[1])
for rel in ("DATA/loadfile.dat", "DATA/loadfile.opt"):
    data = (root / rel).read_bytes()
    if b"\r" in data:
        raise SystemExit(f"{rel} contains CR bytes despite --eol LF")

for rel in ("DATA/loadfile_properties.json", "DATA/loadfile.opt_properties.json"):
    doc = json.loads((root / rel).read_text())
    if doc["properties"]["lineEnding"] != "LF":
        raise SystemExit(f"{rel} did not report LF line ending")

manifest = json.loads((root / "_manifest.json").read_text())
actual_natives = len(list((root / "NATIVES").glob("*/*")))
if manifest["nativeFileCount"] != actual_natives:
    raise SystemExit(f"nativeFileCount {manifest['nativeFileCount']} != actual {actual_natives}")
if manifest["parentNativeFileCount"] != 5:
    raise SystemExit("parentNativeFileCount should be 5")
if manifest["attachmentNativeFileCount"] <= 0:
    raise SystemExit("attachmentNativeFileCount should be positive")
if manifest["nativeFileCount"] != manifest["parentNativeFileCount"] + manifest["attachmentNativeFileCount"]:
    raise SystemExit("manifest Native File counts do not add up")
PY

print_success "Test Case 3: Production Set LF line endings and Attachment counts passed"

# --- Test Case 4: Rolling Production Sets - Continuous Mode ---

print_info "Test Case 4: Rolling production sets continuous mode"

zipper \
  --production-set \
  --count 5 \
  --output-path "$TEST_OUTPUT_DIR/test4" \
  --bates-prefix "CONT" \
  --bates-start 10 \
  --production-id "CONT_001" \
  --rolling-count 3 \
  --rolling-bates-mode continuous

# Verify folders CONT_001, CONT_002, CONT_003 exist
if [[ ! -d "$TEST_OUTPUT_DIR/test4/CONT_001" ]]; then print_error "Missing CONT_001 folder"; fi
if [[ ! -d "$TEST_OUTPUT_DIR/test4/CONT_002" ]]; then print_error "Missing CONT_002 folder"; fi
if [[ ! -d "$TEST_OUTPUT_DIR/test4/CONT_003" ]]; then print_error "Missing CONT_003 folder"; fi

# Verify bates ranges:
# CONT_001 should start at CONT00000010 and end at CONT00000014
# CONT_002 should start at CONT00000015 and end at CONT00000019
# CONT_003 should start at CONT00000020 and end at CONT00000024
python3 - "$TEST_OUTPUT_DIR/test4" <<'PY'
import json
import pathlib
import sys

root = pathlib.Path(sys.argv[1])
m1 = json.loads((root / "CONT_001" / "_manifest.json").read_text())
m2 = json.loads((root / "CONT_002" / "_manifest.json").read_text())
m3 = json.loads((root / "CONT_003" / "_manifest.json").read_text())

if m1["productionId"] != "CONT_001": raise SystemExit("m1 prod ID invalid")
if m2["productionId"] != "CONT_002": raise SystemExit("m2 prod ID invalid")
if m3["productionId"] != "CONT_003": raise SystemExit("m3 prod ID invalid")

if m1["rollingSequenceNumber"] != 1: raise SystemExit("m1 rolling seq invalid")
if m2["rollingSequenceNumber"] != 2: raise SystemExit("m2 rolling seq invalid")
if m3["rollingSequenceNumber"] != 3: raise SystemExit("m3 rolling seq invalid")

if m1["batesNumberStart"] != "CONT00000010": raise SystemExit(f"m1 start: {m1['batesNumberStart']}")
if m1["batesNumberEnd"] != "CONT00000014": raise SystemExit("m1 end invalid")
if m2["batesNumberStart"] != "CONT00000015": raise SystemExit("m2 start invalid")
if m2["batesNumberEnd"] != "CONT00000019": raise SystemExit("m2 end invalid")
if m3["batesNumberStart"] != "CONT00000020": raise SystemExit("m3 start invalid")
if m3["batesNumberEnd"] != "CONT00000024": raise SystemExit("m3 end invalid")

if m1["batesRangeMode"] != "continuous": raise SystemExit("m1 mode invalid")

# Check DAT, OPT, and Native files for CONT_001, CONT_002, CONT_003
sets = [
    ("CONT_001", 10, 14),
    ("CONT_002", 15, 19),
    ("CONT_003", 20, 24),
]
for folder, start_num, _ in sets:
    dat_path = root / folder / "DATA" / "loadfile.dat"
    opt_path = root / folder / "DATA" / "loadfile.opt"
    if not dat_path.exists(): raise SystemExit(f"Missing DAT in {folder}")
    if not opt_path.exists(): raise SystemExit(f"Missing OPT in {folder}")

    dat_lines = [l for l in dat_path.read_text(encoding="utf-8-sig").splitlines() if l]
    opt_lines = [l for l in opt_path.read_text(encoding="utf-8-sig").splitlines() if l]

    if len(dat_lines) != 6: raise SystemExit(f"Expected 6 DAT lines in {folder}, got {len(dat_lines)}")
    if len(opt_lines) != 5: raise SystemExit(f"Expected 5 OPT lines in {folder}, got {len(opt_lines)}")

    headers = [h.strip('\xfe') for h in dat_lines[0].split('\x14')]
    docid_idx = headers.index("DOCID")
    bates_idx = headers.index("BATES_NUMBER")
    native_idx = headers.index("NATIVE_PATH")

    for i in range(5):
        expected_bates = f"CONT{start_num + i:08d}"
        fields = [f.strip('\xfe') for f in dat_lines[i + 1].split('\x14')]
        if fields[docid_idx] != expected_bates: raise SystemExit(f"DOCID mismatch in {folder}: {fields[docid_idx]} != {expected_bates}")
        if fields[bates_idx] != expected_bates: raise SystemExit(f"BATES mismatch in {folder}: {fields[bates_idx]} != {expected_bates}")

        opt_fields = opt_lines[i].split(',')
        if opt_fields[0] != expected_bates: raise SystemExit(f"OPT Bates mismatch in {folder}: {opt_fields[0]} != {expected_bates}")

        # Check native file exists on disk and matches Bates number
        native_rel = fields[native_idx].replace('\\', '/')
        native_file = root / folder / native_rel
        if not native_file.exists(): raise SystemExit(f"Missing native file on disk: {native_file}")
        if native_file.stem != expected_bates: raise SystemExit(f"Native filename does not match Bates in {folder}: {native_file.stem} != {expected_bates}")
PY

print_success "Test Case 4: Rolling production sets continuous mode passed"


# --- Test Case 5: Rolling Production Sets - Restart Mode ---

print_info "Test Case 5: Rolling production sets restart mode"

zipper \
  --production-set \
  --count 5 \
  --output-path "$TEST_OUTPUT_DIR/test5" \
  --bates-prefix "REST" \
  --bates-start 100 \
  --production-id "REST_A" \
  --rolling-count 2 \
  --rolling-bates-mode restart

if [[ ! -d "$TEST_OUTPUT_DIR/test5/REST_A" ]]; then print_error "Missing REST_A folder"; fi
if [[ ! -d "$TEST_OUTPUT_DIR/test5/REST_A_2" ]]; then print_error "Missing REST_A_2 folder"; fi

python3 - "$TEST_OUTPUT_DIR/test5" <<'PY'
import json
import pathlib
import sys

root = pathlib.Path(sys.argv[1])
m1 = json.loads((root / "REST_A" / "_manifest.json").read_text())
m2 = json.loads((root / "REST_A_2" / "_manifest.json").read_text())

if m1["batesNumberStart"] != "REST00000100" or m1["batesNumberEnd"] != "REST00000104":
    raise SystemExit("m1 range invalid in restart mode")
if m2["batesNumberStart"] != "REST00000100" or m2["batesNumberEnd"] != "REST00000104":
    raise SystemExit("m2 range invalid in restart mode")

if m1["batesRangeMode"] != "restart": raise SystemExit("m1 mode invalid")
PY

print_success "Test Case 5: Rolling production sets restart mode passed"


# --- Test Case 6: Rolling Production Sets - Zip Packaging ---

print_info "Test Case 6: Rolling production sets with zip packaging"

zipper \
  --production-set \
  --production-zip \
  --count 3 \
  --output-path "$TEST_OUTPUT_DIR/test6" \
  --bates-prefix "ROLLZIP" \
  --production-id "ROLLZIP_01" \
  --rolling-count 2

# Verify zip files exist
if [[ ! -f "$TEST_OUTPUT_DIR/test6/ROLLZIP_01.zip" ]]; then print_error "Missing ROLLZIP_01.zip"; fi
if [[ ! -f "$TEST_OUTPUT_DIR/test6/ROLLZIP_02.zip" ]]; then print_error "Missing ROLLZIP_02.zip"; fi

if ! unzip -t -q "$TEST_OUTPUT_DIR/test6/ROLLZIP_01.zip"; then print_error "ROLLZIP_01.zip failed integrity check (unzip -t)"; fi
if ! unzip -t -q "$TEST_OUTPUT_DIR/test6/ROLLZIP_02.zip"; then print_error "ROLLZIP_02.zip failed integrity check (unzip -t)"; fi

print_success "Test Case 6: Rolling production sets zip packaging passed"


# --- Test Case 7: Successful supplemental Production Set after a prior manifest ---

print_info "Test Case 7: Successful supplemental Production Set after a prior manifest"

# 1. Generate prior
zipper \
  --production-set \
  --count 5 \
  --output-path "$TEST_OUTPUT_DIR/test7_prior" \
  --bates-prefix "SUPP" \
  --bates-start 1

prior_dir=$(find "$TEST_OUTPUT_DIR/test7_prior" -type d -name "PRODUCTION_*" -print -quit)
if [[ -z "$prior_dir" ]]; then
  print_error "Test 7: Prior production directory not found."
fi
prior_manifest="$prior_dir/_manifest.json"

# 2. Generate supplemental
zipper \
  --production-set \
  --supplemental-production \
  --prior-manifest "$prior_manifest" \
  --count 5 \
  --output-path "$TEST_OUTPUT_DIR/test7_supp" \
  --bates-prefix "SUPP" \
  --bates-start 6

supp_dir=$(find "$TEST_OUTPUT_DIR/test7_supp" -type d -name "PRODUCTION_*" -print -quit)
if [[ -z "$supp_dir" ]]; then
  print_error "Test 7: Supplemental production directory not found."
fi
supp_manifest="$supp_dir/_manifest.json"

# Validate manifest content using python
python3 - "$supp_manifest" "$prior_manifest" <<'PY'
import json
import sys

supp_path = sys.argv[1]
prior_path = sys.argv[2]

with open(supp_path, 'r') as f:
    supp = json.load(f)

# check priorManifests is recorded
if "priorManifests" not in supp:
    raise SystemExit("priorManifests missing from manifest")
if prior_path not in supp["priorManifests"]:
    raise SystemExit(f"prior path {prior_path} not found in priorManifests: {supp['priorManifests']}")

# check supplementalValidation is recorded
if "supplementalValidation" not in supp:
    raise SystemExit("supplementalValidation missing from manifest")
val = supp["supplementalValidation"]
if val.get("expectedNextBates") != "SUPP00000006":
    raise SystemExit(f"expectedNextBates was {val.get('expectedNextBates')}, expected SUPP00000006")
if val.get("actualStartingBates") != "SUPP00000006":
    raise SystemExit(f"actualStartingBates was {val.get('actualStartingBates')}, expected SUPP00000006")
PY

print_success "Test Case 7: Successful supplemental Production Set passed"


# --- Test Case 8: Failing duplicate supplemental Bates range ---

print_info "Test Case 8: Failing duplicate supplemental Bates range"

# Generate overlapping/duplicate range which must fail
if zipper \
  --production-set \
  --supplemental-production \
  --prior-manifest "$prior_manifest" \
  --count 5 \
  --output-path "$TEST_OUTPUT_DIR/test8_supp" \
  --bates-prefix "SUPP" \
  --bates-start 4 2>/dev/null; then
  print_error "Test 8: Supplemental generation succeeded but should have failed due to duplicate Bates numbers."
else
  print_success "Test Case 8: Failing duplicate supplemental Bates range passed"
fi

# --- Test Case 9: Production Manifest Comparison happy path ---

print_info "Test Case 9: Production Manifest Comparison (replacement mode)"

comp_report="$TEST_OUTPUT_DIR/test9_report.json"
rm -f "$comp_report"

# Compare the prior manifest (test7_prior) against the supplemental manifest (test7_supp).
# Both were generated above under the SUPP Bates prefix with disjoint Bates ranges
# (prior SUPP00000001-005, supplemental SUPP00000006-010) and disjoint DOCIDs (DOCID
# equals the Bates number in Production Sets). In replacement mode, all 5 new records
# are Added and all 5 prior records are Removed (replacement mode computes removals
# unlike supplemental mode).
zipper \
  --compare-production-manifests "$prior_manifest,$supp_manifest" \
  --comparison-mode replacement \
  --comparison-output "$comp_report"

if [[ ! -f "$comp_report" ]]; then
  print_error "Test 9: Comparison report was not written to $comp_report"
fi

# Validate report content using python
python3 - "$comp_report" <<'PY'
import json
import sys

with open(sys.argv[1], 'r') as f:
    report = json.load(f)

if report.get("comparisonMode") != "replacement":
    raise SystemExit(f"comparisonMode was {report.get('comparisonMode')!r}, expected 'replacement'")
summary = report.get("summary")
if not isinstance(summary, dict):
    raise SystemExit("summary missing or not an object")
# Prior had 5 records (SUPP00000001..SUPP00000005); supplemental has 5 records (SUPP00000006..SUPP00000010).
# Disjoint Bates/DOCID keys: replacement mode marks all 5 new as Added and all 5 prior as Removed.
if summary.get("totalPriorRecords") != 5:
    raise SystemExit(f"totalPriorRecords was {summary.get('totalPriorRecords')}, expected 5")
if summary.get("totalNewRecords") != 5:
    raise SystemExit(f"totalNewRecords was {summary.get('totalNewRecords')}, expected 5")
if summary.get("addedCount") != 5:
    raise SystemExit(f"addedCount was {summary.get('addedCount')}, expected 5")
if summary.get("removedCount") != 5:
    raise SystemExit(f"removedCount was {summary.get('removedCount')}, expected 5 (replacement mode computes removals)")
if summary.get("unchangedCount") != 0:
    raise SystemExit(f"unchangedCount was {summary.get('unchangedCount')}, expected 0")
PY

print_success "Test Case 9: Production Manifest Comparison passed"

# --- Test Case 10: Production Manifest Comparison invalid mode fails early ---

print_info "Test Case 10: Production Manifest Comparison invalid mode fails before output"

bad_report="$TEST_OUTPUT_DIR/test10_report.json"
rm -f "$bad_report"

if zipper \
  --compare-production-manifests "$prior_manifest,$supp_manifest" \
  --comparison-mode swap \
  --comparison-output "$bad_report" 2>/dev/null; then
  print_error "Test 10: Comparison with invalid --comparison-mode succeeded but should have failed."
else
  if [[ -f "$bad_report" ]]; then
    print_error "Test 10: Report was written despite invalid --comparison-mode; should fail before output."
  fi
  print_success "Test Case 10: Production Manifest Comparison invalid mode fails early passed"
fi

# --- Test Case 10b: REQ-179 — comparison ignores generation/Production args ---

print_info "Test Case 10b: Comparison short-circuits generation/Production argument validation"

req179_report="$TEST_OUTPUT_DIR/test10b_report.json"
rm -f "$req179_report"

# Invalid generation/Production values must not be evaluated in comparison mode,
# and flag order must not matter.
zipper \
  --count not-a-number \
  --rolling-count not-a-number \
  --supplemental-gap-policy bogus-policy \
  --compare-production-manifests "$prior_manifest,$supp_manifest" \
  --comparison-mode supplemental \
  --comparison-output "$req179_report"

if [[ ! -f "$req179_report" ]]; then
  print_error "Test 10b: Comparison report was not written to $req179_report"
else
  print_success "Test Case 10b (ignored invalid generation args): passed"
fi

req179_order_report="$TEST_OUTPUT_DIR/test10b_order_report.json"
rm -f "$req179_order_report"

zipper \
  --compare-production-manifests "$prior_manifest,$supp_manifest" \
  --count not-a-number \
  --type pdf \
  --output-path "$TEST_OUTPUT_DIR/test10b_never_generated" \
  --comparison-mode replacement \
  --comparison-output "$req179_order_report"

if [[ ! -f "$req179_order_report" ]]; then
  print_error "Test 10b: Order-independent comparison report was not written"
elif [[ -e "$TEST_OUTPUT_DIR/test10b_never_generated" ]]; then
  print_error "Test 10b: Comparison must not generate output"
else
  print_success "Test Case 10b (flag order independence): passed"
fi

bad_mode_report="$TEST_OUTPUT_DIR/test10b_bad_mode.json"
rm -f "$bad_mode_report"

if zipper \
  --count not-a-number \
  --compare-production-manifests "$prior_manifest,$supp_manifest" \
  --comparison-mode swap \
  --comparison-output "$bad_mode_report" 2>/dev/null; then
  print_error "Test 10b: Invalid comparison mode must still fail when generation args are ignored."
else
  if [[ -f "$bad_mode_report" ]]; then
    print_error "Test 10b: Report was written despite invalid --comparison-mode."
  fi
  print_success "Test Case 10b (comparison validation stays strict): passed"
fi

# --- Test Case 11: Source-driven production set with source path modes ---

print_info "Test Case 11: Source-driven production set with source path modes"

cat > "$TEST_OUTPUT_DIR/source-prod.csv" <<'CSV'
FilePath,FileType
clients/acme/scan.pdf,pdf
root.docx,docx
clients/beta/mail.eml,eml
CSV

# 11a: default bates mode keeps standard volume-rooted layout
zipper \
  --production-set \
  --input-csv "$TEST_OUTPUT_DIR/source-prod.csv" \
  --production-id "SPRODA" \
  --output-path "$TEST_OUTPUT_DIR/test11a" \
  --bates-prefix "SPROD" \
  --volume-size 10 || print_error "Test 11a: generation failed"

if [[ ! -f "$TEST_OUTPUT_DIR/test11a/SPRODA/NATIVES/VOL001/SPROD00000001.pdf" ]]; then
  print_error "Test 11a: bates-named native missing"
fi
if [[ -d "$TEST_OUTPUT_DIR/test11a/SPRODA/ORIGINALS" ]]; then
  print_error "Test 11a: ORIGINALS dir present in bates mode"
fi
if ! grep -q 'NATIVES\\VOL001\\SPROD00000001.pdf' "$TEST_OUTPUT_DIR/test11a/SPRODA/DATA/loadfile.dat"; then
  print_error "Test 11a: native path missing from DAT"
fi

# 11b: preserve mode keeps source subdirectories under the volume
zipper \
  --production-set \
  --input-csv "$TEST_OUTPUT_DIR/source-prod.csv" \
  --source-path-mode preserve \
  --production-id "SPRODB" \
  --output-path "$TEST_OUTPUT_DIR/test11b" \
  --bates-prefix "SPROD" \
  --volume-size 10 || print_error "Test 11b: generation failed"

if [[ ! -f "$TEST_OUTPUT_DIR/test11b/SPRODB/NATIVES/VOL001/clients/acme/SPROD00000001.pdf" ]]; then
  print_error "Test 11b: preserved-subdir native missing"
fi
if [[ ! -f "$TEST_OUTPUT_DIR/test11b/SPRODB/NATIVES/VOL001/SPROD00000002.docx" ]]; then
  print_error "Test 11b: root-level native missing from volume root"
fi

# 11c: originals mode mirrors full source paths under ORIGINALS
zipper \
  --production-set \
  --input-csv "$TEST_OUTPUT_DIR/source-prod.csv" \
  --source-path-mode originals \
  --production-id "SPRODC" \
  --output-path "$TEST_OUTPUT_DIR/test11c" \
  --bates-prefix "SPROD" \
  --volume-size 10 || print_error "Test 11c: generation failed"

if [[ ! -f "$TEST_OUTPUT_DIR/test11c/SPRODC/ORIGINALS/clients/acme/scan.pdf" ]]; then
  print_error "Test 11c: originals native missing"
fi
if [[ ! -f "$TEST_OUTPUT_DIR/test11c/SPRODC/ORIGINALS/root.docx" ]]; then
  print_error "Test 11c: root-level originals native missing"
fi
if [[ ! -f "$TEST_OUTPUT_DIR/test11c/SPRODC/TEXT/VOL001/SPROD00000001.txt" ]]; then
  print_error "Test 11c: volume-rooted text file missing"
fi
if ! grep -q '"originals": "ORIGINALS"' "$TEST_OUTPUT_DIR/test11c/SPRODC/_manifest.json"; then
  print_error "Test 11c: manifest missing originals directory entry"
fi
if ! grep -q 'ORIGINALS\\clients\\acme\\scan.pdf' "$TEST_OUTPUT_DIR/test11c/SPRODC/DATA/loadfile.dat"; then
  print_error "Test 11c: originals path missing from DAT"
fi

# 11d: source BatesNumber overrides are rejected with --production-set
cat > "$TEST_OUTPUT_DIR/bates-prod.csv" <<'CSV'
FilePath,FileType,BatesNumber
a.pdf,pdf,ABC_00000001
CSV

if zipper \
  --production-set \
  --input-csv "$TEST_OUTPUT_DIR/bates-prod.csv" \
  --output-path "$TEST_OUTPUT_DIR/test11d" \
  --bates-prefix "ABC" 2> "$TEST_OUTPUT_DIR/test11d.err"; then
  print_error "Test 11d: BatesNumber override with --production-set succeeded but should have failed."
fi
if ! grep -q "BatesNumber" "$TEST_OUTPUT_DIR/test11d.err"; then
  print_error "Test 11d: rejection message does not name the BatesNumber column"
fi

print_success "Test Case 11: Source-driven production set with source path modes passed"

# --- Test Case 12: Active subprocess cancellation ---

print_info "Test Case 12: Active subprocess cancellation in Production Set mode"
CANCEL_OUT="$TEST_OUTPUT_DIR/cancel_prod"
mkdir -p "$CANCEL_OUT"
echo "sentinel data" > "$CANCEL_OUT/sentinel.txt"

CANCEL_PID=""
cleanup_cancel_prod() {
  if [[ -n "$CANCEL_PID" ]]; then
    local cancel_pid="$CANCEL_PID"
    if ! kill -KILL -- "-$cancel_pid" 2>/dev/null; then
      kill -KILL "$cancel_pid" 2>/dev/null || true
    fi
    wait "$cancel_pid" 2>/dev/null || true
    CANCEL_PID=""
  fi
}
trap cleanup_cancel_prod EXIT

set -m
if [[ -n "${_ZIPPER_BIN:-}" ]] && [[ -x "${_ZIPPER_BIN}" ]]; then
  "${_ZIPPER_BIN}" --production-set --count 500 --output-path "$CANCEL_OUT" --bates-prefix "PROD" --volume-size 100 >/dev/null 2>&1 &
else
  dotnet run -c Release --project "$PROJECT" -- --production-set --count 500 --output-path "$CANCEL_OUT" --bates-prefix "PROD" --volume-size 100 >/dev/null 2>&1 &
fi
CANCEL_PID=$!
set +m

CANCEL_SIGNAL_SENT=0
CANCEL_DEADLINE=$((SECONDS + 15))
while kill -0 "$CANCEL_PID" 2>/dev/null; do
  if compgen -G "$CANCEL_OUT/PRODUCTION_*/NATIVES/VOL001/*.pdf" >/dev/null; then
    if kill -INT -- "-$CANCEL_PID" 2>/dev/null || kill -INT "$CANCEL_PID" 2>/dev/null; then
      CANCEL_SIGNAL_SENT=1
    fi
    break
  fi
  if [[ "$SECONDS" -ge "$CANCEL_DEADLINE" ]]; then
    print_error "Production set cancellation evidence did not appear within 15s"
  fi
  sleep 0.01
done

EXIT_DEADLINE=$((SECONDS + 15))
while kill -0 "$CANCEL_PID" 2>/dev/null; do
  if [[ "$SECONDS" -ge "$EXIT_DEADLINE" ]]; then
    if ! kill -KILL -- "-$CANCEL_PID" 2>/dev/null; then
      kill -KILL "$CANCEL_PID" 2>/dev/null || true
    fi
    print_error "Production set cancellation run did not exit within 15s"
  fi
  sleep 0.01
done

CANCEL_EXIT_CODE=0
wait "$CANCEL_PID" || CANCEL_EXIT_CODE=$?
CANCEL_PID=""
trap - EXIT

[[ "$CANCEL_SIGNAL_SENT" -ne 1 ]] && print_error "Signal was not sent before process exited"
[[ "$CANCEL_EXIT_CODE" -ne 130 ]] && print_error "Production set cancellation exit code expected 130, got $CANCEL_EXIT_CODE"

rem_dirs=$(find "$CANCEL_OUT" -mindepth 1 -maxdepth 1 -type d -name "PRODUCTION_*" | wc -l)
[[ "$rem_dirs" -ne 0 ]] && print_error "Found $rem_dirs leftover production directories after cancellation"

if [[ ! -f "$CANCEL_OUT/sentinel.txt" ]] || [[ "$(< "$CANCEL_OUT/sentinel.txt")" != "sentinel data" ]]; then
  print_error "Sentinel file was missing or modified after cancellation cleanup"
fi

print_success "Test Case 12: Active subprocess cancellation in Production Set mode passed"

# --- All Tests Passed ---

print_success "All Production Sets E2E tests passed!"
