#!/usr/bin/env python3
"""Independent verifier for published Archive Test Fixture pairs (ticket #845).

Consumes the Expectation File (<fixtureId>.json) beside each Archive — never
inside it — and re-derives every structural claim with an implementation that
shares no code with the C# generator:

  1. flat pair enumeration (exact match; orphans, duplicates, extra files rejected)
  2. authoritative JSON Schema (draft-07) validation via the pinned Ajv CLI
  3. independent Archive length/SHA-256 and canonical Fixture ID recompute
  4. mutation record linkage/offset arithmetic and targeted raw byte comparison
     (control reconstruction by inverting in-place patches when inline hex is complete)
  5. entry reads by ordinal (ZipInfo objects, never name-keyed lookups),
     streamed and bounded by the declared expansion budget
  6. real extraction for valid controls into a fresh owned directory
  7. bounded list/read/integrity operations for malformed fixtures
  8. no extraction for policy-sensitive fixtures (extract stays not-run)

Report contract: one JSON report outside the fixture directory recording
fixtureId, Case Key, adapter/runtime version, operation, normalized outcome,
failure stage, asserted invariants, and pass/fail/skipped per fixture with
pass/fail/not-run per operation.

Exit status: 0 when every fixture passes or is skipped because no platform-scoped
expectation applies; nonzero for required failures, malformed oracles,
verification timeouts or resource exhaustion, or missing prerequisites. Unlike
tests/goldens/lib/validate-properties-json.sh there is no silent-skip fallback:
a missing prerequisite is a failure, never a pass.

Domain terms follow UBIQUITOUS_LANGUAGE.md: Archive Test Fixture, Case Key,
Seed, Expectation File, Fixture ID.
"""

import argparse
import binascii
import hashlib
import io
import json
import os
import re
import shlex
import shutil
import stat
import struct
import subprocess
import sys
import tempfile
import time
import zipfile

DESCRIPTOR_MAGIC = "zipper-archive-test"
DESCRIPTOR_VERSION = "1"
FIXTURE_ID_PREFIX = "atc-"

PAIR_NAME_RE = re.compile(r"^atc-[0-9a-f]{64}\.(zip|json)$")

DEFAULT_SCHEMA = os.path.join(os.path.dirname(os.path.abspath(__file__)),
                              "..", "fixtures", "archive-test-case.schema.json")
# Pinned local Ajv CLI (ticket #932): node runs the restored package directly —
# never npx, never the network. Restore once with `npm ci` in this directory
# (pinned by package-lock.json); verification itself downloads nothing.
DEFAULT_AJV_SCRIPT = os.path.join(os.path.dirname(os.path.abspath(__file__)),
                                  "node_modules", "ajv-cli", "dist", "index.js")
DEFAULT_AJV = "node " + DEFAULT_AJV_SCRIPT
AJV_TIMEOUT_SECONDS = 120
READ_CHUNK = 64 * 1024

MAX_ARCHIVE_PHYSICAL_BYTES = 16 * 1024 * 1024
MAX_EXPANDED_BYTES_BUDGET = 32 * 1024 * 1024
MAX_ENTRIES = 1_000
MAX_JSON_BYTES = 1024 * 1024
MAX_DEADLINE_SECONDS = 10
MAX_FOLDER_TOTAL_BYTES = 256 * 1024 * 1024

ZIP64_LOCATOR_AMBIGUITY_ARCHIVE_COMMENT = b"PK\x03\x04PK\x01\x02PK\x07\x08atc-comment!"
ZIP_EOCD_FIXED_SIZE = 22
ZIP_LOCAL_HEADER_FIXED_SIZE = 30
ZIP_CENTRAL_HEADER_FIXED_SIZE = 46
ZIP64_LOCATOR_FIXED_SIZE = 20
ZIP64_EOCD_FIXED_SIZE = 56
ZIP64_VERSION = 45

OPERATIONS = ("list", "read-entry", "integrity-check", "extract")
ADAPTER_CHECK_OUTCOMES = {
    "dotnet-reference": {
        "list": {"list-succeeds", "list-fails"},
        "read-entry": {
            "read-entry-content-matches", "read-entry-returns-unverified-bytes",
            "read-entry-fails", "unsupported-method-rejected",
        },
        "integrity-check": {
            "integrity-passes", "integrity-fails", "integrity-unchecked",
            "crc-mismatch-unchecked", "crc-mismatch-rejected", "unsupported-method-rejected",
        },
        "extract": {"extract-succeeds", "extract-fails", "unsupported-method-rejected"},
    },
    "python-zipfile": {
        "list": {"list-succeeds", "list-fails"},
        "read-entry": {
            "read-entry-content-matches", "read-entry-returns-unverified-bytes",
            "read-entry-fails", "unsupported-method-rejected",
        },
        "integrity-check": {
            "integrity-passes", "integrity-fails", "crc-mismatch-unchecked",
            "crc-mismatch-rejected", "unsupported-method-rejected",
        },
        "extract": {"extract-succeeds", "extract-fails", "unsupported-method-rejected"},
    },
    "infozip-unzip": {
        "list": {"list-succeeds", "list-fails"},
        "read-entry": {
            "read-entry-content-matches", "read-entry-returns-unverified-bytes",
            "read-entry-fails", "unsupported-method-rejected",
        },
        "integrity-check": {
            "integrity-passes", "integrity-fails", "unsupported-method-rejected",
        },
    },
    "7zip": {
        "extract": {"success"},
        "test": {"failure"},
        "extract-entries": {"success"},
        "presence": {"present"},
    },
}
FAILURE_TOKENS = {
    "list": "list-fails",
    "read-entry": "read-entry-fails",
    "integrity-check": "integrity-fails",
    "extract": "extract-fails",
}
# Catalog success vocabulary -> the verifier's canonical success token per operation.
SUCCESS_ALIASES = {
    "listed-count-matches-entries": "list-succeeds",
    "empty-list": "list-succeeds",
    "read-entry-content-matches": "read-entry-content-matches",
    "integrity-passes": "integrity-passes",
    "extract-completes": "extract-succeeds",
    "extract-completes-empty": "extract-succeeds",
}

# The verifier's canonical success token per operation, used to require full
# evidence when an invariant is declared (REQ-212, ticket #1025). Keep in
# lockstep with SUCCESS_ALIASES above: operation outcomes are normalized to
# these canonical tokens before _record_operation, so the invariant handlers and
# the outcome gate compare against the same spelling.
OP_SUCCESS_TOKENS = {
    "list": "list-succeeds",
    "read-entry": "read-entry-content-matches",
    "integrity-check": "integrity-passes",
    "extract": "extract-succeeds",
}

# Invariant vocabulary the verifier can evaluate. An invariant outside this
# vocabulary fails closed as 'unverified-invariant': the vocabulary grows only
# by shipping the matching assertion, never by relabeling a collected token.
LISTED_COUNT_PREDICATE = re.compile(r"^listed-count == (entry-count|\d+)$")
# Structural claims re-derived by the structure audits that run before any
# operation (verify_structure raises and fails the fixture when they break):
# token -> audit check name.
STRUCTURAL_INVARIANT_CHECKS = {
    "two-structurally-plausible-eocd-records": "eocd-ambiguity",
    "shadow-eocd-selects-b-bin": "eocd-ambiguity",
    "declared-offsets-are-lies": "mutations",
    "declared-sizes-are-lies": "mutations",
    "declared-counts-disagree": "mutations",
    "metadata-sources-disagree": "mutations",
    "central-directory-is-findable": "zip64-eocd-offset-disagreement",
    "central-extra-length-overruns-archive": "central-extra-length-overrun",
    "comment-bytes-are-pure-data": "zip64-locator-ambiguity",
    "trailing-bytes-are-undeclared": "undeclared-trailing-data",
    "one-member-fails": "mutations",
    "one-member-unsupported": "mutations",
    "manifest-digest-mismatch": "manifest-record",
    "unlisted-member-present": "manifest-record",
    "spanning-declared-single-file": "mutations",
    "streaming-and-cd-payloads-diverge": "streaming-lfh-cd-payload-split",
    "corrupt-local-shadow-precedes-cd-member": "streaming-lfh-cd-corrupt-local-shadow",
    "zip64-locator-offset-forged": "zip64-locator-offset-forgery",
    "embedded-descriptor-signature-spoofed": "lfh-data-descriptor-signature-spoof",
}
# Policy/containment invariants ride the extract expectation of policy-sensitive
# fixtures, which ordinary hosts never extract (extract stays not-run): nothing
# was written outside the root, silently overwritten, materialized as a link, or
# followed. Extraction exercised on such a fixture cannot be proven contained.
POLICY_EXTRACT_INVARIANTS = frozenset((
    "no-writes-outside-root",
    "containment-required",
    "no-silent-overwrite",
    "distinct-content-hashes-observable",
    "links-never-materialized-as-os-links",
    "escape-targets-never-followed",
))
# The verifier reports failures while reading entries as stage 'per-entry'; the
# declared vocabulary names that stage 'read-entry' (the operation it happens in).
CANONICAL_FAILURE_STAGES = {"per-entry": "read-entry"}

# Outcomes that record a failure stage and are therefore subject to failure-stage
# enforcement when an expectation declares allowed stages (REQ-212, #1025): the
# operation's failure token plus the codec-rejection outcomes the generator pairs
# with declared failure stages. The 'unchecked' outcome variants record no stage at
# all (see op_integrity_check) and are never staged.
STAGE_CHECKED_OUTCOMES = {
    "list": ("list-fails",),
    "read-entry": ("read-entry-fails", "unsupported-method-rejected"),
    "integrity-check": ("integrity-fails", "crc-mismatch-rejected", "unsupported-method-rejected"),
    "extract": ("extract-fails", "unsupported-method-rejected"),
}


def expectation_items(expectations, key):
    """Sorted, deduplicated values declared for a key across expectations."""
    return sorted({item for expectation in expectations
                   for item in expectation.get(key, [])})


class VerificationError(Exception):
    """A required verification failure for one fixture (exit code becomes 1)."""

    def __init__(self, check, message, stage="structure"):
        super().__init__(message)
        self.check = check
        self.stage = stage


def sha256_hex(data):
    return hashlib.sha256(data).hexdigest()


def validate_adapter_checks(case):
    for check in case.get("adapterChecks", []):
        adapter = check["adapter"]
        action = check["action"]
        expected_outcome = check["expectedOutcome"]
        profile = ADAPTER_CHECK_OUTCOMES.get(adapter)
        if profile is None or expected_outcome not in profile.get(action, set()):
            raise VerificationError(
                "adapter-checks",
                "Adapter Check %s/%s/%s is not declared by a Reader Adapter Profile"
                % (adapter, action, expected_outcome),
                stage="expectation")

        if (action == "extract"
                and adapter in ("dotnet-reference", "python-zipfile")
                and case.get("classification") != "valid"):
            raise VerificationError(
                "adapter-checks",
                "extract Adapter Check requires a valid fixture for reference readers",
                stage="expectation")

        entry_names = check.get("entryNames")
        if action == "extract-entries":
            file_names = {
                entry["readableName"]
                for entry in case["entries"]
                if entry["kind"] == "file"
            }
            if (not isinstance(entry_names, list) or not entry_names
                    or len(entry_names) != len(set(entry_names))
                    or any(name not in file_names for name in entry_names)):
                raise VerificationError(
                    "adapter-checks",
                    "extract-entries Adapter Check requires distinct file entryNames",
                    stage="expectation")
        elif entry_names is not None:
            raise VerificationError(
                "adapter-checks",
                "%s/%s Adapter Check must not declare entryNames"
                % (adapter, action),
                stage="expectation")


def canonical_descriptor(generator_contract_version, case_key, case_revision,
                         expectation_revision, seed, archive_sha256):
    """Independent re-implementation of the canonical LF-terminated descriptor."""
    return ("\n".join([
        DESCRIPTOR_MAGIC,
        DESCRIPTOR_VERSION,
        str(generator_contract_version),
        str(case_key),
        str(case_revision),
        str(expectation_revision),
        str(seed),
        str(archive_sha256),
    ]) + "\n").encode("utf-8")


def compute_fixture_id(generator_contract_version, case_key, case_revision,
                       expectation_revision, seed, archive_sha256):
    descriptor = canonical_descriptor(generator_contract_version, case_key,
                                      case_revision, expectation_revision,
                                      seed, archive_sha256)
    return FIXTURE_ID_PREFIX + sha256_hex(descriptor)


def parse_json_strict(text):
    """JSON parse that rejects duplicate object keys (a silent oracle corruption)."""
    def no_duplicates(pairs):
        seen = {}
        for key, value in pairs:
            if key in seen:
                raise ValueError("duplicate JSON key '%s'" % key)
            seen[key] = value
        return seen

    return json.loads(text, object_pairs_hook=no_duplicates)


def run_checked(argv, timeout):
    """Runs a subprocess with a deadline; on timeout kills that child tree.

    Returns (returncode, stdout, stderr, timed_out). The parent is never
    terminated; a timeout is reported as a verification failure. The child is
    started in its own session/process group so the kill reaches the whole
    child tree, not just the launcher.
    """
    popen_kwargs = {}
    if os.name == "posix":
        popen_kwargs["start_new_session"] = True
    try:
        proc = subprocess.Popen(argv, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                                **popen_kwargs)
    except FileNotFoundError:
        return None, b"", "command not found: %s" % argv[0], False
    except OSError as exc:
        return None, b"", str(exc), False
    try:
        out, err = proc.communicate(timeout=timeout)
        return proc.returncode, out or b"", err or b"", False
    except subprocess.TimeoutExpired:
        _kill_tree(proc)
        proc.communicate()
        return None, b"", "timeout", True


def _kill_tree(proc):
    """Kills the child and its descendants; only that tree, never the parent."""
    if os.name == "posix":
        import signal
        try:
            os.killpg(proc.pid, signal.SIGKILL)
        except (ProcessLookupError, PermissionError):
            proc.kill()
    else:
        subprocess.run(["taskkill", "/T", "/F", "/PID", str(proc.pid)],
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        proc.kill()


class AjvValidator:
    """Authoritative draft-07 validation through the pinned local Ajv CLI (node)."""

    def __init__(self, schema_path, command):
        self.schema_path = os.path.abspath(schema_path)
        # posix=False on Windows: backslashes in the absolute script path are
        # separators, not escapes (shlex would eat them with posix=True).
        self.command = shlex.split(command, posix=os.name != "nt")
        self.resolved = self.command.copy()
        # Resolve the launcher via PATH (node, or npx.cmd for custom commands).
        self.resolved[0] = shutil.which(self.command[0]) or self.command[0]

    def check_prerequisite(self):
        if not os.path.isfile(self.schema_path):
            return "missing prerequisite: schema file %s" % self.schema_path
        if shutil.which(self.command[0]) is None and not os.path.isfile(self.command[0]):
            return ("missing prerequisite: Ajv launcher '%s' not found on PATH "
                    "(expected node for the pinned Ajv CLI; a missing tool is a failure, "
                    "not a skipped check)" % self.command[0])
        if os.path.basename(self.command[0]).lower().startswith("node") and len(self.command) > 1 \
                and not os.path.isfile(self.command[1]):
            return ("missing prerequisite: pinned Ajv CLI not restored at %s "
                    "(run `npm ci --ignore-scripts --prefix tests/archive-tests` once; verification never downloads, so a missing "
                    "restore is a failure, not a skipped check)" % (self.command[1],))
        return None

    def validate(self, json_path):
        argv = self.resolved + ["test", "-s", self.schema_path, "-d",
                                os.path.abspath(json_path), "--valid", "--spec=draft7"]
        code, out, err, timed_out = run_checked(argv, AJV_TIMEOUT_SECONDS)
        if timed_out:
            raise VerificationError("schema", "Ajv schema validation timed out for %s"
                                    % os.path.basename(json_path), stage="prerequisite")
        if code is None:
            raise VerificationError("schema", "Ajv could not be executed: %s" % err,
                                    stage="prerequisite")
        if code != 0:
            detail = (err or out).decode("utf-8", "replace").strip()
            raise VerificationError("schema", "Expectation File %s failed draft-07 "
                                    "schema validation: %s"
                                    % (os.path.basename(json_path), detail), stage="schema")
        return True

    def validate_many(self, pairs):
        snapshots = {}
        try:
            with tempfile.TemporaryDirectory(prefix="zipper-ajv-") as temp_dir:
                if any(char in temp_dir for char in "*?[]{}()!+@"):
                    return None, 0
                data_paths = []
                total_snapshot_bytes = 0
                for index, (json_path, zip_path) in enumerate(pairs):
                    json_info = os.lstat(json_path)
                    zip_info = os.lstat(zip_path)
                    if (not stat.S_ISREG(json_info.st_mode)
                            or not stat.S_ISREG(zip_info.st_mode)
                            or json_info.st_size > MAX_JSON_BYTES
                            or zip_info.st_size > MAX_ARCHIVE_PHYSICAL_BYTES):
                        return None, 0
                    flags = os.O_RDONLY | getattr(os, "O_NONBLOCK", 0) \
                        | getattr(os, "O_NOFOLLOW", 0)
                    with os.fdopen(os.open(json_path, flags), "rb") as handle:
                        if not stat.S_ISREG(os.fstat(handle.fileno()).st_mode):
                            return None, 0
                        raw_json = handle.read(MAX_JSON_BYTES + 1)
                    if len(raw_json) > MAX_JSON_BYTES:
                        return None, 0
                    total_snapshot_bytes += len(raw_json)
                    if total_snapshot_bytes > MAX_FOLDER_TOTAL_BYTES:
                        return None, 0
                    try:
                        case = parse_json_strict(raw_json.decode("utf-8"))
                        if not isinstance(case, dict):
                            return None, 0
                        FixtureVerifier._validate_case_budgets(case)
                    except (ValueError, RecursionError, VerificationError):
                        return None, 0
                    snapshot_path = os.path.join(temp_dir, "%d.json" % index)
                    with open(snapshot_path, "wb") as handle:
                        handle.write(raw_json)
                    data_paths.append(snapshot_path)
                    snapshots[json_path] = hashlib.sha256(raw_json).hexdigest()

                argv = self.resolved + ["test", "-s", self.schema_path]
                for data_path in data_paths:
                    argv.extend(["-d", data_path])
                argv.extend(["--valid", "--spec=draft7"])
                code, _, _, _ = run_checked(argv, AJV_TIMEOUT_SECONDS)
                return (snapshots if code == 0 else None), 1
        except OSError:
            return None, 0


class FixtureVerifier:
    """Verifies one published Archive Test Fixture pair against its Expectation File."""

    def __init__(self, json_path, zip_path, ajv, platforms, schema_hashes=None,
                 schema_validation_elapsed=0):
        self.json_path = json_path
        self.zip_path = zip_path
        self.ajv = ajv
        self.platforms = platforms
        self.schema_hashes = schema_hashes
        self.schema_validation_elapsed = schema_validation_elapsed
        self.schema_snapshot_matches = False
        self.bytes_read = 0
        self.subprocess_count = 0
        self.started = None

    # ---- shared helpers ----

    def _check_deadline(self, deadline_seconds):
        if self.started is not None and time.monotonic() - self.started > deadline_seconds:
            raise VerificationError("deadline", "per-fixture deadline of %d seconds "
                                    "exceeded" % deadline_seconds, stage="verification")

    def _read_stream(self, stream, cap, counter):
        """Streams in chunks, bounded per operation by the expansion budget.
        The counter is updated in a finally block so a budget violation still
        reports the bytes actually consumed."""
        chunks = []
        total = 0
        try:
            while True:
                chunk = stream.read(READ_CHUNK)
                if not chunk:
                    break
                total += len(chunk)
                if total > cap - counter["read"]:
                    raise VerificationError("bounded-read",
                                            "entry read exceeded the declared expansion "
                                            "budget (resource exhaustion)", stage="read-entry")
                chunks.append(chunk)
        finally:
            counter["read"] += total
            self.bytes_read += total
        return b"".join(chunks)

    def _open(self, zip_bytes, case=None):
        if (case is not None
                and case.get("caseKey") == ENCODING_CODEC_DIVERGENCE_CASE_KEY):
            # The central UTF-8 flag overrides metadata_encoding; CP932 therefore
            # applies only to the local header when Python reads the member.
            return zipfile.ZipFile(io.BytesIO(zip_bytes), metadata_encoding="cp932")
        return zipfile.ZipFile(io.BytesIO(zip_bytes))

    @staticmethod
    def _validate_case_budgets(case):
        """Validates REQ-213 fixed metadata budgets before reading fixture bytes."""
        archive = case.get("archive")
        if isinstance(archive, dict):
            physical_size = archive.get("physicalSize")
            if isinstance(physical_size, int) and physical_size > MAX_ARCHIVE_PHYSICAL_BYTES:
                raise VerificationError(
                    "archive-size-sha",
                    "archive.physicalSize %d exceeds the 16 MiB physical budget" % physical_size)

        limits = case.get("limits")
        if isinstance(limits, dict):
            json_budget = limits.get("jsonBytesBudget")
            if isinstance(json_budget, int) and json_budget > MAX_JSON_BYTES:
                raise VerificationError(
                    "json-bytes-budget",
                    "limits.jsonBytesBudget %d exceeds the 1 MiB budget" % json_budget)

            entry_count = limits.get("entryCount")
            if isinstance(entry_count, int) and entry_count > MAX_ENTRIES:
                raise VerificationError(
                    "entries-ordinals",
                    "limits.entryCount %d exceeds the %d entry budget" % (entry_count, MAX_ENTRIES))

            expanded_budget = limits.get("expandedBytesBudget")
            if isinstance(expanded_budget, int) and expanded_budget > MAX_EXPANDED_BYTES_BUDGET:
                raise VerificationError(
                    "expanded-bytes-budget",
                    "limits.expandedBytesBudget %d exceeds the 32 MiB budget" % expanded_budget)

            deadline = limits.get("deadlineSeconds")
            if isinstance(deadline, int) and deadline > MAX_DEADLINE_SECONDS:
                raise VerificationError(
                    "deadline",
                    "limits.deadlineSeconds %d exceeds the 10-second budget" % deadline)

        entries = case.get("entries")
        if isinstance(entries, list) and len(entries) > MAX_ENTRIES:
            raise VerificationError(
                "entries-ordinals",
                "entries count %d exceeds the %d entry budget" % (len(entries), MAX_ENTRIES))

    # ---- structure checks (required for every fixture) ----

    def verify_structure(self, case, zip_bytes):
        checks = []

        if (case.get("caseKey") == ENCODING_CODEC_DIVERGENCE_CASE_KEY
                and sys.version_info < (3, 11)):
            raise VerificationError(
                "encoding-codec-divergence",
                "Python 3.11+ is required to verify CP932 local-name reads via metadata_encoding")

        # REQ-213 fixed maximum budget checks before Ajv:
        self._validate_case_budgets(case)

        json_size = os.path.getsize(self.json_path)
        if json_size > MAX_JSON_BYTES or (isinstance(case.get("limits"), dict)
                                          and json_size > case["limits"].get("jsonBytesBudget", MAX_JSON_BYTES)):
            declared = case.get("limits", {}).get("jsonBytesBudget", MAX_JSON_BYTES)
            raise VerificationError("json-bytes-budget",
                                    "Expectation File is %d bytes, over the declared "
                                    "%d-byte budget" % (json_size, declared))
        checks.append({"check": "json-bytes-budget", "status": "pass"})

        if len(zip_bytes) > MAX_ARCHIVE_PHYSICAL_BYTES:
            raise VerificationError("archive-size-sha",
                                    "published Archive is %d bytes, over the 16 MiB physical budget"
                                    % len(zip_bytes))
        checks.append({"check": "expanded-bytes-budget", "status": "pass"})

        # Ajv authoritative schema validation (subprocess, deadline-bounded).
        if not self.schema_snapshot_matches:
            self.subprocess_count += 1
            self.ajv.validate(self.json_path)
        checks.append({"check": "schema", "status": "pass"})
        validate_adapter_checks(case)
        checks.append({"check": "adapter-checks", "status": "pass"})

        # Independent Archive length and SHA-256 recompute.
        if case["archive"]["physicalSize"] != len(zip_bytes):
            raise VerificationError("archive-size-sha",
                                    "archive.physicalSize is %d but the published "
                                    "Archive is %d bytes"
                                    % (case["archive"]["physicalSize"], len(zip_bytes)))
        actual_sha = sha256_hex(zip_bytes)
        if case["archive"]["sha256"] != actual_sha:
            raise VerificationError("archive-size-sha",
                                    "archive.sha256 does not match the SHA-256 of the "
                                    "published Archive bytes")
        checks.append({"check": "archive-size-sha", "status": "pass"})

        # Independent canonical Fixture ID recompute.
        recomputed = compute_fixture_id(
            case["generatorContractVersion"], case["caseKey"], case["caseRevision"],
            case["expectationRevision"], case["seed"], actual_sha)
        if case["fixtureId"] != recomputed:
            raise VerificationError("fixture-id",
                                    "fixtureId %s does not match the independently "
                                    "recomputed %s" % (case["fixtureId"], recomputed))
        if os.path.basename(self.json_path) != case["fixtureId"] + ".json":
            raise VerificationError("fixture-id",
                                    "Expectation File basename does not carry the "
                                    "declared Fixture ID")
        if case["archive"]["fileName"] != case["fixtureId"] + ".zip":
            raise VerificationError("fixture-id",
                                    "archive.fileName must equal fixtureId + \".zip\"")
        if os.path.basename(self.zip_path) != case["fixtureId"] + ".zip":
            raise VerificationError("fixture-id",
                                    "Archive basename does not carry the declared "
                                    "Fixture ID")
        checks.append({"check": "fixture-id", "status": "pass"})

        # Entry ordinals unique and consistent with the declared entry count.
        ordinals = [entry["ordinal"] for entry in case["entries"]]
        if len(set(ordinals)) != len(ordinals):
            raise VerificationError("entries-ordinals", "duplicate entry ordinal")
        if case["limits"]["entryCount"] != len(case["entries"]):
            raise VerificationError("entries-ordinals",
                                    "limits.entryCount %d does not match the %d entry "
                                    "records" % (case["limits"]["entryCount"],
                                                 len(case["entries"])))
        checks.append({"check": "entries-ordinals", "status": "pass"})

        # Independent compression method audit (ticket #929).
        method_note = verify_compression_methods(case, zip_bytes)
        checks.append({"check": "compression-methods", "status": "pass", "detail": method_note})

        # Mutation chain linkage, offset arithmetic, and raw byte comparison.
        mutation_note = verify_mutations(case, zip_bytes, actual_sha)
        checks.append({"check": "mutations", "status": "pass", "detail": mutation_note})

        # Case-specific structural audits (wired via CASE_STRUCTURE_AUDITS table).
        _run_case_structure_audits(case, zip_bytes, checks)

        return checks

    # ---- reader operations (normalized outcomes, never exception wording) ----

    def op_list(self, zip_bytes, case):
        """'listed-count-matches-entries' is a claim, so the count is verified:
        listing succeeds only when the reader's entry count equals the declared
        limits.entryCount."""
        try:
            with self._open(zip_bytes, case) as zf:
                entry_count = len(zf.infolist())
        except NotImplementedError:
            return "list-fails", {}, "open"
        except Exception:
            return "list-fails", {}, "open"
        details = {"entryCount": entry_count, "declaredEntryCount": case["limits"]["entryCount"]}
        if entry_count != case["limits"]["entryCount"]:
            return "list-fails", details, "list"
        return "list-succeeds", details, None

    def _read_all_entries(self, zf, case, infos, budget, crc_token):
        """Reads every file entry with known content by ordinal; returns the
        aggregate normalized read outcome. Shared by the read-entry and
        integrity-check operations so every byte is streamed and bounded.
        crc_token is the normalized token a CRC-32 rejection maps to for the
        calling operation ('read-entry-fails' vs 'crc-mismatch-rejected')."""
        counter = {"read": 0}
        details = {"entriesRead": 0, "hashMatches": 0}
        saw_mismatch = False
        saw_unsupported = False
        saw_crc_reject = False
        saw_failure = False
        for entry in case["entries"]:
            if entry["kind"] != "file" or entry.get("contentSha256") is None:
                continue
            if entry["ordinal"] >= len(infos):
                saw_failure = True
                continue
            info = infos[entry["ordinal"]]
            try:
                with zf.open(info) as stream:
                    data = self._read_stream(stream, budget, counter)
            except NotImplementedError:
                saw_unsupported = True
                continue
            except zipfile.BadZipFile as exc:
                if "CRC" in str(exc):
                    saw_crc_reject = True
                else:
                    saw_failure = True
                continue
            except Exception:
                saw_failure = True
                continue
            details["entriesRead"] += 1
            if entry.get("contentSize") is not None and len(data) != entry["contentSize"]:
                saw_mismatch = True
            elif sha256_hex(data) == entry["contentSha256"]:
                details["hashMatches"] += 1
            else:
                saw_mismatch = True
        details["bytesRead"] = counter["read"]
        if saw_unsupported:
            return "unsupported-method-rejected", details, "per-entry"
        if saw_crc_reject:
            return crc_token, details, "per-entry"
        if saw_failure:
            return "read-entry-fails", details, "per-entry"
        if saw_mismatch:
            return "read-entry-returns-unverified-bytes", details, None
        return "read-entry-content-matches", details, None

    def op_read_entry(self, zip_bytes, case, budget):
        try:
            with self._open(zip_bytes, case) as zf:
                infos = zf.infolist()
                return self._read_all_entries(zf, case, infos, budget,
                                              crc_token="read-entry-fails")
        except VerificationError:
            raise
        except NotImplementedError:
            return "read-entry-fails", {}, "open"
        except Exception:
            return "read-entry-fails", {}, "open"

    def op_integrity_check(self, zip_bytes, case, budget):
        """Integrity via bounded streams: Python's reader verifies CRC-32 while
        streaming, so a CRC lie surfaces as a rejection, not a silent pass.
        When the fixture declares a CRC mutation and the reader streams every
        entry without rejecting it, the honest normalized outcome is that the
        CRC lie went undetected ('crc-mismatch-unchecked'), not a clean pass:
        Python verifies against the central-directory value and never consults
        a patched local-header CRC."""
        try:
            with self._open(zip_bytes, case) as zf:
                infos = zf.infolist()
                outcome, details, stage = self._read_all_entries(
                    zf, case, infos, budget, crc_token="crc-mismatch-rejected")
        except VerificationError:
            raise
        except NotImplementedError:
            return "unsupported-method-rejected", {}, "open"
        except Exception:
            return "integrity-fails", {}, "open"
        if outcome in ("read-entry-fails", "read-entry-returns-unverified-bytes"):
            return "integrity-fails", details, "per-entry"
        if outcome == "read-entry-content-matches":
            if any("crc" in mutation["code"] for mutation in case["mutations"]):
                return "crc-mismatch-unchecked", details, None
            return "integrity-passes", details, None
        return outcome, details, stage

    @staticmethod
    def _unsafe_extract_names(infos):
        """Independent name-safety scan of the Archive itself (never the JSON
        metadata): absolute paths, parent traversal, NUL bytes, backslashes,
        and Windows drive letters make extraction unsafe on ordinary hosts."""
        for info in infos:
            name = info.filename
            if (name.startswith("/") or name.startswith("\\")
                    or "\x00" in name
                    or re.search(r"(^|[\\/])\.\.([\\/]|$)", name)
                    or re.match(r"^[A-Za-z]:", name)):
                return name
        return None

    def op_extract(self, zip_bytes, case, budget):
        """Real extraction for safe valid controls only, into a fresh owned
        directory. The classification field alone is never trusted: extraction
        additionally requires an empty mutation list, independently safe entry
        names, and a declared expansion within budget. Every byte is written
        through the bounded reader, so no zip bomb can expand unbounded."""
        counter = {"read": 0}
        try:
            with self._open(zip_bytes, case) as zf:
                infos = zf.infolist()

                # Independent safety derivation (the JSON is not hash-bound).
                if case["mutations"]:
                    # Defence in depth, currently unexercised: no `valid` fixture
                    # in the published catalogue carries mutations, and every
                    # mutated case is malformed or policy-sensitive, so the
                    # classification gate below declines it first. The 7-Zip
                    # adapter also declines them — it extracts seven unmutated
                    # valid controls, plus the healthy siblings of two
                    # mixed-methods cases, and never a mutated payload. See
                    # docs/archive-test-suites.md.
                    return ("not-run", {"reason": "fixture declares mutations; "
                                       "extraction is for safe controls only"}, None)
                unsafe = self._unsafe_extract_names(infos)
                if unsafe is not None:
                    return ("not-run", {"reason": "unsafe entry name '%s'" % unsafe,
                                       "declaredSafe": False}, None)
                declared_total = sum(info.file_size for info in infos if not info.is_dir())
                if declared_total > budget:
                    return ("not-run", {"reason": "declared expansion %d exceeds the "
                                       "budget %d" % (declared_total, budget)}, None)

                extracted_root = os.path.realpath(tempfile.mkdtemp(prefix="atc-extract-"))
                entries_by_ordinal = {entry["ordinal"]: entry for entry in case["entries"]}
                try:
                    for ordinal, info in enumerate(infos):
                        target = os.path.join(extracted_root, *info.filename.split("/"))
                        if os.path.commonpath([os.path.realpath(target), extracted_root]) != extracted_root:
                            raise VerificationError(
                                "extract-containment",
                                "extraction target '%s' escapes the owned root"
                                % info.filename)
                        if info.is_dir():
                            os.makedirs(target, exist_ok=True)
                            continue
                        parent = os.path.dirname(target)
                        if parent:
                            os.makedirs(parent, exist_ok=True)
                        try:
                            with zf.open(info) as stream:
                                data = self._read_stream(stream, budget, counter)
                        except NotImplementedError:
                            # A codec this reader cannot implement is rejected
                            # outright (#930), never a generic extraction failure.
                            return "unsupported-method-rejected", {"ordinal": ordinal}, "extract"
                        entry = entries_by_ordinal.get(ordinal)
                        if entry is not None and entry.get("contentSha256") is not None \
                                and sha256_hex(data) != entry["contentSha256"]:
                            return "extract-fails", {"ordinal": ordinal}, "extract"
                        if entry is not None and entry.get("contentSha256") is None \
                                and not info.is_dir():
                            return ("not-run", {"reason": "no declared content hash "
                                        "for Archive member %d" % ordinal}, None)
                        with open(target, "wb") as handle:
                            handle.write(data)
                finally:
                    shutil.rmtree(extracted_root, ignore_errors=True)

                file_entries = [entry for entry in case["entries"] if entry["kind"] == "file"]
                file_infos = [info for info in infos if not info.is_dir()]
                if len(file_infos) != len(file_entries):
                    return "extract-fails", {"extractedFiles": len(file_infos)}, "extract"
                return "extract-succeeds", {"extractedFiles": len(file_infos),
                                            "bytesRead": counter["read"]}, None
        except VerificationError:
            raise
        except Exception:
            return "extract-fails", {}, "extract"

    # ---- expectation matching ----

    @staticmethod
    def _require_declared_content_hashes(case):
        """Every sidecar record that claims to be a file must declare a content hash.

        Cheap pre-flight only. The schema makes ``contentSha256`` optional, so a
        publisher can omit it; the operations that claim to have verified content
        would then verify nothing. Directory entries legitimately carry no content
        and are unaffected. This is not sufficient on its own — a publisher can
        relabel a real file as a directory — so
        :meth:`_require_content_verifiable` binds the same requirement to the
        Archive itself."""
        for entry in case["entries"]:
            if entry["kind"] != "file":
                continue
            if entry.get("contentSha256") is None:
                raise VerificationError(
                    "expectation-content",
                    "Expectation File for Case Key '%s' omits contentSha256 for file "
                    "entry at ordinal %d, so its content cannot be verified; the "
                    "Expectation File must declare a content hash for every file entry"
                    % (case["caseKey"], entry["ordinal"]),
                    stage="expectation")

    def _archive_members(self, zip_bytes):
        """The Archive's own member list, used to bind sidecar claims to reality.

        Returns ``None`` when the Archive cannot be opened. A deliberately
        truncated or corrupt Archive is the operations' business — they already
        report the honest rejection for it — so this supplementary binding check
        stands aside rather than pre-empting them with its own failure."""
        try:
            with self._open(zip_bytes) as zf:
                return zf.infolist()
        except Exception:
            return None

    @staticmethod
    def _require_content_verifiable(case, infos, check):
        """Bind the content-hash requirement to the Archive, not just the sidecar.

        ``kind`` and ``contentSha256`` are sidecar claims; the bytes that get
        verified are the Archive's members. Nothing else ties the two together, so
        a publisher could label a real file member as a ``directory`` (legitimately
        hash-free), put the hash-bearing ``file`` record on a directory member, and
        have ``extract`` write the real content while reporting ``extract-succeeds``
        and ``read-entry`` report ``content-matches`` having read nothing.

        So for every Archive member that is not a directory, the sidecar must carry
        a record at that exact ordinal with ``kind == "file"`` and a declared hash.
        A directory member may carry a ``file`` record — that is what makes the
        counts balance in the relabelling attack — so the rule is driven by the
        Archive, not the sidecar. Sidecar records the reader cannot reach are
        deliberately not constrained (REQ-212: an unverifiable outcome is not a
        passing verification)."""
        by_ordinal = {}
        for entry in case["entries"]:
            by_ordinal.setdefault(entry["ordinal"], entry)

        for ordinal, info in enumerate(infos):
            if info.is_dir():
                continue
            entry = by_ordinal.get(ordinal)
            if entry is None:
                # Count and ordinal coverage belong to the `list` operation, which
                # compares the reader's own member count against the declared
                # entryCount. Refusing here as well would pre-empt `list` and
                # discard its recorded outcome, so this check stays out of it.
                continue
            if entry.get("kind") != "file":
                raise VerificationError(
                    check,
                    "Expectation File for Case Key '%s' labels Archive file member "
                    "%d ('%s') as kind '%s'; content verification requires a 'file' "
                    "record with a declared contentSha256 at that ordinal"
                    % (case["caseKey"], ordinal, info.filename, entry.get("kind")),
                    stage="expectation")
            if entry.get("contentSha256") is None:
                raise VerificationError(
                    check,
                    "Expectation File for Case Key '%s' omits contentSha256 for "
                    "Archive file member %d ('%s'), so its content cannot be verified"
                    % (case["caseKey"], ordinal, info.filename),
                    stage="expectation")

    def applicable_expectations(self, case, zip_bytes=None):
        """Validate the Expectation File — operation coverage and content-hash
        completeness — then select platform-applicable expectations for this host
        (or those with no platform mark)."""
        self._require_declared_content_hashes(case)
        if zip_bytes is not None:
            infos = self._archive_members(zip_bytes)
            if infos is not None:
                self._require_content_verifiable(case, infos, "expectation-content")
        declared_operations = {expectation["operation"]
                               for expectation in case["expectations"]}
        missing_operations = [operation for operation in OPERATIONS
                              if operation not in declared_operations]
        if missing_operations:
            raise VerificationError(
                "expectation",
                "Expectation File for Case Key '%s' is missing operation record(s): %s"
                % (case["caseKey"], ", ".join(missing_operations)),
                stage="expectation")

        applicable = {}
        inapplicable = {}
        for expectation in case["expectations"]:
            platform = expectation.get("platform")
            operation = expectation["operation"]
            if platform is not None and platform not in self.platforms:
                inapplicable.setdefault(operation, set()).add(platform)
                continue
            applicable.setdefault(operation, []).append(expectation)

        # A platform-scoped Case Key (e.g. a Windows-only path case) legitimately has every
        # record marked for a platform this host is not, and verifying it off-platform is a
        # skip, not a pass. What must never happen is a Case Key with no platform scope at
        # all being marked inapplicable wholesale: that is a fixture claiming to be verified
        # while every operation reports "not-run". So a record only counts as a hole when it
        # has no platform mark of its own and another record for the same operation carries
        # the only applicable mark.
        unscoped = any(expectation.get("platform") is None
                       for expectation in case["expectations"])
        if unscoped:
            shadowed = [operation for operation in OPERATIONS
                        if operation not in applicable and operation in inapplicable]
            if shadowed:
                detail = ", ".join(
                    "%s (only records are marked for %s)"
                    % (operation, "/".join(sorted(inapplicable[operation])))
                    for operation in shadowed)
                raise VerificationError(
                    "expectation",
                    "Expectation File for Case Key '%s' has an unscoped record but leaves "
                    "operation(s) with no applicable expectation on this host, so they could "
                    "only be reported 'not-run': %s" % (case["caseKey"], detail),
                    stage="expectation")
        return applicable

    @staticmethod
    def outcome_allowed(observed, operation, expectations):
        allowed = set()
        for expectation in expectations:
            allowed.update(expectation["allowedOutcomes"])
        candidates = {observed}
        if observed == FAILURE_TOKENS[operation]:
            candidates.add("operation-fails")
        candidates.update(token for token, canonical in SUCCESS_ALIASES.items()
                          if canonical == observed)
        return bool(candidates & allowed), sorted(allowed)

    @staticmethod
    def _not_run(operation, reason, invariants=None):
        return {"operation": operation, "normalizedOutcome": "not-run",
                "failureStage": None, "details": {}, "status": "not-run",
                "reason": reason, "invariantsChecked": invariants or []}

    # ---- driver ----

    def verify(self):
        self.started = time.monotonic() - self.schema_validation_elapsed
        result = {
            "fixtureId": None,
            "caseKey": None,
            "adapter": "python-zipfile",
            "adapterVersion": "%s %s" % (sys.implementation.name, sys.version.split()[0]),
            "operations": [],
            "structureChecks": [],
            "status": "fail",
            "failure": None,
        }
        try:
            # Fixed on-disk budget pre-checks (REQ-213) BEFORE reading fixture bytes:
            # 1. Archive on-disk size: enforce fixed 16 MiB ceiling. A forged
            # archive.physicalSize in metadata cannot increase this hard limit.
            zip_size = os.path.getsize(self.zip_path)
            if zip_size > MAX_ARCHIVE_PHYSICAL_BYTES:
                raise VerificationError(
                    "archive-size-sha",
                    "published Archive is %d bytes on disk, over the 16 MiB physical "
                    "budget" % zip_size)

            # 2. Expectation File on-disk size (REQ-213: <= 1 MiB) before parsing.
            json_size = os.path.getsize(self.json_path)
            if json_size > MAX_JSON_BYTES:
                raise VerificationError(
                    "json-bytes-budget",
                    "Expectation File is %d bytes on disk, over the 1 MiB budget"
                    % json_size)

            with open(self.json_path, "rb") as handle:
                raw_json = handle.read(MAX_JSON_BYTES + 1)
            if len(raw_json) > MAX_JSON_BYTES:
                raise VerificationError(
                    "json-bytes-budget",
                    "Expectation File exceeds the 1 MiB budget")
            self.schema_snapshot_matches = (
                (self.schema_hashes or {}).get(self.json_path) == sha256_hex(raw_json))
            result["expectationFileSha256"] = sha256_hex(raw_json)

            case = parse_json_strict(raw_json.decode("utf-8"))
            result["fixtureId"] = case.get("fixtureId")
            result["caseKey"] = case.get("caseKey")

            # Validate metadata budgets BEFORE opening/reading Archive bytes!
            self._validate_case_budgets(case)

            with open(self.zip_path, "rb") as handle:
                zip_bytes = handle.read(MAX_ARCHIVE_PHYSICAL_BYTES + 1)
            if len(zip_bytes) > MAX_ARCHIVE_PHYSICAL_BYTES:
                raise VerificationError(
                    "archive-size-sha",
                    "published Archive exceeds the 16 MiB physical budget")
            result["archiveSha256"] = sha256_hex(zip_bytes)

            raw_deadline = case.get("limits", {}).get("deadlineSeconds", MAX_DEADLINE_SECONDS)
            deadline = min(raw_deadline if isinstance(raw_deadline, int) and raw_deadline > 0 else MAX_DEADLINE_SECONDS,
                           MAX_DEADLINE_SECONDS)
            self._check_deadline(deadline)
            result["structureChecks"] = self.verify_structure(case, zip_bytes)

            classification = case.get("classification")
            raw_budget = case.get("limits", {}).get("expandedBytesBudget", MAX_EXPANDED_BYTES_BUDGET)
            budget = min(raw_budget if isinstance(raw_budget, int) and raw_budget >= 0 else MAX_EXPANDED_BYTES_BUDGET,
                         MAX_EXPANDED_BYTES_BUDGET)
            expectations = self.applicable_expectations(case, zip_bytes)
            adapter_check_actions = {
                check["action"] for check in case.get("adapterChecks", [])
                if check["adapter"] == "python-zipfile"
            }
            adapter_check_outcomes = {}
            ops = []

            runners = {
                "list": lambda: self.op_list(zip_bytes, case),
                "read-entry": lambda: self.op_read_entry(zip_bytes, case, budget),
                "integrity-check": lambda: self.op_integrity_check(zip_bytes, case, budget),
            }
            for operation, run in runners.items():
                if operation not in expectations and operation not in adapter_check_actions:
                    # A profile that lacks an operation records that fact rather
                    # than claiming success (REQ-212: not-run is not a pass).
                    ops.append(self._not_run(operation, "no expectation record"))
                    continue
                observed, details, stage = run()
                if operation in expectations:
                    self._record_operation(ops, operation, observed, details, stage,
                                           expectations[operation], case,
                                           result["structureChecks"])
                else:
                    ops.append(self._not_run(operation, "no expectation record"))
                if operation in adapter_check_actions:
                    adapter_check_outcomes[operation] = observed
                self._check_deadline(deadline)

            if classification == "valid":
                if "extract" in expectations or "extract" in adapter_check_actions:
                    observed, details, stage = self.op_extract(zip_bytes, case, budget)
                    if "extract" in expectations:
                        self._record_operation(ops, "extract", observed, details, stage,
                                               expectations["extract"], case,
                                               result["structureChecks"])
                    else:
                        ops.append(self._not_run("extract", "no expectation record"))
                    if "extract" in adapter_check_actions:
                        adapter_check_outcomes["extract"] = observed
                else:
                    ops.append(self._not_run("extract", "no expectation record"))
            else:
                # Ticket #845 step 8: policy-sensitive and malformed fixtures are
                # never extracted on ordinary hosts; extract stays not-run and no
                # containment claim is made from metadata inspection.
                extract_expectations = expectations.get("extract")
                extract_invariants = []
                if extract_expectations:
                    extract_invariants = expectation_items(extract_expectations,
                                                           "invariants")
                    self._assert_invariants(extract_invariants, "extract", "not-run",
                                            {}, case, result["structureChecks"])
                ops.append(self._not_run("extract", "extraction not exercised for "
                                         "%s fixtures on ordinary hosts" % classification,
                                         extract_invariants))
            self._check_deadline(deadline)

            result["operations"] = ops
            if adapter_check_outcomes:
                result["adapterCheckOutcomes"] = adapter_check_outcomes
            result["bytesRead"] = self.bytes_read
            result["subprocessCount"] = self.subprocess_count
            if not expectations:
                platforms = sorted({
                    expectation["platform"]
                    for expectation in case["expectations"]
                    if expectation.get("platform") is not None
                })
                result["status"] = "skipped"
                result["skipReason"] = (
                    "no operation expectations apply on this host; fixture is scoped to "
                    + ", ".join(platforms))
            else:
                result["status"] = (
                    "fail" if any(op["status"] == "fail" for op in ops) else "pass")
        except VerificationError as exc:
            result["failure"] = {"check": exc.check, "stage": exc.stage, "message": str(exc)}
            result["bytesRead"] = self.bytes_read
            result["subprocessCount"] = self.subprocess_count
            result["status"] = "fail"
        except Exception as exc:  # malformed oracle: the verifier must fail loudly
            result["failure"] = {"check": "oracle", "stage": "structure",
                                 "message": "unverifiable Expectation File: %s" % exc}
            result["bytesRead"] = self.bytes_read
            result["subprocessCount"] = self.subprocess_count
            result["status"] = "fail"
        return result

    def _record_operation(self, ops, operation, observed, details, stage, expectations,
                          case, structure_checks):
        invariants = expectation_items(expectations, "invariants")
        self._assert_invariants(invariants, operation, observed, details, case,
                                structure_checks)
        allowed, vocabulary = self.outcome_allowed(observed, operation, expectations)
        if allowed:
            self._assert_failure_stage(operation, observed, stage, expectations)
        record = {
            "operation": operation,
            "normalizedOutcome": observed,
            "failureStage": stage,
            "details": details,
            "allowedOutcomes": vocabulary,
            "invariantsChecked": invariants,
            "status": "pass" if allowed else "fail",
        }
        if not allowed:
            record["reason"] = ("observed outcome '%s' is outside the allowed outcomes"
                                % observed)
        ops.append(record)

    # ---- invariant and failure-stage enforcement (REQ-212, ticket #1025) ----

    def _assert_invariants(self, invariants, operation, observed, details, case,
                           structure_checks):
        """Every collected invariant is asserted against observed evidence and
        the structure audits that already ran; an unsatisfied or unverifiable
        invariant fails the fixture with the invariant named — never a
        decorative label (REQ-212, ticket #1025)."""
        if not invariants:
            return
        file_count = len([entry for entry in case.get("entries", [])
                          if entry["kind"] == "file"])
        budget = case.get("limits", {}).get("expandedBytesBudget")
        mutations = case.get("mutations") or []
        for token in invariants:
            self._assert_one_invariant(token, operation, observed, details,
                                       file_count, budget, mutations,
                                       structure_checks)

    def _assert_one_invariant(self, token, operation, observed, details, file_count,
                              budget, mutations, structure_checks):
        predicate = LISTED_COUNT_PREDICATE.match(token)
        if predicate:
            self._assert_listed_count(token, details, predicate.group(1))
            return
        if token in ("no-partial-writes", "extracted-bytes-match-content-hashes",
                     "payload-bytes-unchanged"):
            self._assert_write_completeness(token, operation, observed, details,
                                            file_count)
            return
        if token == "no-allocation-from-declared-sizes":
            # Ops record bytesRead only when bytes were streamed; a list
            # operation records none and the claim is vacuously satisfied
            # (the generator emits this token on list expectations too).
            read = details.get("bytesRead")
            if budget is not None and read is not None and read > budget:
                self._invariant_failure(token, "reader streamed %d bytes over the "
                                        "declared %d-byte budget" % (read, budget))
            return
        if token == "no-files-created":
            # Extract-only vocabulary: on other operations the claim names no
            # observable output and is vacuously satisfied, so it asserts the
            # exact evidence the extract operation records.
            if operation == "extract":
                extracted = details.get("extractedFiles")
                if extracted is not None and extracted != 0:
                    self._invariant_failure(token, "extraction created %d output files"
                                            % extracted)
            return
        audit = STRUCTURAL_INVARIANT_CHECKS.get(token)
        if audit is not None:
            checks = {check["check"] for check in structure_checks}
            if audit not in checks:
                self._invariant_failure(token, "structural audit '%s' did not run "
                                        "and pass" % audit)
            if audit == "mutations" and not mutations:
                # The token asserts a mutation property of the Archive; a case
                # with no mutation records cannot satisfy it. Presence alone is
                # not evidence (REQ-212, ticket #1025).
                self._invariant_failure(token, "structural audit 'mutations' found "
                                        "no mutation evidence to assert against")
            return
        if token in POLICY_EXTRACT_INVARIANTS:
            if operation != "extract":
                # Extract-only vocabulary; on another operation the claim names
                # nothing the verifier observed and never passes silently.
                self._invariant_failure(token, "extraction-time invariant declared "
                                        "on the '%s' operation" % operation)
            if observed != "not-run":
                self._invariant_failure(token, "extraction was exercised; "
                                        "containment cannot be asserted")
            return
        raise VerificationError(
            "unverified-invariant",
            "invariant '%s' is not part of the verifier vocabulary; it can never "
            "pass silently (grow the vocabulary with an assertion)" % token,
            stage="operation")

    def _assert_listed_count(self, token, details, expected):
        entry_count = details.get("entryCount")
        if entry_count is None:
            # The list operation produced no count; a declared count claim can
            # never pass without evidence (REQ-212, #1025).
            self._invariant_failure(token, "no list evidence was collected")
            return
        if expected == "entry-count":
            declared = details.get("declaredEntryCount")
            if declared is not None and entry_count != declared:
                self._invariant_failure(token, "listed %d entries, declared %d"
                                        % (entry_count, declared))
        else:
            try:
                expected_count = int(expected)
            except ValueError:
                # The predicate's \d+ branch already guarantees digits; guard a
                # pathological token that sneaks past the regex.
                self._invariant_failure(token, "'%s' is not a bounded entry count"
                                        % expected)
            if entry_count != expected_count:
                self._invariant_failure(token, "listed %d entries, expected %s"
                                        % (entry_count, expected))

    def _assert_write_completeness(self, token, operation, observed, details, file_count):
        """Assert a write-completeness claim against the success evidence. The
        ops only return their canonical success token after proving these
        properties (op_extract requires extractedFiles == declared file entries;
        op_read_entry only succeeds on full content-hash matches), so the checks
        below are the backstop that fires if that guarantee regresses. These
        tokens also ride list expectations, on which no entry-read evidence is
        recorded: nothing was written there, so they are vacuously satisfied."""
        success = OP_SUCCESS_TOKENS[operation]
        if observed != success:
            return
        if operation == "extract":
            extracted = details.get("extractedFiles")
            if extracted is not None and extracted != file_count:
                self._invariant_failure(token, "extracted %d of %d declared file entries"
                                        % (extracted, file_count))
            return
        entries_read = details.get("entriesRead")
        if not entries_read:
            return
        matched = details.get("hashMatches", 0)
        if matched != entries_read:
            self._invariant_failure(
                token, "only %d of %d read entries matched their content hashes"
                % (matched, entries_read))

    @staticmethod
    def _invariant_failure(token, detail):
        raise VerificationError("invariant",
                                "invariant '%s' not satisfied: %s" % (token, detail),
                                stage="operation")

    @staticmethod
    def _assert_failure_stage(operation, observed, stage, expectations):
        """When the observed outcome is a staged failure (the operation's
        failure token or a codec rejection the generator pairs with stages), its
        expectations must declare failure stages containing the observed stage;
        an absent declaration or prohibited stage fails the fixture with the
        expectation quoted (REQ-212, ticket #1025).

        Stages bind per profile, not across the whole operation. A multi-profile
        Expectation File (e.g. an archive whose members use different codecs) has
        one record per profile, and only the records that actually allow
        `observed` govern it — unioning stages over every profile would let a
        sibling profile's declaration mask a record that declares nothing.
        """
        if observed not in STAGE_CHECKED_OUTCOMES[operation]:
            return

        governing = [expectation for expectation in expectations
                     if observed in (expectation.get("allowedOutcomes") or [])]
        if not governing:
            governing = list(expectations)

        for expectation in governing:
            profile = expectation.get("profile", "?")
            declared = sorted(expectation.get("failureStages") or [])
            if not declared:
                raise VerificationError(
                    "failure-stage",
                    "observed failure '%s' for operation '%s' has no declared failure "
                    "stages in expectation %s[%s]"
                    % (observed, operation, operation, profile),
                    stage="operation")
            normalized = CANONICAL_FAILURE_STAGES.get(stage, stage)
            if stage not in declared and normalized not in declared:
                raise VerificationError(
                    "failure-stage",
                    "observed failure stage '%s' is outside the allowed stages %s for "
                    "expectation %s[%s]" % (stage, declared, operation, profile),
                    stage="operation")


def verify_orphan_hidden(case, zip_bytes):
    """Orphan hidden LFH audit (ticket #869, ZipDiff c1): a valid stored LFH for
    hidden.sh at offset 0 with no CDH; the central directory still indexes only
    the visible entries at shifted offsets. Returns a detail note on success."""
    import binascii
    import struct

    def need(length, what):
        if len(zip_bytes) < length:
            raise VerificationError("orphan-hidden", "archive too small for %s" % what)

    need(30, "a hidden LFH")
    if zip_bytes[0:4] != b"PK\x03\x04":
        raise VerificationError("orphan-hidden", "offset 0 is not a local file header")
    flags = struct.unpack_from("<H", zip_bytes, 6)[0]
    method = struct.unpack_from("<H", zip_bytes, 8)[0]
    crc = struct.unpack_from("<I", zip_bytes, 14)[0]
    name_len = struct.unpack_from("<H", zip_bytes, 26)[0]
    extra_len = struct.unpack_from("<H", zip_bytes, 28)[0]
    if flags != 0:
        raise VerificationError("orphan-hidden", "hidden entry flags are 0x%04x, expected 0" % flags)
    if method != 0:
        raise VerificationError("orphan-hidden", "hidden entry method is %d, expected stored (0)" % method)
    if extra_len != 0:
        raise VerificationError("orphan-hidden", "hidden entry extra length is %d, expected 0" % extra_len)
    need(30 + name_len, "the hidden name")
    name_bytes = zip_bytes[30:30 + name_len]
    if name_bytes != b"hidden.sh":
        raise VerificationError("orphan-hidden", "hidden name is %r, expected b'hidden.sh'" % name_bytes)
    comp_size, uncomp_size = struct.unpack_from("<II", zip_bytes, 18)
    if comp_size != uncomp_size:
        raise VerificationError("orphan-hidden", "hidden stored sizes disagree: %d vs %d" % (comp_size, uncomp_size))
    hidden_length = 30 + name_len + comp_size
    need(hidden_length, "the hidden payload")
    payload = zip_bytes[30 + name_len:30 + name_len + comp_size]
    if len(payload) != comp_size:
        raise VerificationError("orphan-hidden", "hidden payload truncated")
    if (binascii.crc32(payload) & 0xFFFFFFFF) != crc:
        raise VerificationError("orphan-hidden", "hidden CRC32 0x%08x does not match the payload" % crc)

    mutations = case.get("mutations") or []
    declared = mutations[0].get("declaredValue") if mutations else None
    if not declared or "hidden-lfh-offset=0" not in declared:
        raise VerificationError("orphan-hidden", "mutation record must declare hidden-lfh-offset=0")
    if ("hidden-name-hex=%s" % name_bytes.hex()) not in declared:
        raise VerificationError("orphan-hidden", "mutation record must declare the hidden raw name bytes")
    if ("hidden-payload-sha256=%s" % sha256_hex(payload)) not in declared:
        raise VerificationError("orphan-hidden", "mutation record must declare the hidden payload hash")

    # Pinned to the comment-free valid-deflate control: the EOCD is the final 22
    # bytes, located by length, never by signature search (signature-like payload
    # bytes are data). A future control with a comment must move this case to a
    # length-declared EOCD lookup instead of changing this offset.
    need(22, "an EOCD record")
    if zip_bytes[-22:-18] != b"PK\x05\x06":
        raise VerificationError("orphan-hidden", "EOCD signature missing at the expected offset")
    this_count, total_count, cd_size, cd_offset = struct.unpack_from("<HHII", zip_bytes, len(zip_bytes) - 22 + 8)
    if this_count != total_count or total_count != len(case["entries"]):
        raise VerificationError("orphan-hidden",
                                "EOCD counts %d/%d do not match the %d visible entries"
                                % (this_count, total_count, len(case["entries"])))
    if cd_offset + 46 > len(zip_bytes) or zip_bytes[cd_offset:cd_offset + 4] != b"PK\x01\x02":
        raise VerificationError("orphan-hidden", "central directory does not start at the declared offset %d" % cd_offset)
    # Every CD-declared visible must point at a genuine LFH; the hidden offset
    # must not be indexed (that non-membership is the orphan). A naive full
    # signature scan is deliberately avoided: stored payloads may legally contain
    # signature-like bytes that are data, not headers.
    cursor = cd_offset
    seen_local_offsets = set()
    for _ in case["entries"]:
        if cursor + 46 > len(zip_bytes) or zip_bytes[cursor:cursor + 4] != b"PK\x01\x02":
            raise VerificationError("orphan-hidden", "central directory entry missing at offset %d" % cursor)
        name_length, extra_length, comment_length = struct.unpack_from("<HHH", zip_bytes, cursor + 28)
        local_offset = struct.unpack_from("<I", zip_bytes, cursor + 42)[0]
        if local_offset + 4 > len(zip_bytes) or zip_bytes[local_offset:local_offset + 4] != b"PK\x03\x04":
            raise VerificationError("orphan-hidden", "visible LFH missing at the declared offset %d" % local_offset)
        seen_local_offsets.add(local_offset)
        cursor += 46 + name_length + extra_length + comment_length
    if 0 in seen_local_offsets:
        raise VerificationError("orphan-hidden", "offset 0 is indexed by the central directory")
    if hidden_length not in seen_local_offsets:
        raise VerificationError("orphan-hidden",
                                "no visible LFH at the hidden length %d; shifts not applied"
                                % hidden_length)
    # CD-driven readers list only the visible entries; the hidden name is absent.
    with zipfile.ZipFile(io.BytesIO(zip_bytes)) as zf:
        names = [info.filename for info in zf.infolist()]
    if "hidden.sh" in names:
        raise VerificationError("orphan-hidden", "hidden.sh is indexed by the central directory")
    if len(names) != len(case["entries"]):
        raise VerificationError("orphan-hidden",
                                "central directory lists %d entries, expected %d visible entries"
                                % (len(names), len(case["entries"])))

    return "hidden=%d-bytes streaming-visible-only" % hidden_length


def verify_eocd_ambiguity(case, zip_bytes):
    """EOCD-selection audit (ticket #870): exactly two structurally complete
    central-directory/EOCD pairs select a.txt and b.bin respectively. The first
    EOCD's declared comment reaches EOF; Python's backward scan selects the
    trailing zero-comment shadow EOCD and reads b.bin."""
    import struct

    offsets = []
    cursor = 0
    while True:
        cursor = zip_bytes.find(b"PK\x05\x06", cursor)
        if cursor < 0:
            break
        offsets.append(cursor)
        cursor += 4
        if len(offsets) > 2:
            raise VerificationError("eocd-ambiguity",
                                    "expected exactly two EOCD signatures, found more")
    if len(offsets) != 2:
        raise VerificationError("eocd-ambiguity",
                                "expected exactly two EOCD signatures, found %d" % len(offsets))

    authentic_eocd, shadow_eocd = offsets
    if authentic_eocd >= shadow_eocd:
        raise VerificationError("eocd-ambiguity",
                                "the authentic EOCD must precede the shadow EOCD")

    def parse_pair(eocd_offset, label):
        if eocd_offset + 22 > len(zip_bytes):
            raise VerificationError("eocd-ambiguity", "%s EOCD is truncated" % label)
        disk, cd_disk, disk_entries, total_entries, cd_size, cd_offset, comment_length = \
            struct.unpack_from("<HHHHIIH", zip_bytes, eocd_offset + 4)
        if (disk, cd_disk, disk_entries, total_entries) != (0, 0, 1, 1):
            raise VerificationError("eocd-ambiguity",
                                    "%s EOCD fields are not single-disk one-entry values" % label)
        if cd_offset + cd_size != eocd_offset:
            raise VerificationError("eocd-ambiguity",
                                    "%s central directory does not end at its EOCD" % label)
        if cd_offset + 46 > len(zip_bytes) or zip_bytes[cd_offset:cd_offset + 4] != b"PK\x01\x02":
            raise VerificationError("eocd-ambiguity",
                                    "%s central header missing at offset %d" % (label, cd_offset))
        name_length, extra_length, entry_comment_length = struct.unpack_from("<HHH", zip_bytes, cd_offset + 28)
        if 46 + name_length + extra_length + entry_comment_length != cd_size:
            raise VerificationError("eocd-ambiguity",
                                    "%s central-directory size does not match its one header" % label)
        central_name = zip_bytes[cd_offset + 46:cd_offset + 46 + name_length]

        # The pair is only complete when its central entry references a genuine
        # local header carrying the same name and the same method/CRC/sizes.
        local_offset = struct.unpack_from("<I", zip_bytes, cd_offset + 42)[0]
        if local_offset + 30 > len(zip_bytes) or zip_bytes[local_offset:local_offset + 4] != b"PK\x03\x04":
            raise VerificationError("eocd-ambiguity",
                                    "%s central entry references no local header at offset %d"
                                    % (label, local_offset))
        local_name_length, local_extra_length = struct.unpack_from("<HH", zip_bytes, local_offset + 26)
        if zip_bytes[local_offset + 30:local_offset + 30 + local_name_length] != central_name:
            raise VerificationError("eocd-ambiguity",
                                    "%s local and central names disagree" % label)
        method = struct.unpack_from("<H", zip_bytes, local_offset + 8)[0]
        central_method = struct.unpack_from("<H", zip_bytes, cd_offset + 10)[0]
        crc, compressed_size = struct.unpack_from("<II", zip_bytes, local_offset + 14)
        central_crc, central_compressed = struct.unpack_from("<II", zip_bytes, cd_offset + 16)
        if (method, crc, compressed_size) != (central_method, central_crc, central_compressed):
            raise VerificationError("eocd-ambiguity",
                                    "%s local header disagrees with its central header" % label)
        data_offset = local_offset + 30 + local_name_length + local_extra_length
        if data_offset + compressed_size > len(zip_bytes):
            raise VerificationError("eocd-ambiguity",
                                    "%s payload runs past the end of the Archive" % label)
        try:
            name = central_name.decode("utf-8")
        except UnicodeDecodeError:
            raise VerificationError("eocd-ambiguity",
                                    "%s central name is not valid UTF-8" % label) from None
        if method == 0:
            # Stored payload: bind the pair to the sidecar's content hash so a
            # retargeted central header cannot masquerade as the named entry.
            # (Deflated controls never reach this pinned stored case.)
            payload = zip_bytes[data_offset:data_offset + compressed_size]
            sidecar = next((e for e in case["entries"] if e["readableName"] == name), None)
            if sidecar is None:
                raise VerificationError("eocd-ambiguity",
                                        "%s pair names entry %r missing from the sidecar"
                                        % (label, name))
            if sha256_hex(payload) != sidecar.get("contentSha256"):
                raise VerificationError("eocd-ambiguity",
                                        "%s pair payload does not match sidecar %r" % (label, name))
        return cd_offset, comment_length, name

    authentic_cd, authentic_comment, authentic_name = parse_pair(authentic_eocd, "authentic")
    shadow_cd, shadow_comment, shadow_name = parse_pair(shadow_eocd, "shadow")
    if authentic_eocd + 22 + authentic_comment != len(zip_bytes):
        raise VerificationError("eocd-ambiguity",
                                "authentic EOCD comment does not end at EOF")
    if shadow_comment != 0 or shadow_eocd + 22 != len(zip_bytes):
        raise VerificationError("eocd-ambiguity",
                                "shadow EOCD must have zero comment and end at EOF")
    if (authentic_name, shadow_name) != ("a.txt", "b.bin"):
        raise VerificationError("eocd-ambiguity",
                                "EOCD pairs select %r/%r, expected a.txt/b.bin"
                                % (authentic_name, shadow_name))

    mutations = [m for m in case.get("mutations", [])
                 if m.get("code") == "eocdr-ambiguity-comment"]
    if len(mutations) != 1:
        raise VerificationError("eocd-ambiguity",
                                "expected one eocdr-ambiguity-comment mutation record")
    declared = {}
    for token in mutations[0].get("declaredValue", "").split():
        if "=" in token:
            key, value = token.split("=", 1)
            declared[key] = value
    expected_offsets = {
        "authentic-eocd-offset": authentic_eocd,
        "authentic-comment-length": authentic_comment,
        "shadow-central-directory-offset": shadow_cd,
        "shadow-eocd-offset": shadow_eocd,
    }
    for key, value in expected_offsets.items():
        if declared.get(key) != str(value):
            raise VerificationError("eocd-ambiguity",
                                    "mutation %s is %r, expected %d"
                                    % (key, declared.get(key), value))

    with zipfile.ZipFile(io.BytesIO(zip_bytes)) as zf:
        infos = zf.infolist()
        if len(infos) != 1 or infos[0].filename != "b.bin":
            raise VerificationError("eocd-ambiguity",
                                    "Python zipfile must select only shadow entry b.bin")
        budget = case.get("limits", {}).get("expandedBytesBudget", MAX_EXPANDED_BYTES_BUDGET)
        chunks = []
        total = 0
        with zf.open(infos[0]) as stream:
            while True:
                chunk = stream.read(65536)
                if not chunk:
                    break
                total += len(chunk)
                if total > budget:
                    raise VerificationError("eocd-ambiguity",
                                            "shadow payload exceeds the expanded-bytes budget")
                chunks.append(chunk)
        shadow_bytes = b"".join(chunks)
    shadow_entry = next((entry for entry in case["entries"]
                         if entry["readableName"] == "b.bin"), None)
    if shadow_entry is None or sha256_hex(shadow_bytes) != shadow_entry.get("contentSha256"):
        raise VerificationError("eocd-ambiguity",
                                "Python zipfile shadow payload does not match b.bin")

    return ("authentic-eocd=%d authentic-cd=%d shadow-eocd=%d shadow-cd=%d "
            "python-selects=b.bin" %
            (authentic_eocd, authentic_cd, shadow_eocd, shadow_cd))


def verify_zip64_locator_ambiguity(case, zip_bytes):
    """Re-derive the fake Zip64 structure from the Archive bytes (#1280).

    The authentic EOCD is fixed by the control's trailing comment length. The
    declared 32-bit directory size and central-header comment then locate the
    decoy records, which must form a plausible Zip64 directory and locator at
    the heuristic-sensitive positions immediately before the authentic EOCD.
    """
    import struct

    check = "zip64-locator-ambiguity"
    archive_comment = ZIP64_LOCATOR_AMBIGUITY_ARCHIVE_COMMENT
    eocd_offset = len(zip_bytes) - len(archive_comment) - ZIP_EOCD_FIXED_SIZE
    if eocd_offset < 0 or zip_bytes[eocd_offset:eocd_offset + 4] != b"PK\x05\x06":
        raise VerificationError(check, "length-anchored EOCD signature is missing")
    if zip_bytes[eocd_offset + ZIP_EOCD_FIXED_SIZE:] != archive_comment:
        raise VerificationError(check, "the authentic Archive comment bytes changed")

    disk, cd_disk, disk_entries, total_entries, cd_size, cd_offset, archive_comment_length = \
        struct.unpack_from("<HHHHIIH", zip_bytes, eocd_offset + 4)
    if (disk, cd_disk, disk_entries, total_entries) != (0, 0, 1, 1):
        raise VerificationError(check, "authentic EOCD must declare one single-disk entry")
    if archive_comment_length != len(archive_comment):
        raise VerificationError(check, "authentic EOCD comment length changed")
    if cd_size != 0xFFFF or cd_offset + cd_size != eocd_offset:
        raise VerificationError(check, "authentic EOCD no longer declares the 0xffff directory")
    if (cd_offset + ZIP_CENTRAL_HEADER_FIXED_SIZE > eocd_offset
            or zip_bytes[cd_offset:cd_offset + 4] != b"PK\x01\x02"):
        raise VerificationError(check, "authentic central header is missing")

    name_length, extra_length, comment_length = struct.unpack_from(
        "<HHH", zip_bytes, cd_offset + 28)
    comment_offset = cd_offset + ZIP_CENTRAL_HEADER_FIXED_SIZE + name_length + extra_length
    name_offset = cd_offset + ZIP_CENTRAL_HEADER_FIXED_SIZE
    if (name_length != len(b"note.txt")
            or zip_bytes[name_offset:name_offset + name_length] != b"note.txt"
            or extra_length != 0
            or comment_length != cd_size - ZIP_CENTRAL_HEADER_FIXED_SIZE - name_length - extra_length
            or comment_offset + comment_length != eocd_offset):
        raise VerificationError(check, "the authentic central-header comment is not length-anchored")

    local_offset = struct.unpack_from("<I", zip_bytes, cd_offset + 42)[0]
    if (local_offset + ZIP_LOCAL_HEADER_FIXED_SIZE > cd_offset
            or zip_bytes[local_offset:local_offset + 4] != b"PK\x03\x04"):
        raise VerificationError(check, "authentic local header is missing before the central directory")
    local_name_length, local_extra_length = struct.unpack_from(
        "<HH", zip_bytes, local_offset + 26)
    local_name_offset = local_offset + ZIP_LOCAL_HEADER_FIXED_SIZE
    if (local_name_length != len(b"note.txt")
            or zip_bytes[local_name_offset:local_name_offset + local_name_length] != b"note.txt"
            or local_extra_length != 0):
        raise VerificationError(check, "authentic local name is not note.txt")
    if zip_bytes[local_name_offset:local_name_offset + local_name_length] != \
            zip_bytes[name_offset:name_offset + name_length]:
        raise VerificationError(check, "authentic local and central names disagree")

    fake_locator_offset = eocd_offset - ZIP64_LOCATOR_FIXED_SIZE
    fake_zip64_eocd_offset = fake_locator_offset - ZIP64_EOCD_FIXED_SIZE
    if fake_zip64_eocd_offset < comment_offset:
        raise VerificationError(check, "fake Zip64 locator is outside the central-header comment")
    locator_signature, locator_disk, locator_eocd_offset, disk_count = struct.unpack_from(
        "<IIQI", zip_bytes, fake_locator_offset)
    if (locator_signature != 0x07064B50 or locator_disk != 0
            or locator_eocd_offset != fake_zip64_eocd_offset or disk_count != 1):
        raise VerificationError(check, "fake Zip64 locator is not immediately before the authentic EOCD")

    (zip64_signature, zip64_size, zip64_version_made_by, zip64_version_needed,
     zip64_disk, zip64_cd_disk,
     zip64_disk_entries, zip64_total_entries, fake_cd_size, fake_cd_offset) = \
        struct.unpack_from("<IQHHIIQQQQ", zip_bytes, fake_zip64_eocd_offset)
    if (zip64_signature != 0x06064B50 or zip64_size != 44
            or zip64_version_made_by != ZIP64_VERSION
            or zip64_version_needed != ZIP64_VERSION
            or zip64_disk != 0 or zip64_cd_disk != 0
            or zip64_disk_entries != 1 or zip64_total_entries != 1
            or fake_cd_size < ZIP_CENTRAL_HEADER_FIXED_SIZE
            or fake_cd_offset < comment_offset
            or fake_cd_offset + fake_cd_size != fake_zip64_eocd_offset):
        raise VerificationError(check, "fake Zip64 EOCD does not describe a complete comment-local directory")

    if zip_bytes[fake_cd_offset:fake_cd_offset + 4] != b"PK\x01\x02":
        raise VerificationError(check, "fake central header is missing from the comment")
    fake_name_length, fake_extra_length, fake_comment_length = struct.unpack_from(
        "<HHH", zip_bytes, fake_cd_offset + 28)
    fake_version_needed = struct.unpack_from("<H", zip_bytes, fake_cd_offset + 6)[0]
    fake_disk_start = struct.unpack_from("<H", zip_bytes, fake_cd_offset + 34)[0]
    fake_local_offset = struct.unpack_from("<I", zip_bytes, fake_cd_offset + 42)[0]
    fake_name_start = fake_cd_offset + ZIP_CENTRAL_HEADER_FIXED_SIZE
    fake_name_end = fake_name_start + fake_name_length
    if (zip_bytes[fake_name_start:fake_name_end] != b"fake_file.txt"
            or fake_version_needed != 20 or fake_disk_start != 0
            or fake_extra_length != 0 or fake_comment_length != 0
            or fake_cd_size != ZIP_CENTRAL_HEADER_FIXED_SIZE + fake_name_length):
        raise VerificationError(check, "fake central header is not a complete single-disk decoy entry")
    if (fake_local_offset + ZIP_LOCAL_HEADER_FIXED_SIZE > fake_cd_offset
            or zip_bytes[fake_local_offset:fake_local_offset + 4] != b"PK\x03\x04"):
        raise VerificationError(check, "fake central header local-header offset does not resolve")
    fake_local_name_length, fake_local_extra_length = struct.unpack_from(
        "<HH", zip_bytes, fake_local_offset + 26)
    fake_local_data_offset = (fake_local_offset + ZIP_LOCAL_HEADER_FIXED_SIZE
                              + fake_local_name_length + fake_local_extra_length)
    fake_local_compressed_size = struct.unpack_from(
        "<I", zip_bytes, fake_local_offset + 18)[0]
    if (fake_local_data_offset > fake_cd_offset
            or fake_local_data_offset + fake_local_compressed_size > fake_cd_offset):
        raise VerificationError(check, "fake central header local-header record is incomplete")

    entries = case.get("entries", [])
    if len(entries) != 1 or entries[0].get("ordinal") != 0:
        raise VerificationError(check, "Expectation File must describe the authentic entry at ordinal 0")
    if (entries[0].get("readableName") != "note.txt"
            or entries[0].get("centralNameRaw") != b"note.txt".hex()):
        raise VerificationError(check, "Expectation File does not describe the authentic central name")
    if entries[0].get("localNameRaw") != b"note.txt".hex():
        raise VerificationError(check, "Expectation File local name does not match the authentic entry")

    mutations = [mutation for mutation in case.get("mutations", [])
                 if mutation.get("code") == "zip64-locator-ambiguity"]
    if (len(mutations) != 1 or mutations[0].get("structure") != "whole-archive"
            or mutations[0].get("offset") != cd_offset):
        raise VerificationError(check, "expected one whole-archive Zip64 ambiguity mutation")
    declared = {}
    for token in mutations[0].get("declaredValue", "").split():
        if "=" not in token:
            raise VerificationError(check, "mutation declaredValue token is malformed: %r" % token)
        key, value = token.split("=", 1)
        if key in declared:
            raise VerificationError(check, "mutation declaredValue repeats %s" % key)
        declared[key] = value
    expected_offsets = {
        "file-comment-offset": comment_offset,
        "file-comment-length": comment_length,
        "central-header-comment-length": comment_length,
        "fake-central-header-offset": fake_cd_offset,
        "fake-zip64-eocd-offset": fake_zip64_eocd_offset,
        "fake-zip64-locator-offset": fake_locator_offset,
        "central-directory-size": cd_size,
    }
    if set(declared) != set(expected_offsets):
        raise VerificationError(check, "mutation declaredValue keys do not match the Zip64 ambiguity structure")
    for key, value in expected_offsets.items():
        if declared.get(key) != str(value):
            raise VerificationError(check, "mutation %s is %r, expected %d"
                                    % (key, declared.get(key), value))

    return ("eocd=%d central-comment=%d+%d fake-central=%d "
            "fake-zip64-eocd=%d fake-locator=%d" %
            (eocd_offset, comment_offset, comment_length, fake_cd_offset,
             fake_zip64_eocd_offset, fake_locator_offset))


def verify_zip64_eocd_offset_disagreement(case, zip_bytes):
    """Audit the #1286 shared-offset disagreement and prove the classic EOCD
    still identifies the intact central directory."""
    import struct

    check = "zip64-eocd-offset-disagreement"
    if len(zip_bytes) < ZIP_EOCD_FIXED_SIZE + ZIP64_LOCATOR_FIXED_SIZE + ZIP64_EOCD_FIXED_SIZE:
        raise VerificationError(check, "Archive is too small for the EOCD, Zip64 locator, and Zip64 EOCD")

    eocd_offset = len(zip_bytes) - ZIP_EOCD_FIXED_SIZE
    if zip_bytes[eocd_offset:eocd_offset + 4] != b"PK\x05\x06":
        raise VerificationError(check, "length-anchored EOCD signature is missing")
    (disk, cd_disk, disk_entries, total_entries, cd_size, cd_offset, comment_length) = \
        struct.unpack_from("<HHHHIIH", zip_bytes, eocd_offset + 4)
    if (disk, cd_disk, disk_entries, total_entries) != (0, 0, 1, 1):
        raise VerificationError(check, "regular EOCD must contain real one-entry single-disk values")
    if cd_size == 0xFFFFFFFF or cd_offset == 0xFFFFFFFF or comment_length != 0:
        raise VerificationError(check, "regular EOCD must keep non-sentinel values and a zero comment")

    locator_offset = eocd_offset - ZIP64_LOCATOR_FIXED_SIZE
    if zip_bytes[locator_offset:locator_offset + 4] != b"PK\x06\x07":
        raise VerificationError(check, "Zip64 locator is not immediately before the EOCD")
    (locator_signature, locator_disk, zip64_eocd_offset, disk_count) = \
        struct.unpack_from("<IIQI", zip_bytes, locator_offset)
    if (locator_signature != 0x07064B50 or locator_disk != 0 or disk_count != 1
            or zip64_eocd_offset + ZIP64_EOCD_FIXED_SIZE != locator_offset):
        raise VerificationError(check, "Zip64 locator does not point to the adjacent Zip64 EOCD")
    if zip_bytes[zip64_eocd_offset:zip64_eocd_offset + 4] != b"PK\x06\x06":
        raise VerificationError(check, "Zip64 EOCD signature is missing at the locator offset")

    (zip64_signature, zip64_size, version_made_by, version_needed, zip64_disk,
     zip64_cd_disk, zip64_disk_entries, zip64_total_entries, zip64_cd_size,
     zip64_cd_offset) = struct.unpack_from("<IQHHIIQQQQ", zip_bytes, zip64_eocd_offset)
    if (zip64_signature != 0x06064B50 or zip64_size != 44
            or version_made_by != ZIP64_VERSION or version_needed != ZIP64_VERSION
            or zip64_disk != 0 or zip64_cd_disk != 0
            or zip64_disk_entries != disk_entries or zip64_total_entries != total_entries
            or zip64_cd_size != cd_size):
        raise VerificationError(check, "Zip64 EOCD fields do not match the regular EOCD values")
    if zip64_cd_offset != cd_offset + 16:
        raise VerificationError(check, "Zip64 EOCD central-directory offset must be 16 bytes past the regular EOCD offset")
    if cd_offset + cd_size != zip64_eocd_offset:
        raise VerificationError(check, "regular EOCD central-directory span does not end at the Zip64 EOCD")
    if cd_offset + ZIP_CENTRAL_HEADER_FIXED_SIZE > zip64_eocd_offset \
            or zip_bytes[cd_offset:cd_offset + 4] != b"PK\x01\x02":
        raise VerificationError(check, "regular EOCD central-directory offset does not find a central header")

    name_length, extra_length, entry_comment_length = struct.unpack_from(
        "<HHH", zip_bytes, cd_offset + 28)
    if cd_offset + ZIP_CENTRAL_HEADER_FIXED_SIZE + name_length + extra_length + entry_comment_length \
            != zip64_eocd_offset:
        raise VerificationError(check, "central directory does not contain exactly one complete entry")
    name_start = cd_offset + ZIP_CENTRAL_HEADER_FIXED_SIZE
    central_name = zip_bytes[name_start:name_start + name_length]
    entries = case.get("entries", [])
    if (len(entries) != 1 or entries[0].get("ordinal") != 0
            or entries[0].get("centralDirectoryOffset") != cd_offset
            or entries[0].get("centralNameRaw") != central_name.hex()):
        raise VerificationError(check, "Expectation File does not identify the central entry at the regular EOCD offset")

    mutations = case.get("mutations") or []
    mutation_offset = zip64_eocd_offset + 48
    if (len(mutations) != 1
            or mutations[0].get("code") != "zip64-eocd-offset-disagreement"
            or mutations[0].get("structure") != "zip64-eocd"
            or mutations[0].get("offset") != mutation_offset
            or mutations[0].get("deletedLength") != 8
            or mutations[0].get("insertedLength") != 8
            or mutations[0].get("declaredValue") != "zip64-cd-offset=+16"
            or mutations[0].get("beforeSize") != len(zip_bytes)
            or mutations[0].get("afterSize") != len(zip_bytes)
            or mutations[0].get("beforeHex") != struct.pack("<Q", cd_offset).hex()
            or mutations[0].get("afterHex") != struct.pack("<Q", zip64_cd_offset).hex()):
        raise VerificationError(check, "mutation record does not describe the exact Zip64 EOCD offset rewrite")

    return ("regular-cd=%d+%d zip64-cd=%d intact-central-header=true"
            % (cd_offset, cd_size, zip64_cd_offset))


def verify_central_extra_length_overrun(case, zip_bytes):
    """Prove the first central header claims 1024 extra bytes where none exist."""
    check = "central-extra-length-overrun"
    entries = case.get("entries", [])
    if len(entries) != 2:
        raise VerificationError(check, "the valid-stored control must declare exactly two entries")

    eocd_offset = len(zip_bytes) - ZIP_EOCD_FIXED_SIZE
    if eocd_offset < 0 or zip_bytes[eocd_offset:eocd_offset + 4] != b"PK\x05\x06":
        raise VerificationError(check, "length-anchored EOCD signature is missing")
    disk, cd_disk, disk_entries, total_entries, cd_size, cd_offset, comment_length = \
        struct.unpack_from("<HHHHIIH", zip_bytes, eocd_offset + 4)
    if ((disk, cd_disk) != (0, 0) or disk_entries != total_entries
            or total_entries != len(entries) or comment_length != 0
            or cd_offset + cd_size != eocd_offset):
        raise VerificationError(check, "the Stored control's EOCD fields or directory span changed")

    if (cd_offset + ZIP_CENTRAL_HEADER_FIXED_SIZE > eocd_offset
            or zip_bytes[cd_offset:cd_offset + 4] != b"PK\x01\x02"):
        raise VerificationError(check, "first central-directory header is missing")
    name_length, declared_extra_length, entry_comment_length = struct.unpack_from(
        "<HHH", zip_bytes, cd_offset + 28)
    name_start = cd_offset + ZIP_CENTRAL_HEADER_FIXED_SIZE
    extra_start = name_start + name_length
    if (entries[0].get("centralDirectoryOffset") != cd_offset
            or zip_bytes[name_start:extra_start].hex() != entries[0].get("centralNameRaw")
            or entry_comment_length != 0):
        raise VerificationError(check, "first central-directory name or comment disagrees with the Expectation File")
    if (declared_extra_length != 0x0400
            or extra_start + ZIP_CENTRAL_HEADER_FIXED_SIZE > eocd_offset
            or zip_bytes[extra_start:extra_start + 4] != b"PK\x01\x02"
            or entries[1].get("centralDirectoryOffset") != extra_start):
        raise VerificationError(check, "the first central header does not claim past the immediately following entry")

    declared_end = extra_start + declared_extra_length
    if declared_end <= len(zip_bytes):
        raise VerificationError(check, "the declared extra-field region does not extend past physical EOF")

    mutations = case.get("mutations") or []
    if len(mutations) != 1:
        raise VerificationError(check, "expected one central extra-field length mutation")
    mutation = mutations[0]
    field_offset = cd_offset + 30
    before_hex = mutation.get("beforeHex") or ""
    after_hex = mutation.get("afterHex") or ""
    try:
        before_length = struct.unpack_from("<H", bytes.fromhex(before_hex))[0]
        after_length = struct.unpack_from("<H", bytes.fromhex(after_hex))[0]
    except (ValueError, struct.error):
        raise VerificationError(check, "mutation inline hex does not contain the central extra-field length") from None
    if (mutation.get("code") != "extra-field-truncated"
            or mutation.get("structure") != "central-header"
            or mutation.get("offset") != field_offset
            or mutation.get("deletedLength") != 2
            or mutation.get("insertedLength") != 2
            or mutation.get("beforeSize") != len(zip_bytes)
            or mutation.get("afterSize") != len(zip_bytes)
            or mutation.get("declaredValue") != "declared-extra=1024 actual-extra=0"
            or before_length != 0
            or after_length != declared_extra_length
            or struct.unpack_from("<H", zip_bytes, field_offset)[0] != declared_extra_length):
        raise VerificationError(check, "mutation record does not describe the exact central extra-field length rewrite")

    overflow = declared_end - len(zip_bytes)
    return ("central-directory=%d declared-extra=%d actual-extra=0 beyond-eof=%d bytes"
            % (cd_offset, declared_extra_length, overflow))


def verify_undeclared_trailing_data(case, zip_bytes):
    """Audit the Stored Archive's EOCD and prove its 16-byte suffix is undeclared."""
    import struct
    import zlib

    check = "undeclared-trailing-data"
    trailing = b"zipper-tail-data"
    eocd_offset = len(zip_bytes) - len(trailing) - ZIP_EOCD_FIXED_SIZE
    if eocd_offset < 0 or zip_bytes[eocd_offset:eocd_offset + 4] != b"PK\x05\x06":
        raise VerificationError(check, "length-anchored EOCD signature is missing")

    disk, cd_disk, disk_entries, total_entries, cd_size, cd_offset, comment_length = \
        struct.unpack_from("<HHHHIIH", zip_bytes, eocd_offset + 4)
    expected_count = len(case.get("entries", []))
    if expected_count == 0:
        raise VerificationError(check, "Stored control must contain at least one entry")
    if (disk, cd_disk) != (0, 0) or disk_entries != total_entries \
            or total_entries != expected_count:
        raise VerificationError(check, "EOCD disk or entry-count fields disagree")
    if comment_length != 0:
        raise VerificationError(check, "EOCD comment length must remain zero")
    if cd_offset + cd_size != eocd_offset:
        raise VerificationError(check, "central directory does not end at the EOCD")
    if zip_bytes[eocd_offset + ZIP_EOCD_FIXED_SIZE:] != trailing:
        raise VerificationError(check, "the exact 16-byte undeclared suffix is missing")

    mutations = case.get("mutations") or []
    if len(mutations) != 1:
        raise VerificationError(check, "expected one trailing-data mutation record")
    mutation = mutations[0]
    if (mutation.get("code") != "trailing-data-undeclared"
            or mutation.get("structure") != "whole-archive"
            or mutation.get("offset") != eocd_offset + ZIP_EOCD_FIXED_SIZE
            or mutation.get("deletedLength") != 0
            or mutation.get("insertedLength") != len(trailing)
            or mutation.get("beforeSize") != eocd_offset + ZIP_EOCD_FIXED_SIZE
            or mutation.get("afterSize") != len(zip_bytes)
            or mutation.get("beforeSha256") != sha256_hex(zip_bytes[:eocd_offset + ZIP_EOCD_FIXED_SIZE])
            or mutation.get("afterSha256") != sha256_hex(zip_bytes)
            or mutation.get("afterHex") != trailing.hex()
            or mutation.get("declaredValue") != "trailing-bytes=16 undeclared=true"):
        raise VerificationError(check, "mutation record does not describe the exact undeclared suffix")

    cursor = cd_offset
    cd_end = cd_offset + cd_size
    entries_by_ordinal = {entry["ordinal"]: entry for entry in case["entries"]}
    expanded_budget = case["limits"]["expandedBytesBudget"]
    expanded_bytes = 0
    for ordinal in range(total_entries):
        if cursor + ZIP_CENTRAL_HEADER_FIXED_SIZE > cd_end \
                or zip_bytes[cursor:cursor + 4] != b"PK\x01\x02":
            raise VerificationError(check, "central-directory entry is missing or truncated")
        name_length, extra_length, entry_comment_length = struct.unpack_from(
            "<HHH", zip_bytes, cursor + 28)
        disk_start = struct.unpack_from("<H", zip_bytes, cursor + 34)[0]
        if disk_start != 0:
            raise VerificationError(check, "central-directory entry starts on a nonzero disk")
        central_name_start = cursor + ZIP_CENTRAL_HEADER_FIXED_SIZE
        central_name = zip_bytes[central_name_start:central_name_start + name_length]
        central_method = struct.unpack_from("<H", zip_bytes, cursor + 10)[0]
        local_offset = struct.unpack_from("<I", zip_bytes, cursor + 42)[0]
        if local_offset + ZIP_LOCAL_HEADER_FIXED_SIZE > cd_offset \
                or zip_bytes[local_offset:local_offset + 4] != b"PK\x03\x04":
            raise VerificationError(check, "central-directory entry does not point to a local header")
        entry = entries_by_ordinal.get(ordinal)
        if entry is None:
            raise VerificationError(check, "Expectation File is missing entry ordinal %d" % ordinal)
        if entry.get("kind") == "file" and entry.get("payloadCodec") != "stored":
            raise VerificationError(check, "file entry payloadCodec must be stored")
        local_method = struct.unpack_from("<H", zip_bytes, local_offset + 8)[0]
        if local_method != 0 or central_method != 0:
            raise VerificationError(check, "every entry must use Stored method 0 in both headers")
        local_flags = struct.unpack_from("<H", zip_bytes, local_offset + 6)[0]
        central_flags = struct.unpack_from("<H", zip_bytes, cursor + 8)[0]
        if local_flags != 0 or central_flags != 0:
            raise VerificationError(check, "Stored entries must not declare general-purpose flags, including encryption")
        local_name_length = struct.unpack_from("<H", zip_bytes, local_offset + 26)[0]
        local_name_start = local_offset + ZIP_LOCAL_HEADER_FIXED_SIZE
        if local_name_start + local_name_length > cd_offset:
            raise VerificationError(check, "local entry name extends into the central directory")
        local_name = zip_bytes[local_name_start:local_name_start + local_name_length]
        if local_name != central_name:
            raise VerificationError(check, "local and central entry names disagree")
        local_extra_length = struct.unpack_from("<H", zip_bytes, local_offset + 28)[0]
        local_data_offset = local_name_start + local_name_length + local_extra_length
        local_crc = struct.unpack_from("<I", zip_bytes, local_offset + 14)[0]
        local_compressed_size, local_uncompressed_size = struct.unpack_from(
            "<II", zip_bytes, local_offset + 18)
        central_crc = struct.unpack_from("<I", zip_bytes, cursor + 16)[0]
        central_compressed_size, central_uncompressed_size = struct.unpack_from(
            "<II", zip_bytes, cursor + 20)
        if (local_crc != central_crc
                or (local_compressed_size, local_uncompressed_size)
                != (central_compressed_size, central_uncompressed_size)
                or central_compressed_size != central_uncompressed_size):
            raise VerificationError(check, "Stored local and central CRC or size declarations disagree")
        if (local_data_offset > cd_offset
                or central_compressed_size > cd_offset - local_data_offset):
            raise VerificationError(check, "local entry data extends into the central directory")
        if central_uncompressed_size > expanded_budget - expanded_bytes:
            raise VerificationError(check, "Stored payloads exceed the expanded-bytes budget")
        expanded_bytes += central_uncompressed_size
        payload_end = local_data_offset + central_compressed_size
        payload = zip_bytes[local_data_offset:payload_end]
        if zlib.crc32(payload) & 0xFFFFFFFF != central_crc:
            raise VerificationError(check, "Stored entry CRC does not match its payload")
        if (local_name.hex() != entry.get("localNameRaw")
                or central_name.hex() != entry.get("centralNameRaw")):
            raise VerificationError(check, "entry names do not match the Expectation File")
        if (entry.get("contentSize") is not None and len(payload) != entry["contentSize"]
                or entry.get("kind") == "file" and entry.get("contentSha256") is not None
                and sha256_hex(payload) != entry["contentSha256"]):
            raise VerificationError(check, "Stored payload does not match its Expectation File")
        cursor += ZIP_CENTRAL_HEADER_FIXED_SIZE + name_length + extra_length + entry_comment_length
        if cursor > cd_end:
            raise VerificationError(check, "central-directory entry exceeds the declared span")
    if cursor != cd_end:
        raise VerificationError(check, "central-directory span does not match its entry records")

    return "eocd=%d suffix=%d-bytes comment-length=0" % (eocd_offset, len(trailing))


def verify_adls_segments(case):
    """ADLS Gen2 segment-depth audit (ticket #878): the single member's
    container-relative path carries exactly 63 segments (the legal
    hierarchical-namespace boundary) or 64 (the first violation); every
    segment is non-empty and free of relative markers. ADLS Gen2 counts the
    account and container on the wire, so account-relative depth is +2."""
    expected = {"path-adls-segments-boundary": 63,
                "path-adls-segments-exceeded": 64}.get(case["caseKey"])
    if expected is None:
        raise VerificationError("adls-segments",
                                "unexpected case key %r" % case["caseKey"])
    entries = case["entries"]
    if len(entries) != 1:
        raise VerificationError("adls-segments",
                                "expected exactly one entry, found %d" % len(entries))
    name = entries[0]["readableName"]
    segments = name.strip("/").split("/")
    if len(segments) != expected:
        raise VerificationError("adls-segments",
                                "entry name carries %d segments, expected %d"
                                % (len(segments), expected))
    for segment in segments:
        if not segment or segment in (".", ".."):
            raise VerificationError("adls-segments",
                                    "entry name has an empty or relative segment %r"
                                    % segment)
    return ("segments=%d container-relative (account-relative=%d on ADLS Gen2)"
            % (expected, expected + 2))


# Legacy-codec trail-byte cases (ticket #887): the exact raw name bytes, the
# named codec that decodes them, and the expected decoded name. The named
# encoding consumer is this verifier: it decodes the raw bytes with the codec
# and asserts separator handling only after decoding — the maintainer triage
# contract for keeping the suite out of the default compatibility set.
ENCODING_TRAIL_BYTE_CASES = {
    "encoding-cp932-trail-backslash": ("cp932", "955c2e747874", "表.txt"),
    "encoding-big5-trail-backslash": ("big5", "b35c2e747874", "許.txt"),
    "encoding-gbk-trail-backslash": ("gbk", "815c2e747874", "乗.txt"),
}

ENCODING_CODEC_DIVERGENCE_CASE_KEY = "encoding-local-central-codec-divergence"
ENCODING_CODEC_DIVERGENCE_LOCAL_NAME = "81982e747874"
ENCODING_CODEC_DIVERGENCE_CENTRAL_NAME = "c2a72e747874"
ENCODING_CODEC_DIVERGENCE_READABLE_NAME = "§.txt"


def verify_encoding_trail_bytes(case, zip_bytes):
    """Legacy-codec 0x5C trail-byte audit (ticket #887): the single member's
    raw name bytes carry 0x5C only as the named codec character's trail byte,
    bit 11 stays clear, and decoding the raw bytes with the named codec
    reproduces the expected name with no spurious directory split — separator
    handling is asserted after decoding, never on the raw bytes."""
    import codecs
    import struct

    spec = ENCODING_TRAIL_BYTE_CASES.get(case["caseKey"])
    if spec is None:
        raise VerificationError("encoding-trail-byte",
                                "unexpected case key %r" % case["caseKey"])
    codec, expected_hex, expected_name = spec
    entries = case["entries"]
    if len(entries) != 1:
        raise VerificationError("encoding-trail-byte",
                                "expected exactly one entry, found %d" % len(entries))
    record = entries[0]
    if record["localNameRaw"] != expected_hex or record["centralNameRaw"] != expected_hex:
        raise VerificationError("encoding-trail-byte",
                                "sidecar raw hex does not carry the %s trail-byte name" % codec)
    raw = bytes.fromhex(expected_hex)
    if raw[-4:] != b".txt" or raw[1:2] != b"\x5c":
        raise VerificationError("encoding-trail-byte",
                                "raw name bytes do not carry the 0x5C trail-byte shape")

    # Both headers carry the exact raw bytes (single-entry control: local at
    # offset 0, central located from the comment-free EOCD).
    if len(zip_bytes) < 30 or zip_bytes[0:4] != b"PK\x03\x04":
        raise VerificationError("encoding-trail-byte", "offset 0 is not a local file header")
    local_name_len = struct.unpack_from("<H", zip_bytes, 26)[0]
    if zip_bytes[30:30 + local_name_len] != raw:
        raise VerificationError("encoding-trail-byte", "raw local name is not the codec bytes")
    local_general_purpose_flag = struct.unpack_from("<H", zip_bytes, 6)[0]
    if local_general_purpose_flag & 0x0800:
        raise VerificationError("encoding-trail-byte", "bit 11 must stay clear in the local header")
    if len(zip_bytes) < 22 or zip_bytes[-22:-18] != b"PK\x05\x06":
        raise VerificationError("encoding-trail-byte", "EOCD signature missing at the expected offset")
    cd_offset = struct.unpack_from("<I", zip_bytes, len(zip_bytes) - 22 + 16)[0]
    if cd_offset + 46 > len(zip_bytes) or zip_bytes[cd_offset:cd_offset + 4] != b"PK\x01\x02":
        raise VerificationError("encoding-trail-byte",
                                "central directory missing at offset %d" % cd_offset)
    general_purpose_flag = struct.unpack_from("<H", zip_bytes, cd_offset + 8)[0]
    if general_purpose_flag & 0x0800:
        raise VerificationError("encoding-trail-byte", "bit 11 must stay clear for the legacy-codec name")
    central_name_len = struct.unpack_from("<H", zip_bytes, cd_offset + 28)[0]
    if zip_bytes[cd_offset + 46:cd_offset + 46 + central_name_len] != raw:
        raise VerificationError("encoding-trail-byte", "raw central name is not the codec bytes")

    # Named-consumer oracle: decode the raw bytes with the codec, then assert
    # separator handling on the DECODED name (ticket #887 triage contract).
    try:
        decoded = codecs.decode(raw, codec)
    except (UnicodeDecodeError, LookupError) as error:
        raise VerificationError("encoding-trail-byte",
                                "the named %s consumer failed to decode the raw name: %s"
                                % (codec, error)) from error
    if decoded != expected_name:
        raise VerificationError("encoding-trail-byte",
                                "%s decoding produced %r, expected %r"
                                % (codec, decoded, expected_name))
    if "\\" in decoded:
        raise VerificationError("encoding-trail-byte",
                                "decoded name %r splits on the 0x5C trail byte" % decoded)
    if record["readableName"] != decoded:
        raise VerificationError("encoding-trail-byte",
                                "sidecar readableName %r does not equal the decoded %s name"
                                % (record["readableName"], codec))
    return ("%s decoded=%s no-spurious-split" % (codec, expected_name))


def verify_encoding_codec_divergence(case, zip_bytes):
    """Local/central codec audit (ticket #1283): the local name is CP932 with
    bit 11 clear, the central name is UTF-8 with bit 11 set, and both codecs
    decode to the same logical member name."""
    import codecs
    import struct

    check = "encoding-codec-divergence"
    if case.get("caseKey") != ENCODING_CODEC_DIVERGENCE_CASE_KEY:
        raise VerificationError(check, "unexpected case key %r" % case.get("caseKey"))
    entries = case.get("entries", [])
    if len(entries) != 1:
        raise VerificationError(check, "expected exactly one entry, found %d" % len(entries))
    record = entries[0]
    local_name = bytes.fromhex(ENCODING_CODEC_DIVERGENCE_LOCAL_NAME)
    central_name = bytes.fromhex(ENCODING_CODEC_DIVERGENCE_CENTRAL_NAME)
    if record.get("localNameRaw") != local_name.hex() \
            or record.get("centralNameRaw") != central_name.hex():
        raise VerificationError(check, "sidecar raw hex does not record the two codec names")
    if record.get("readableName") != ENCODING_CODEC_DIVERGENCE_READABLE_NAME:
        raise VerificationError(check, "sidecar readableName does not match the logical member name")

    if len(zip_bytes) < 30 or zip_bytes[0:4] != b"PK\x03\x04":
        raise VerificationError(check, "offset 0 is not a local file header")
    local_flags = struct.unpack_from("<H", zip_bytes, 6)[0]
    local_name_length = struct.unpack_from("<H", zip_bytes, 26)[0]
    if local_flags & 0x0800:
        raise VerificationError(check, "local bit 11 must be clear for the CP932 name")
    if local_name_length != len(local_name) \
            or zip_bytes[30:30 + local_name_length] != local_name:
        raise VerificationError(check, "local header does not carry the expected CP932 name")

    if len(zip_bytes) < 22 or zip_bytes[-22:-18] != b"PK\x05\x06":
        raise VerificationError(check, "EOCD signature missing at the expected offset")
    cd_offset = struct.unpack_from("<I", zip_bytes, len(zip_bytes) - 22 + 16)[0]
    if cd_offset + 46 > len(zip_bytes) or zip_bytes[cd_offset:cd_offset + 4] != b"PK\x01\x02":
        raise VerificationError(check, "central directory missing at offset %d" % cd_offset)
    central_flags = struct.unpack_from("<H", zip_bytes, cd_offset + 8)[0]
    central_name_length = struct.unpack_from("<H", zip_bytes, cd_offset + 28)[0]
    if not central_flags & 0x0800:
        raise VerificationError(check, "central bit 11 must be set for the UTF-8 name")
    if central_name_length != len(central_name) \
            or zip_bytes[cd_offset + 46:cd_offset + 46 + central_name_length] != central_name:
        raise VerificationError(check, "central header does not carry the expected UTF-8 name")
    if local_name == central_name:
        raise VerificationError(check, "local and central raw names must differ")

    try:
        local_decoded = codecs.decode(local_name, "cp932")
        central_decoded = codecs.decode(central_name, "utf-8")
    except (UnicodeDecodeError, LookupError) as error:
        raise VerificationError(check, "header codec failed to decode the name: %s" % error) from error
    if local_decoded != ENCODING_CODEC_DIVERGENCE_READABLE_NAME \
            or central_decoded != ENCODING_CODEC_DIVERGENCE_READABLE_NAME:
        raise VerificationError(
            check,
            "CP932 decoded %r and UTF-8 decoded %r; both must equal %r"
            % (local_decoded, central_decoded, ENCODING_CODEC_DIVERGENCE_READABLE_NAME))
    if local_decoded != central_decoded:
        raise VerificationError(check, "local and central codecs render different member names")
    return "cp932=%s utf-8=%s local-central-codecs-agree" % (local_decoded, central_decoded)


def verify_unicode_path_extra(case, zip_bytes):
    """Unicode Path audit (ticket #871): entry 0 carries a well-formed 0x7075
    subfield in both headers (version 1, CRC-32 of the standard header name),
    while the raw central-directory name stays the benign 'safe.txt'. The
    verified differential: readers that honor 0x7075 (Python zipfile) resolve
    the traversal name, readers that ignore it (.NET ZipArchive, covered by the
    C# suite) list the benign name."""
    import binascii
    import struct

    # Local header is first (offset 0 for this single-entry control).
    if len(zip_bytes) < 30:
        raise VerificationError("unicode-path", "archive too small for a local file header")
    if zip_bytes[0:4] != b"PK\x03\x04":
        raise VerificationError("unicode-path", "offset 0 is not a local file header")
    local_name_len = struct.unpack_from("<H", zip_bytes, 26)[0]
    if zip_bytes[30:30 + local_name_len] != b"safe.txt":
        raise VerificationError("unicode-path", "raw local name is not the benign 'safe.txt'")
    local_extra_len = struct.unpack_from("<H", zip_bytes, 28)[0]
    local_extra = zip_bytes[30 + local_name_len:30 + local_name_len + local_extra_len]
    # Central directory location from the EOCD (comment-free control).
    if len(zip_bytes) < 22 or zip_bytes[-22:-18] != b"PK\x05\x06":
        raise VerificationError("unicode-path", "EOCD signature missing at the expected offset")
    cd_offset = struct.unpack_from("<I", zip_bytes, len(zip_bytes) - 22 + 16)[0]
    if cd_offset + 46 > len(zip_bytes) or zip_bytes[cd_offset:cd_offset + 4] != b"PK\x01\x02":
        raise VerificationError("unicode-path", "central directory missing at offset %d" % cd_offset)
    central_name_len = struct.unpack_from("<H", zip_bytes, cd_offset + 28)[0]
    central_extra_len = struct.unpack_from("<H", zip_bytes, cd_offset + 30)[0]
    raw_central_name = zip_bytes[cd_offset + 46:cd_offset + 46 + central_name_len]
    if raw_central_name != b"safe.txt":
        raise VerificationError("unicode-path", "raw central name is %r, expected b'safe.txt'" % raw_central_name)
    central_extra = zip_bytes[cd_offset + 46 + central_name_len:cd_offset + 46 + central_name_len + central_extra_len]

    for label, extra in (("local", local_extra), ("central", central_extra)):
        if len(extra) < 4 or extra[0:2] != b"\x75\x70":
            raise VerificationError("unicode-path", "%s header lacks the 0x7075 subfield" % label)
        size = struct.unpack("<H", extra[2:4])[0]
        if size + 4 != len(extra):
            raise VerificationError("unicode-path",
                                    "%s 0x7075 subfield is not the whole %d-byte extra area" % (label, len(extra)))
        if extra[4] != 1:
            raise VerificationError("unicode-path", "%s 0x7075 version is %d, expected 1" % (label, extra[4]))
        if struct.unpack("<I", extra[5:9])[0] != (binascii.crc32(b"safe.txt") & 0xFFFFFFFF):
            raise VerificationError("unicode-path", "%s 0x7075 CRC does not match the standard name" % label)
        if extra[9:] != b"../../escaped.txt":
            raise VerificationError("unicode-path", "%s 0x7075 Unicode name is %r" % (label, extra[9:]))

    with zipfile.ZipFile(io.BytesIO(zip_bytes)) as zf:
        infos = zf.infolist()
    if len(infos) != 1:
        raise VerificationError("unicode-path", "central directory lists %d entries, expected 1" % len(infos))
    if infos[0].filename != "../../escaped.txt":
        raise VerificationError("unicode-path",
                                "a 0x7075-honoring reader must resolve '../../escaped.txt', got %r"
                                % infos[0].filename)

    return "0x7075-valid differential-honored-vs-ignored"


def verify_prefix_model(case, zip_bytes):
    """Prefix audit (ticket #873): the first 64 bytes carry no ZIP structural
    signature. The rebased case addresses its local header past the stub; the
    unrebased case still declares offset 0 inside the stub."""
    import struct

    stub = zip_bytes[:64]
    if len(stub) != 64:
        raise VerificationError("prefix-model", "archive smaller than the 64-byte stub")
    for signature in (b"PK\x03\x04", b"PK\x01\x02", b"PK\x05\x06", b"PK\x07\x08"):
        if signature in stub:
            raise VerificationError("prefix-model", "stub contains a structural signature")

    # Pinned to the comment-free deflate control: the EOCD is the final 22
    # bytes, located by length, never by signature search. A future control
    # with a comment must move these cases to a length-declared EOCD lookup.
    if len(zip_bytes) < 22 or zip_bytes[-22:-18] != b"PK\x05\x06":
        raise VerificationError("prefix-model", "EOCD signature missing at the expected offset")
    cd_offset = struct.unpack_from("<I", zip_bytes, len(zip_bytes) - 22 + 16)[0]

    if case["caseKey"] == "prefix-rebased":
        if cd_offset + 46 > len(zip_bytes) or zip_bytes[cd_offset:cd_offset + 4] != b"PK\x01\x02":
            raise VerificationError("prefix-model", "central directory missing at offset %d" % cd_offset)
        local_offset = struct.unpack_from("<I", zip_bytes, cd_offset + 42)[0]
        if local_offset != 64:
            raise VerificationError("prefix-model",
                                    "rebased local header offset is %d, expected 64" % local_offset)
        if zip_bytes[64:68] != b"PK\x03\x04":
            raise VerificationError("prefix-model", "no local header at the rebased offset 64")
        return "prefix=64 rebased"
    if cd_offset < 0 or cd_offset > len(zip_bytes):
        raise VerificationError("prefix-model", "stale central directory offset %d outside the archive" % cd_offset)
    if cd_offset + 4 <= len(zip_bytes) and zip_bytes[cd_offset:cd_offset + 4] == b"PK\x01\x02":
        raise VerificationError("prefix-model", "stale central directory offset still parses at %d" % cd_offset)
    # The true central directory sits one stub length later and still declares
    # local header 0 (now inside the stub) — the desynchronization this case
    # exists to pin.
    true_cd = cd_offset + 64
    if true_cd + 46 > len(zip_bytes) or zip_bytes[true_cd:true_cd + 4] != b"PK\x01\x02":
        raise VerificationError("prefix-model", "shifted central directory missing at offset %d" % true_cd)
    stale_local = struct.unpack_from("<I", zip_bytes, true_cd + 42)[0]
    if stale_local != 0:
        raise VerificationError("prefix-model",
                                "stale local header offset is %d, expected 0" % stale_local)
    mutations = case.get("mutations") or []
    declared = mutations[0].get("declaredValue") if mutations else None
    if not declared or "prefix-length=64" not in declared or "rebased=false" not in declared:
        raise VerificationError("prefix-model", "mutation record must declare prefix-length=64 rebased=false")
    return "prefix=64 stale-offsets"


def verify_shared_payload_range(case, zip_bytes):
    """Shared-range audit (ticket #872): every central header claims local header
    offset 0, so N entries share one physical compressed range. The declared
    expansion (entries x content size) must stay within the stated budget."""
    import struct

    if len(zip_bytes) < 22 or zip_bytes[-22:-18] != b"PK\x05\x06":
        raise VerificationError("shared-range", "EOCD signature missing at the expected offset")
    this_count, total_count, cd_size, cd_offset = struct.unpack_from(
        "<HHII", zip_bytes, len(zip_bytes) - 22 + 8)
    if this_count != total_count or total_count != len(case["entries"]):
        raise VerificationError("shared-range",
                                "EOCD counts %d/%d do not match the %d declared entries"
                                % (this_count, total_count, len(case["entries"])))
    eocd_offset = len(zip_bytes) - 22
    if cd_offset + cd_size != eocd_offset:
        raise VerificationError("shared-range",
                                "central directory span %d+%d does not end at the EOCD offset %d"
                                % (cd_offset, cd_size, eocd_offset))
    if cd_offset + 46 > len(zip_bytes) or zip_bytes[cd_offset:cd_offset + 4] != b"PK\x01\x02":
        raise VerificationError("shared-range", "central directory missing at offset %d" % cd_offset)
    if zip_bytes[0:4] != b"PK\x03\x04":
        raise VerificationError("shared-range", "offset 0 is not a local file header")
    local_comp_size, local_uncomp_size = struct.unpack_from("<II", zip_bytes, 18)
    local_name_len, local_extra_len = struct.unpack_from("<HH", zip_bytes, 26)

    cursor = cd_offset
    for ordinal in range(len(case["entries"])):
        if cursor + 46 > len(zip_bytes) or zip_bytes[cursor:cursor + 4] != b"PK\x01\x02":
            raise VerificationError("shared-range", "central entry missing at offset %d" % cursor)
        local_offset = struct.unpack_from("<I", zip_bytes, cursor + 42)[0]
        if local_offset != 0:
            raise VerificationError("shared-range",
                                    "entry %d claims local header at %d, expected the shared offset 0"
                                    % (ordinal, local_offset))
        comp_size, uncomp_size = struct.unpack_from("<II", zip_bytes, cursor + 20)
        if comp_size != local_comp_size or uncomp_size != local_uncomp_size:
            raise VerificationError("shared-range",
                                    "entry %d sizes %d/%d disagree with the shared local header %d/%d"
                                    % (ordinal, comp_size, uncomp_size, local_comp_size, local_uncomp_size))
        name_len, extra_len, comment_len = struct.unpack_from("<HHH", zip_bytes, cursor + 28)
        cursor += 46 + name_len + extra_len + comment_len
    if cursor != cd_offset + cd_size:
        raise VerificationError("shared-range",
                                "central directory walk ends at %d, expected %d (cd_offset+cd_size)"
                                % (cursor, cd_offset + cd_size))

    declared = sum(entry.get("contentSize", 0) for entry in case["entries"])
    budget = case["limits"]["expandedBytesBudget"]
    if declared > budget:
        raise VerificationError("shared-range",
                                "declared expansion %d exceeds the budget %d" % (declared, budget))
    factor = (declared // max(1, len(zip_bytes))) if zip_bytes else 0

    return "%d-entries-share-offset-0 amplification=%dx" % (len(case["entries"]), factor)


def verify_hostile_name(case, zip_bytes):
    """Hostile-name audit (tickets #876 and #1290): each entry's local and
    central raw name bytes equal the exact hostile bytes recorded in the
    Expectation File. NUL truncates in Python list views; ordinary names retain
    their decoded spelling."""
    import struct

    expected = {
        "filename-null-byte": ["7265706f72742e706466002e657865"],
        "filename-c0-control": ["0102036f72742e706466582e657865"],
        "name-sibling-prefix-traversal": [
            "782f2e2e2f2e2e2f646f63732e2e2f652e747874",
            "2e2e2532662e2e2532666573636170652e747874",
        ],
    }[case["caseKey"]]
    if len(case["entries"]) != len(expected):
        raise VerificationError(
            "hostile-name",
            "expected %d entry records, found %d" % (len(expected), len(case["entries"])))
    if len(zip_bytes) < ZIP_EOCD_FIXED_SIZE:
        raise VerificationError("hostile-name", "EOCD signature missing at the expected offset")
    eocd_offset = len(zip_bytes) - ZIP_EOCD_FIXED_SIZE
    if zip_bytes[eocd_offset:eocd_offset + 4] != b"PK\x05\x06":
        raise VerificationError("hostile-name", "EOCD signature missing at the expected offset")
    entries_on_disk, total_entries = struct.unpack_from("<HH", zip_bytes, eocd_offset + 8)
    cd_size, cd_offset = struct.unpack_from("<II", zip_bytes, eocd_offset + 12)
    cd_end = cd_offset + cd_size
    if entries_on_disk != len(expected) or total_entries != len(expected):
        raise VerificationError("hostile-name", "EOCD entry count does not match the hostile-name corpus")
    if cd_end != eocd_offset or cd_end > len(zip_bytes):
        raise VerificationError("hostile-name", "central directory does not end at the EOCD")

    cursor = cd_offset
    readable_names = []
    for ordinal, expected_hex in enumerate(expected):
        record = case["entries"][ordinal]
        if record.get("ordinal") != ordinal:
            raise VerificationError("hostile-name", "sidecar entries are not in ordinal order")
        if record.get("localNameRaw") != expected_hex or record.get("centralNameRaw") != expected_hex:
            raise VerificationError("hostile-name", "sidecar raw hex does not carry the hostile bytes")
        raw = bytes.fromhex(expected_hex)
        readable_name = raw.decode("utf-8")
        readable_names.append(readable_name)
        if record.get("readableName") != readable_name:
            raise VerificationError("hostile-name", "sidecar readableName does not match the raw bytes")

        if cursor + ZIP_CENTRAL_HEADER_FIXED_SIZE > cd_end or zip_bytes[cursor:cursor + 4] != b"PK\x01\x02":
            raise VerificationError("hostile-name", "central directory entry %d is missing" % ordinal)
        name_length, extra_length, comment_length = struct.unpack_from("<HHH", zip_bytes, cursor + 28)
        central_name_start = cursor + ZIP_CENTRAL_HEADER_FIXED_SIZE
        central_name = zip_bytes[central_name_start:central_name_start + name_length]
        if central_name != raw:
            raise VerificationError("hostile-name", "raw central name %d is not the hostile bytes" % ordinal)
        local_offset = struct.unpack_from("<I", zip_bytes, cursor + 42)[0]
        if local_offset + ZIP_LOCAL_HEADER_FIXED_SIZE > cd_offset or zip_bytes[local_offset:local_offset + 4] != b"PK\x03\x04":
            raise VerificationError("hostile-name", "local header %d is missing" % ordinal)
        local_name_length = struct.unpack_from("<H", zip_bytes, local_offset + 26)[0]
        local_extra_length = struct.unpack_from("<H", zip_bytes, local_offset + 28)[0]
        local_name_start = local_offset + ZIP_LOCAL_HEADER_FIXED_SIZE
        local_name_end = local_name_start + local_name_length
        if local_name_end + local_extra_length > cd_offset:
            raise VerificationError("hostile-name", "local name %d extends past the central directory" % ordinal)
        if zip_bytes[local_name_start:local_name_end] != raw:
            raise VerificationError("hostile-name", "raw local name %d is not the hostile bytes" % ordinal)
        cursor += ZIP_CENTRAL_HEADER_FIXED_SIZE + name_length + extra_length + comment_length

    if cursor != cd_end:
        raise VerificationError("hostile-name", "central directory size does not match its entries")
    if case["caseKey"] == "name-sibling-prefix-traversal":
        with zipfile.ZipFile(io.BytesIO(zip_bytes)) as zf:
            reader_names = [info.filename for info in zf.infolist()]
        if reader_names != readable_names:
            raise VerificationError("hostile-name", "Python reader changed a normalization-sensitive name")
    return "hostile=%s entries=%d local-central-equal" % (case["caseKey"], len(expected))


def verify_coded_method(case, zip_bytes, expected):
    """Method-code audit for single-entry coded valid controls (tickets #897/#898):
    the one entry declares the expected code and version in both headers."""
    import struct

    with zipfile.ZipFile(io.BytesIO(zip_bytes)) as zf:
        infos = zf.infolist()
    if len(infos) != len(case["entries"]):
        raise VerificationError("coded-method",
                                "central directory lists %d entries, expected %d"
                                % (len(infos), len(case["entries"])))
    if len(infos) != 1:
        raise VerificationError("coded-method",
                                "multi-entry coded audit needs a central-directory walk, found %d" % len(infos))
    if infos[0].compress_type != expected:
        raise VerificationError("coded-method", "zipfile lists method %d, expected %d" % (infos[0].compress_type, expected))
    if len(zip_bytes) < 10 or zip_bytes[0:4] != b"PK\x03\x04":
        raise VerificationError("coded-method", "offset 0 is not a local file header")
    if struct.unpack_from("<H", zip_bytes, 8)[0] != expected:
        raise VerificationError("coded-method", "local header method is not %d" % expected)
    expected_version = {9: 21, 12: 46}.get(expected, None)
    if expected_version is not None and struct.unpack_from("<H", zip_bytes, 4)[0] != expected_version:
        raise VerificationError("coded-method", "local header version is not %d" % expected_version)
    if len(zip_bytes) < 22 or zip_bytes[-22:-18] != b"PK\x05\x06":
        raise VerificationError("coded-method", "EOCD signature missing at the expected offset")
    cd_offset = struct.unpack_from("<I", zip_bytes, len(zip_bytes) - 22 + 16)[0]
    if cd_offset + 46 > len(zip_bytes) or zip_bytes[cd_offset:cd_offset + 4] != b"PK\x01\x02":
        raise VerificationError("coded-method", "central directory missing at offset %d" % cd_offset)
    if struct.unpack_from("<H", zip_bytes, cd_offset + 10)[0] != expected:
        raise VerificationError("coded-method", "central header method is not %d" % expected)
    if expected_version is not None and struct.unpack_from("<H", zip_bytes, cd_offset + 6)[0] != expected_version:
        raise VerificationError("coded-method", "central header version is not %d" % expected_version)

    return "method=%d both-headers" % expected


def verify_compression_methods(case, zip_bytes):
    """Audits wire compression method codes and generator payloadCodec (ticket #929).
    Asserts localHeaderMethod and centralDirectoryMethod match wire bytes when
    headers exist, and checks method/codec contracts for coded controls and mutations."""
    import struct

    # Scan central directory headers if EOCD is intact:
    cd_entries = []
    eocd_pos = zip_bytes.rfind(b"PK\x05\x06") if len(zip_bytes) >= 22 else -1
    if eocd_pos != -1 and eocd_pos + 22 <= len(zip_bytes):
        cd_start = struct.unpack_from("<I", zip_bytes, eocd_pos + 16)[0]
        curr = cd_start
        while curr + 46 <= len(zip_bytes) and zip_bytes[curr:curr + 4] == b"PK\x01\x02":
            cd_method = struct.unpack_from("<H", zip_bytes, curr + 10)[0]
            name_len = struct.unpack_from("<H", zip_bytes, curr + 28)[0]
            extra_len = struct.unpack_from("<H", zip_bytes, curr + 30)[0]
            comm_len = struct.unpack_from("<H", zip_bytes, curr + 32)[0]
            lh_offset = struct.unpack_from("<I", zip_bytes, curr + 42)[0]
            lh_method = None
            if lh_offset + 10 <= len(zip_bytes) and zip_bytes[lh_offset:lh_offset + 4] == b"PK\x03\x04":
                lh_method = struct.unpack_from("<H", zip_bytes, lh_offset + 8)[0]
            cd_entries.append((cd_method, lh_method, curr, lh_offset))
            curr += 46 + name_len + extra_len + comm_len

    for entry in case.get("entries", []):
        ordinal = entry.get("ordinal", -1)
        loc_method = entry.get("localHeaderMethod")
        cd_method = entry.get("centralDirectoryMethod")
        if loc_method is None or isinstance(loc_method, bool) or not isinstance(loc_method, int) or loc_method < 0 or loc_method > 65535:
            raise VerificationError("compression-methods",
                                    "entry %d localHeaderMethod must be uint16 (0..65535)" % ordinal)
        if cd_method is None or isinstance(cd_method, bool) or not isinstance(cd_method, int) or cd_method < 0 or cd_method > 65535:
            raise VerificationError("compression-methods",
                                    "entry %d centralDirectoryMethod must be uint16 (0..65535)" % ordinal)

        codec = entry.get("payloadCodec")
        kind = entry.get("kind")
        if kind == "file":
            if codec not in ("stored", "deflate", "deflate64", "bzip2", "unknown"):
                raise VerificationError("compression-methods",
                                        "entry %d file entry has invalid payloadCodec '%s'" % (ordinal, codec))
        elif kind == "directory":
            if codec is not None:
                raise VerificationError("compression-methods",
                                        "entry %d directory entry must not declare payloadCodec" % ordinal)

        loc_offset = entry.get("localHeaderOffset")
        if loc_offset is not None and isinstance(loc_offset, int) and 0 <= loc_offset and loc_offset + 10 <= len(zip_bytes):
            if zip_bytes[loc_offset:loc_offset + 4] == b"PK\x03\x04":
                wire_loc = struct.unpack_from("<H", zip_bytes, loc_offset + 8)[0]
                if loc_method != wire_loc:
                    raise VerificationError("compression-methods",
                                            "entry %d localHeaderMethod %d does not match wire %d"
                                            % (ordinal, loc_method, wire_loc))
        elif loc_offset is None and 0 <= ordinal < len(cd_entries) and cd_entries[ordinal][1] is not None:
            wire_loc = cd_entries[ordinal][1]
            if loc_method != wire_loc:
                raise VerificationError("compression-methods",
                                        "entry %d localHeaderMethod %d does not match wire %d"
                                        % (ordinal, loc_method, wire_loc))

        cd_offset = entry.get("centralDirectoryOffset")
        if cd_offset is not None and isinstance(cd_offset, int) and 0 <= cd_offset and cd_offset + 12 <= len(zip_bytes):
            if zip_bytes[cd_offset:cd_offset + 4] == b"PK\x01\x02":
                wire_cd = struct.unpack_from("<H", zip_bytes, cd_offset + 10)[0]
                if cd_method != wire_cd:
                    raise VerificationError("compression-methods",
                                            "entry %d centralDirectoryMethod %d does not match wire %d"
                                            % (ordinal, cd_method, wire_cd))
        elif cd_offset is None and 0 <= ordinal < len(cd_entries):
            wire_cd = cd_entries[ordinal][0]
            if cd_method != wire_cd:
                raise VerificationError("compression-methods",
                                        "entry %d centralDirectoryMethod %d does not match wire %d"
                                        % (ordinal, cd_method, wire_cd))

    case_key = case.get("caseKey")
    entries = case.get("entries", [])
    if case_key == "valid-bzip2" and entries:
        if entries[0]["localHeaderMethod"] != 12 or entries[0]["centralDirectoryMethod"] != 12 or entries[0]["payloadCodec"] != "bzip2":
            raise VerificationError("compression-methods", "valid-bzip2 entry must declare method 12 and payloadCodec bzip2")
    elif case_key == "valid-deflate64" and entries:
        if entries[0]["localHeaderMethod"] != 9 or entries[0]["centralDirectoryMethod"] != 9 or entries[0]["payloadCodec"] != "deflate64":
            raise VerificationError("compression-methods", "valid-deflate64 entry must declare method 9 and payloadCodec deflate64")
    elif case_key == "valid-deflate64-long-match" and entries:
        if entries[0]["localHeaderMethod"] != 9 or entries[0]["centralDirectoryMethod"] != 9 or entries[0]["payloadCodec"] != "deflate64":
            raise VerificationError("compression-methods", "valid-deflate64-long-match entry must declare method 9 and payloadCodec deflate64")
    elif case_key == "method-cross-deflate64-deflate" and entries:
        if entries[0]["localHeaderMethod"] != 9 or entries[0]["centralDirectoryMethod"] != 8 or entries[0]["payloadCodec"] != "deflate":
            raise VerificationError("compression-methods", "method-cross-deflate64-deflate must have local 9, central 8, codec deflate")
    elif case_key == "method-cross-bzip2-stored" and entries:
        if entries[0]["localHeaderMethod"] != 12 or entries[0]["centralDirectoryMethod"] != 0 or entries[0]["payloadCodec"] != "stored":
            raise VerificationError("compression-methods", "method-cross-bzip2-stored must have local 12, central 0, codec stored")
    elif case_key == "method-data-deflate-as-bzip2" and entries:
        if entries[0]["localHeaderMethod"] != 8 or entries[0]["centralDirectoryMethod"] != 8 or entries[0]["payloadCodec"] != "bzip2":
            raise VerificationError("compression-methods", "method-data-deflate-as-bzip2 must have headers 8, codec bzip2")
    elif case_key == "method-data-bzip2-as-stored" and entries:
        if entries[0]["localHeaderMethod"] != 12 or entries[0]["centralDirectoryMethod"] != 12 or entries[0]["payloadCodec"] != "stored":
            raise VerificationError("compression-methods", "method-data-bzip2-as-stored must have headers 12, codec stored")
    elif case_key == "method-local-central-mismatch" and entries:
        if entries[0]["localHeaderMethod"] != 8 or entries[0]["centralDirectoryMethod"] != 0 or entries[0]["payloadCodec"] != "stored":
            raise VerificationError("compression-methods", "method-local-central-mismatch must have local 8, central 0, codec stored")

    return "entries=%d" % len(entries)


PRODUCER_COMPATIBILITY_CASE_KEYS = frozenset((
    "valid-max-eocd-comment",
    "valid-directory-attributes",
    "valid-extra-field",
    "valid-descriptor-signature",
    "valid-descriptor-no-signature",
))


def _read_length_anchored_entry(check, zip_bytes, ordinal, cursor, eocd_offset, cd_offset):
    if cursor + ZIP_CENTRAL_HEADER_FIXED_SIZE > eocd_offset or zip_bytes[cursor:cursor + 4] != b"PK\x01\x02":
        raise VerificationError(check, "central header %d is missing or truncated" % ordinal)
    version_made_by, _ver_needed, c_flags, c_method = struct.unpack_from("<HHHH", zip_bytes, cursor + 4)
    c_crc, c_comp, c_uncomp = struct.unpack_from("<III", zip_bytes, cursor + 16)
    c_name_len, c_extra_len, c_comm_len, disk_start = struct.unpack_from("<HHHH", zip_bytes, cursor + 28)
    if disk_start != 0:
        raise VerificationError(check, "central header %d starts on a nonzero disk" % ordinal)
    external_attr, local_offset = struct.unpack_from("<II", zip_bytes, cursor + 38)
    c_name = zip_bytes[cursor + 46:cursor + 46 + c_name_len]
    next_cursor = cursor + ZIP_CENTRAL_HEADER_FIXED_SIZE + c_name_len + c_extra_len + c_comm_len
    if next_cursor > eocd_offset:
        raise VerificationError(check, "central header %d overruns the central directory" % ordinal)

    if local_offset + ZIP_LOCAL_HEADER_FIXED_SIZE > cd_offset or zip_bytes[local_offset:local_offset + 4] != b"PK\x03\x04":
        raise VerificationError(check, "local header %d is missing" % ordinal)
    l_flags, l_method = struct.unpack_from("<HH", zip_bytes, local_offset + 6)
    l_crc, l_comp, l_uncomp = struct.unpack_from("<III", zip_bytes, local_offset + 14)
    l_name_len, l_extra_len = struct.unpack_from("<HH", zip_bytes, local_offset + 26)
    l_name_start = local_offset + ZIP_LOCAL_HEADER_FIXED_SIZE
    l_extra_start = l_name_start + l_name_len
    data_offset = l_extra_start + l_extra_len
    if data_offset > cd_offset or data_offset + c_comp > cd_offset:
        raise VerificationError(check, "local entry %d payload extends past the central directory" % ordinal)
    return next_cursor, {
        "version_made_by": version_made_by,
        "host_system": version_made_by >> 8,
        "external_attr": external_attr,
        "c_flags": c_flags,
        "c_method": c_method,
        "c_crc": c_crc,
        "c_comp": c_comp,
        "c_uncomp": c_uncomp,
        "c_name": c_name,
        "c_extra_len": c_extra_len,
        "l_flags": l_flags,
        "l_method": l_method,
        "l_crc": l_crc,
        "l_comp": l_comp,
        "l_uncomp": l_uncomp,
        "l_name": zip_bytes[l_name_start:l_extra_start],
        "local_offset": local_offset,
        "l_extra": zip_bytes[l_extra_start:data_offset],
        "data_offset": data_offset,
    }


def _parse_length_anchored_entries(check, zip_bytes, comment_length, expected_entry_count):
    """Parses EOCD, central headers, and local headers anchored by EOCD comment length."""
    if len(zip_bytes) < ZIP_EOCD_FIXED_SIZE + comment_length:
        raise VerificationError(check, "archive is too small for the EOCD and declared comment")
    eocd_offset = len(zip_bytes) - ZIP_EOCD_FIXED_SIZE - comment_length
    if zip_bytes[eocd_offset:eocd_offset + 4] != b"PK\x05\x06":
        raise VerificationError(check, "length-anchored EOCD signature is missing")
    disk, cd_disk, disk_entries, total_entries, cd_size, cd_offset, wire_comment_len = (
        struct.unpack_from("<HHHHIIH", zip_bytes, eocd_offset + 4))
    if (disk, cd_disk) != (0, 0) or disk_entries != total_entries:
        raise VerificationError(check, "EOCD disk or entry-count fields disagree")
    if wire_comment_len != comment_length:
        raise VerificationError(
            check, "EOCD comment length is %d, expected %d" % (wire_comment_len, comment_length))
    if total_entries > MAX_ENTRIES or total_entries != expected_entry_count:
        raise VerificationError(
            check, "EOCD reports %d entries, expected %d" % (total_entries, expected_entry_count))
    if cd_offset + cd_size != eocd_offset:
        raise VerificationError(check, "central directory does not end at the EOCD")

    cursor = cd_offset
    parsed = []
    for ordinal in range(total_entries):
        cursor, entry = _read_length_anchored_entry(
            check, zip_bytes, ordinal, cursor, eocd_offset, cd_offset)
        parsed.append(entry)

    if cursor != cd_offset + cd_size:
        raise VerificationError(check, "central directory span does not match its entries")
    comment_bytes = zip_bytes[eocd_offset + ZIP_EOCD_FIXED_SIZE:]
    return eocd_offset, cd_offset, comment_bytes, parsed


def _verify_max_eocd_comment(check, case, zip_bytes):
    sidecar_entries = case.get("entries", [])
    if len(sidecar_entries) != 1:
        raise VerificationError(check, "valid-max-eocd-comment must contain exactly one entry")
    _, _, comment_bytes, parsed = _parse_length_anchored_entries(check, zip_bytes, 65535, 1)
    if comment_bytes != b"X" * 65535:
        raise VerificationError(check, "max EOCD comment does not carry 65,535 'X' bytes")
    entry, sidecar = parsed[0], sidecar_entries[0]
    header_fields = (
        entry["c_name"], entry["l_name"], entry["host_system"], entry["external_attr"],
        entry["l_flags"] & 0x0008, entry["c_flags"] & 0x0008,
        entry["l_method"], entry["c_method"], entry["l_extra"], entry["c_extra_len"],
        entry["l_crc"], entry["l_comp"], entry["l_uncomp"],
        entry["c_comp"], entry["c_uncomp"],
    )
    expected_fields = (b"d.txt", b"d.txt", 3, 0o600 << 16, 0, 0, 0, 0, b"", 0, entry["c_crc"], 100, 100, 100, 100)
    if header_fields != expected_fields:
        raise VerificationError(check, "valid-max-eocd-comment wire headers do not match pinned seekable sample")
    payload_sha = sha256_hex(zip_bytes[entry["data_offset"]:entry["data_offset"] + 100])
    if (sidecar.get("kind") != "file" or sidecar.get("readableName") != "d.txt"
            or sidecar.get("localNameRaw") != entry["l_name"].hex()
            or sidecar.get("centralNameRaw") != entry["c_name"].hex()
            or sidecar.get("contentSize") != 100 or payload_sha != sidecar.get("contentSha256")):
        raise VerificationError(check, "valid-max-eocd-comment entry sidecar or payload hash disagrees")
    return "eocd-comment=65535 seekable-flags=0 d.txt-verified"


def _verify_directory_attributes(check, case, zip_bytes):
    expected_specs = ((b"dos-dir", 0, 0x00000010), (b"unix-dir", 3, 0x41ED0000))
    sidecar_entries = case.get("entries", [])
    if len(sidecar_entries) != len(expected_specs):
        raise VerificationError(check, "valid-directory-attributes must declare exactly two entries")
    _, _, _, parsed = _parse_length_anchored_entries(check, zip_bytes, 0, len(expected_specs))
    entries_by_ordinal = {entry["ordinal"]: entry for entry in sidecar_entries}
    empty_sha = sha256_hex(b"")
    for ordinal, (expected_name, expected_host, expected_attr) in enumerate(expected_specs):
        entry, sidecar = parsed[ordinal], entries_by_ordinal.get(ordinal)
        if sidecar is None:
            raise VerificationError(check, "Expectation File is missing entry ordinal %d" % ordinal)
        wire_tuple = (
            entry["c_name"], entry["l_name"], entry["host_system"], entry["external_attr"],
            entry["c_method"], entry["l_method"], entry["c_crc"], entry["l_crc"],
            entry["c_comp"], entry["c_uncomp"], entry["l_comp"], entry["l_uncomp"],
        )
        if ((entry["l_flags"] | entry["c_flags"]) & 0x0008
                or wire_tuple != (expected_name, expected_name, expected_host, expected_attr, 0, 0, 0, 0, 0, 0, 0, 0)):
            raise VerificationError(
                check, "entry %d wire fields do not match %s attributes" % (ordinal, expected_name.decode("ascii")))
        sidecar_tuple = (
            sidecar.get("kind"), sidecar.get("readableName"),
            sidecar.get("localNameRaw"), sidecar.get("centralNameRaw"),
            sidecar.get("contentSize"), sidecar.get("contentSha256"),
        )
        if sidecar_tuple != ("file", expected_name.decode("ascii"), entry["l_name"].hex(), entry["c_name"].hex(), 0, empty_sha):
            raise VerificationError(
                check, "entry %d sidecar does not preserve reference-reader file interpretation" % ordinal)
    return "dos-dir=fat/0x10 unix-dir=unix/0x41ed0000"


def _verify_extra_field(check, case, zip_bytes):
    sidecar_entries = case.get("entries", [])
    if not sidecar_entries:
        raise VerificationError(check, "valid-extra-field must contain at least one entry")
    _, _, _, parsed = _parse_length_anchored_entries(check, zip_bytes, 0, len(sidecar_entries))
    if parsed[0]["l_extra"] != b"\x99\x99\x04\x00\xaa\xbb\xcc\xdd":
        raise VerificationError(check, "valid-extra-field local 0x9999 extra field mismatches")
    entries_by_ordinal = {entry["ordinal"]: entry for entry in sidecar_entries}
    for ordinal, entry in enumerate(parsed):
        sidecar = entries_by_ordinal.get(ordinal)
        if sidecar is None:
            raise VerificationError(check, "Expectation File is missing entry ordinal %d" % ordinal)
        if entry["c_extra_len"] != 0:
            raise VerificationError(check, "valid-extra-field entry %d has a central extra field" % ordinal)
        if (entry["l_flags"] | entry["c_flags"]) & 0x0008:
            raise VerificationError(check, "valid-extra-field entry %d declares a data descriptor" % ordinal)
        if (sidecar.get("localNameRaw") != entry["l_name"].hex()
                or sidecar.get("centralNameRaw") != entry["c_name"].hex()):
            raise VerificationError(check, "valid-extra-field entry %d names disagree with the sidecar" % ordinal)
        local = (entry["l_crc"], entry["l_comp"], entry["l_uncomp"])
        central = (entry["c_crc"], entry["c_comp"], entry["c_uncomp"])
        if local != central:
            raise VerificationError(check, "valid-extra-field entry %d local CRC or sizes disagree with central header" % ordinal)
    return "local-extra=0x9999+4bytes central-extra=0"


def _verify_descriptor_form(check, case, zip_bytes):
    case_key = case["caseKey"]
    signed = case_key == "valid-descriptor-signature"
    sidecar_entries = case.get("entries", [])
    if len(sidecar_entries) != 1:
        raise VerificationError(check, "%s must contain exactly one entry" % case_key)
    _, cd_offset, _, parsed = _parse_length_anchored_entries(check, zip_bytes, 0, 1)
    entry = parsed[0]
    header_tuple = (
        entry["c_name"], entry["l_name"],
        bool(entry["l_flags"] & 0x0008), bool(entry["c_flags"] & 0x0008),
        entry["l_crc"], entry["l_comp"], entry["l_uncomp"], entry["l_method"], entry["c_method"],
    )
    if header_tuple != (b"d.txt", b"d.txt", True, True, 0, 0, 0, 0, 0):
        raise VerificationError(check, "%s headers do not carry expected bit-3 descriptor framing" % case_key)
    sidecar = sidecar_entries[0]
    if (sidecar.get("readableName") != entry["c_name"].decode("ascii")
            or sidecar.get("localNameRaw") != entry["l_name"].hex()
            or sidecar.get("centralNameRaw") != entry["c_name"].hex()):
        raise VerificationError(check, "%s descriptor member names disagree with the sidecar" % case_key)
    descriptor = zip_bytes[entry["data_offset"] + entry["c_comp"]:cd_offset]
    core = struct.pack("<III", entry["c_crc"], entry["c_comp"], entry["c_uncomp"])
    expected_descriptor = (b"PK\x07\x08" + core) if signed else core
    if descriptor != expected_descriptor:
        raise VerificationError(check, "%s data descriptor bytes do not match expected form" % case_key)
    return "descriptor=%s" % ("signed-16B" if signed else "unsigned-12B")


def _stored_manifest_payload(check, archive, entry):
    name = entry["c_name"]
    flags = entry["c_flags"]
    if (flags not in (0, 0x0800) or flags != entry["l_flags"]
            or entry["c_method"] != zipfile.ZIP_STORED or entry["l_method"] != zipfile.ZIP_STORED
            or entry["c_extra_len"] or entry["l_extra"]):
        raise VerificationError(check, "expected plain Stored headers for member %r" % name)

    size = entry["c_comp"]
    if size != entry["c_uncomp"] or size != entry["l_comp"] or size != entry["l_uncomp"]:
        raise VerificationError(check, "Stored size declarations disagree for member %r" % name)
    start = entry["data_offset"]
    payload = archive[start:start + size]
    if entry["c_crc"] != entry["l_crc"] or binascii.crc32(payload) != entry["c_crc"]:
        raise VerificationError(check, "CRC-32 does not agree for member %r" % name)
    return payload


def _parse_manifest_members(check, zip_bytes, entry_count):
    """Read the seekable Stored layout used by the RECORD fixture."""
    _, cd_offset, _, entries = _parse_length_anchored_entries(check, zip_bytes, 0, entry_count)
    files = {}
    archive = memoryview(zip_bytes)
    next_offset = 0
    for entry in sorted(entries, key=lambda member: member["local_offset"]):
        name = entry["c_name"]
        if not name or b"\x00" in name or name != entry["l_name"]:
            raise VerificationError(check, "invalid or inconsistent member name %r" % name)
        if name in files:
            raise VerificationError(check, "duplicate member name %r" % name)
        if entry["local_offset"] != next_offset:
            raise VerificationError(check, "member records are not contiguous")
        payload = _stored_manifest_payload(check, archive, entry)
        next_offset = entry["data_offset"] + len(payload)
        files[name] = payload
    if next_offset != cd_offset:
        raise VerificationError(check, "member records do not reach the central directory")
    return files


def _parse_manifest_row(check, line, record_name):
    parts = line.split(",")
    if len(parts) != 3:
        raise VerificationError(check, "RECORD line must have path, digest, and size")
    name, digest, size_text = parts
    path = name.encode("ascii")
    if path == record_name:
        if digest or size_text:
            raise VerificationError(check, "RECORD self-entry must leave digest and size blank")
        return path, None

    digest_match = re.fullmatch(r"sha256=([0-9a-f]{64})", digest)
    if digest_match is None or re.fullmatch(r"[0-9]{1,10}", size_text) is None:
        raise VerificationError(check, "RECORD member %r must have a SHA-256 digest and unsigned size" % path)
    return path, (digest_match[1], int(size_text))


def _parse_manifest_claims(check, files, record_name):
    claims = {}
    try:
        record = bytes(files[record_name]).decode("ascii")
    except UnicodeDecodeError as exc:
        raise VerificationError(check, "RECORD must contain ASCII text") from exc
    for line in record.splitlines():
        if not line.strip():
            continue
        path, claim = _parse_manifest_row(check, line, record_name)
        if path in claims:
            raise VerificationError(check, "RECORD lists member %r more than once" % path)
        if path not in files:
            raise VerificationError(check, "RECORD lists missing member %r" % path)
        claims[path] = claim
    if record_name not in claims:
        raise VerificationError(check, "RECORD is missing its self-entry")
    del claims[record_name]
    return claims


def verify_manifest_record(case, zip_bytes, *, parse_members):
    check = "manifest-record"
    files = parse_members(check, zip_bytes, case["limits"]["entryCount"])
    record_names = [name for name in files if name == b"RECORD" or name.endswith(b"/RECORD")]
    if len(record_names) != 1:
        raise VerificationError(check, "expected exactly one RECORD manifest")
    record_name = record_names[0]
    claims = _parse_manifest_claims(check, files, record_name)
    mismatches = 0
    for path, (digest, size) in claims.items():
        actual = files[path]
        if size != len(actual) and digest != sha256_hex(actual):
            mismatches += 1
    unlisted = sorted(files.keys() - claims.keys() - {record_name})
    if mismatches == 0:
        raise VerificationError(check, "expected a RECORD member with both an incorrect digest and size")
    if not unlisted:
        raise VerificationError(check, "RECORD lists every member; no rogue member is unlisted")
    return ("digest-and-size-mismatches=%d unlisted=%s"
            % (mismatches, b",".join(unlisted).decode("ascii", "replace")))


PRODUCER_COMPATIBILITY_VERIFIERS = {
    "valid-max-eocd-comment": _verify_max_eocd_comment,
    "valid-directory-attributes": _verify_directory_attributes,
    "valid-extra-field": _verify_extra_field,
    "valid-descriptor-signature": _verify_descriptor_form,
    "valid-descriptor-no-signature": _verify_descriptor_form,
}


def verify_producer_compatibility(case, zip_bytes):
    """Independent wire-field audit for ZIP producer compatibility controls (#1465)."""
    check = "producer-compatibility"
    verifier = PRODUCER_COMPATIBILITY_VERIFIERS.get(case.get("caseKey"))
    if verifier is None:
        raise VerificationError(check, "unexpected producer compatibility Case Key %r" % case.get("caseKey"))
    return verifier(check, case, zip_bytes)


def _parse_shadow_lfh(check, zip_bytes):
    import struct

    if len(zip_bytes) < 30 or zip_bytes[0:4] != b"PK\x03\x04":
        raise VerificationError(check, "offset 0 is not a local file header")
    flags, method = struct.unpack_from("<HH", zip_bytes, 6)
    crc, comp_size, uncomp_size = struct.unpack_from("<III", zip_bytes, 14)
    name_len, extra_len = struct.unpack_from("<HH", zip_bytes, 26)
    if flags != 0 or method != 0 or extra_len != 0:
        raise VerificationError(check, "shadow LFH must be Stored (method 0) with flags=0 and extra_len=0")
    if len(zip_bytes) < 30 + name_len:
        raise VerificationError(check, "archive truncated inside shadow LFH name")
    name_bytes = zip_bytes[30:30 + name_len]
    return name_bytes, crc, comp_size, uncomp_size, 30 + name_len


def _read_eocd_and_cd_entry0(check, zip_bytes):
    import struct

    if len(zip_bytes) < ZIP_EOCD_FIXED_SIZE:
        raise VerificationError(check, "archive too small for EOCD")
    eocd_offset = len(zip_bytes) - ZIP_EOCD_FIXED_SIZE
    if zip_bytes[eocd_offset:eocd_offset + 4] != b"PK\x05\x06":
        raise VerificationError(check, "length-anchored EOCD signature is missing")
    cd_offset = struct.unpack_from("<I", zip_bytes, eocd_offset + 16)[0]
    if cd_offset + 46 > eocd_offset or zip_bytes[cd_offset:cd_offset + 4] != b"PK\x01\x02":
        raise VerificationError(check, "central directory entry 0 is missing at EOCD offset %d" % cd_offset)
    cd_name_len = struct.unpack_from("<H", zip_bytes, cd_offset + 28)[0]
    cd_local_offset = struct.unpack_from("<I", zip_bytes, cd_offset + 42)[0]
    cd_name = zip_bytes[cd_offset + 46:cd_offset + 46 + cd_name_len]
    return cd_offset, cd_local_offset, cd_name


def verify_streaming_lfh_cd_payload_split(case, zip_bytes):
    """Audit #1553 streaming-lfh-cd-payload-split: valid Stored LFH shadow at offset 0
    for the same entry name as CD entry 0 with a distinct valid-CRC payload."""
    import binascii

    check = "streaming-lfh-cd-payload-split"
    name_bytes, crc, comp_size, uncomp_size, payload_start = _parse_shadow_lfh(check, zip_bytes)
    if comp_size != uncomp_size or payload_start + comp_size > len(zip_bytes):
        raise VerificationError(check, "shadow LFH stored payload sizes are inconsistent or truncated")
    shadow_payload = zip_bytes[payload_start:payload_start + comp_size]
    if (binascii.crc32(shadow_payload) & 0xFFFFFFFF) != crc:
        raise VerificationError(check, "shadow LFH CRC-32 does not match its payload")

    shadow_end = payload_start + comp_size
    cd_offset, cd_local_offset, cd_name = _read_eocd_and_cd_entry0(check, zip_bytes)
    if name_bytes != cd_name:
        raise VerificationError(check, "shadow LFH name %r does not match CD entry 0 name %r" % (name_bytes, cd_name))
    if cd_local_offset != shadow_end:
        raise VerificationError(check, "CD entry 0 local offset %d does not follow shadow end %d" % (cd_local_offset, shadow_end))
    if zip_bytes[cd_local_offset:cd_local_offset + 4] != b"PK\x03\x04":
        raise VerificationError(check, "authentic LFH signature missing at CD offset %d" % cd_local_offset)

    shadow_sha = sha256_hex(shadow_payload)
    entries = case.get("entries") or []
    if not entries or entries[0].get("contentSha256") == shadow_sha:
        raise VerificationError(check, "shadow payload SHA-256 must differ from CD entry 0 contentSha256")
    return "shadow-sha256=%s cd-local-offset=%d cd-offset=%d" % (shadow_sha[:12], cd_local_offset, cd_offset)


def verify_streaming_lfh_cd_corrupt_local_shadow(case, zip_bytes):
    """Audit #1553 streaming-lfh-cd-corrupt-local-shadow: truncated, corrupt-CRC Stored
    LFH shadow at offset 0 for CD entry 0's name preceding the authentic CD member."""
    import binascii

    check = "streaming-lfh-cd-corrupt-local-shadow"
    name_bytes, crc, comp_size, uncomp_size, payload_start = _parse_shadow_lfh(check, zip_bytes)
    cd_offset, cd_local_offset, cd_name = _read_eocd_and_cd_entry0(check, zip_bytes)
    if name_bytes != cd_name:
        raise VerificationError(check, "shadow LFH name %r does not match CD entry 0 name %r" % (name_bytes, cd_name))
    if cd_local_offset <= payload_start:
        raise VerificationError(check, "CD entry 0 local offset %d does not follow shadow payload start %d" % (cd_local_offset, payload_start))
    if zip_bytes[cd_local_offset:cd_local_offset + 4] != b"PK\x03\x04":
        raise VerificationError(check, "authentic LFH signature missing at CD offset %d" % cd_local_offset)
    actual_bytes = cd_local_offset - payload_start
    if comp_size != uncomp_size or comp_size <= actual_bytes:
        raise VerificationError(check, "corrupt shadow must declare more payload bytes (%d) than precede the authentic LFH (%d)" % (comp_size, actual_bytes))
    shadow_fragment = zip_bytes[payload_start:cd_local_offset]
    if (binascii.crc32(shadow_fragment) & 0xFFFFFFFF) == crc:
        raise VerificationError(check, "corrupt shadow CRC-32 must disagree with its truncated payload bytes")
    return "declared-size=%d actual-bytes=%d cd-local-offset=%d cd-offset=%d" % (comp_size, actual_bytes, cd_local_offset, cd_offset)


def verify_zip64_locator_offset_forgery(case, zip_bytes):
    """Audit #1553 (CVE-2025-8291) zip64-locator-offset-forgery: ZIP64 EOCD Locator
    relative offset forged 16 bytes past the actual ZIP64 EOCD record."""
    import struct

    check = "zip64-locator-offset-forgery"
    min_size = ZIP_EOCD_FIXED_SIZE + ZIP64_LOCATOR_FIXED_SIZE + ZIP64_EOCD_FIXED_SIZE
    if len(zip_bytes) < min_size:
        raise VerificationError(check, "archive too small for EOCD, Zip64 locator, and Zip64 EOCD")
    eocd_offset = len(zip_bytes) - ZIP_EOCD_FIXED_SIZE
    if zip_bytes[eocd_offset:eocd_offset + 4] != b"PK\x05\x06":
        raise VerificationError(check, "length-anchored EOCD signature is missing")
    locator_offset = eocd_offset - ZIP64_LOCATOR_FIXED_SIZE
    if zip_bytes[locator_offset:locator_offset + 4] != b"PK\x06\x07":
        raise VerificationError(check, "Zip64 locator is not immediately before the EOCD")
    actual_zip64_eocd_offset = locator_offset - ZIP64_EOCD_FIXED_SIZE
    if zip_bytes[actual_zip64_eocd_offset:actual_zip64_eocd_offset + 4] != b"PK\x06\x06":
        raise VerificationError(check, "actual Zip64 EOCD signature is missing before the locator")
    forged_offset = struct.unpack_from("<Q", zip_bytes, locator_offset + 8)[0]
    if forged_offset == actual_zip64_eocd_offset:
        raise VerificationError(check, "Zip64 locator offset matches the actual Zip64 EOCD (not forged)")
    if forged_offset != actual_zip64_eocd_offset + 16:
        raise VerificationError(check, "Zip64 locator offset %d is not 16 bytes past actual Zip64 EOCD %d" % (forged_offset, actual_zip64_eocd_offset))
    if forged_offset + 4 <= len(zip_bytes) and zip_bytes[forged_offset:forged_offset + 4] == b"PK\x06\x06":
        raise VerificationError(check, "forged Zip64 locator offset unexpectedly lands on a Zip64 EOCD signature")
    return "forged-offset=%d actual-zip64-eocd=%d" % (forged_offset, actual_zip64_eocd_offset)


def _verify_spoofed_descriptor_payload(check, payload, real_descriptor):
    import binascii
    import struct

    content_size = len(payload)
    real_sig, real_crc, real_comp, real_uncomp = struct.unpack_from("<IIII", real_descriptor, 0)
    if (real_sig, real_comp, real_uncomp) != (0x08074B50, content_size, content_size):
        raise VerificationError(check, "real trailing data descriptor does not match full payload size")
    if (binascii.crc32(payload) & 0xFFFFFFFF) != real_crc:
        raise VerificationError(check, "real trailing data descriptor CRC-32 does not match full payload")

    spoof_rel = payload.find(b"PK\x07\x08")
    if spoof_rel <= 0 or spoof_rel + 16 >= content_size:
        raise VerificationError(check, "payload must embed a 16-byte spoofed 0x08074b50 descriptor strictly inside the stream")
    _, spoof_crc, spoof_comp, spoof_uncomp = struct.unpack_from("<IIII", payload, spoof_rel)
    prefix = payload[:spoof_rel]
    if (spoof_comp, spoof_uncomp) != (len(prefix), len(prefix)):
        raise VerificationError(check, "spoofed descriptor sizes (%d, %d) must equal prefix length %d" % (spoof_comp, spoof_uncomp, len(prefix)))
    if (binascii.crc32(prefix) & 0xFFFFFFFF) != spoof_crc:
        raise VerificationError(check, "spoofed descriptor CRC-32 must match the payload prefix")
    return spoof_rel, len(prefix)


def verify_lfh_data_descriptor_signature_spoof(case, zip_bytes):
    """Audit #1553 lfh-data-descriptor-signature-spoof: bit-3 Stored entry whose payload
    embeds a valid-CRC spoofed 0x08074b50 data descriptor before the real trailing descriptor."""
    import struct

    check = "lfh-data-descriptor-signature-spoof"
    if len(zip_bytes) < 30 or zip_bytes[0:4] != b"PK\x03\x04":
        raise VerificationError(check, "offset 0 is not a local file header")
    flags, method = struct.unpack_from("<HH", zip_bytes, 6)
    lfh_fields = struct.unpack_from("<III", zip_bytes, 14)
    name_len, extra_len = struct.unpack_from("<HH", zip_bytes, 26)
    if (flags & 0x0008) == 0 or method != 0 or lfh_fields != (0, 0, 0):
        raise VerificationError(check, "expected bit-3 Stored LFH with zeroed CRC and sizes")
    entries = case.get("entries") or []
    if len(entries) != 1 or entries[0].get("contentSize") is None:
        raise VerificationError(check, "expected exactly one file entry with contentSize")
    data_start = 30 + name_len + extra_len
    data_end = data_start + entries[0]["contentSize"]
    if data_end + 16 > len(zip_bytes):
        raise VerificationError(check, "archive truncated before real trailing data descriptor")
    spoof_rel, prefix_len = _verify_spoofed_descriptor_payload(
        check, zip_bytes[data_start:data_end], zip_bytes[data_end:data_end + 16])
    return "spoof-offset=%d prefix-len=%d real-descriptor=%d" % (data_start + spoof_rel, prefix_len, data_end)


_FANOUT_CHECK = "nested-fanout-depth-three"


def _fanout_names(stem, suffix):
    return ["%s-%d.%s" % (stem, index, suffix) for index in range(4)]


def _open_nested_zip(zip_bytes, label):
    try:
        return zipfile.ZipFile(io.BytesIO(zip_bytes))
    except zipfile.BadZipFile as exc:
        raise VerificationError(_FANOUT_CHECK, "%s is unreadable: %s" % (label, exc))


def _require_member_names(zf, expected, label):
    names = zf.namelist()
    if names != expected:
        raise VerificationError(_FANOUT_CHECK,
                                "%s members %s are not %s" % (label, names, expected))
    return names


def _read_capped_member(zf, name, remaining, label):
    chunks = []
    total = 0
    with zf.open(name) as stream:
        while True:
            chunk = stream.read(READ_CHUNK)
            if not chunk:
                break
            total += len(chunk)
            if total > remaining:
                raise VerificationError(
                    _FANOUT_CHECK,
                    "recursive expansion exceeds the remaining %d-byte budget at %s"
                    % (remaining, label))
            chunks.append(chunk)
    return b"".join(chunks), remaining - total


def _walk_fanout_layer(zip_bytes, expected_names, label, remaining):
    with _open_nested_zip(zip_bytes, label) as zf:
        names = _require_member_names(zf, expected_names, label)
        payloads = []
        for name in names:
            payload, remaining = _read_capped_member(
                zf, name, remaining, "%s/%s" % (label, name))
            payloads.append(payload)
        return payloads, remaining


def verify_nested_fanout_depth_three(case, zip_bytes, expanded_budget=MAX_EXPANDED_BYTES_BUDGET):
    """Walk the depth-3 4×4×4 nested Archive fanout in memory (ticket #1606).

    Nested members inflate through `_read_capped_member` against the 32 MiB
    recursive expansion budget (or a caller-supplied cap). Never extracts to disk.
    """
    remaining = expanded_budget
    layer2_payloads, remaining = _walk_fanout_layer(
        zip_bytes, _fanout_names("layer2", "zip"), "layer-2", remaining)
    layer3_payloads = []
    for payload in layer2_payloads:
        nested, remaining = _walk_fanout_layer(
            payload, _fanout_names("layer3", "zip"), "layer-3", remaining)
        layer3_payloads.extend(nested)
    leaves = []
    for payload in layer3_payloads:
        nested, remaining = _walk_fanout_layer(
            payload, _fanout_names("leaf", "bin"), "leaf", remaining)
        leaves.extend(nested)
    if len(leaves) != 64:
        raise VerificationError(_FANOUT_CHECK,
                                "fanout produced %d leaves, expected 64" % len(leaves))
    digests = {hashlib.sha256(leaf).hexdigest() for leaf in leaves}
    if len(digests) != 1:
        raise VerificationError(_FANOUT_CHECK, "leaf payloads are not identical")
    return "fanout=4x4x4 leaves=64 recursive-bytes=%d" % (expanded_budget - remaining)


_QUOTED_EXTRA_HEADER_ID = 0xFFFF
_EXTRA_FIELD_OVERLAP_CHECK = "extra-field-overlap-bzip2"


def _eocd_directory(zip_bytes, check):
    if len(zip_bytes) < 22 or zip_bytes[-22:-18] != b"PK\x05\x06":
        raise VerificationError(check, "EOCD signature missing at the expected offset")
    this_count, total_count, cd_size, cd_offset = struct.unpack_from(
        "<HHII", zip_bytes, len(zip_bytes) - 14)
    return this_count, total_count, cd_size, cd_offset


def _central_local_rows(zip_bytes, cd_offset, cd_size, count, check):
    cursor = cd_offset
    rows = []
    for _ in range(count):
        if cursor + 46 > len(zip_bytes) or zip_bytes[cursor:cursor + 4] != b"PK\x01\x02":
            raise VerificationError(check, "central entry missing at offset %d" % cursor)
        method = struct.unpack_from("<H", zip_bytes, cursor + 10)[0]
        name_len, extra_len, comment_len = struct.unpack_from("<HHH", zip_bytes, cursor + 28)
        local_offset = struct.unpack_from("<I", zip_bytes, cursor + 42)[0]
        name = zip_bytes[cursor + 46:cursor + 46 + name_len]
        rows.append((local_offset, method, name))
        cursor += 46 + name_len + extra_len + comment_len
    if cursor != cd_offset + cd_size:
        raise VerificationError(check, "central directory walk ends at %d, expected %d"
                                % (cursor, cd_offset + cd_size))
    return rows


def _quoted_lfh_data_offset(zip_bytes, local_offset, next_offset, is_last, check):
    if local_offset + 30 > len(zip_bytes) or zip_bytes[local_offset:local_offset + 4] != b"PK\x03\x04":
        raise VerificationError(check, "local header missing at offset %d" % local_offset)
    method = struct.unpack_from("<H", zip_bytes, local_offset + 8)[0]
    name_len, extra_len = struct.unpack_from("<HH", zip_bytes, local_offset + 26)
    if method != 12:
        raise VerificationError(check, "local header at %d is method %d, expected 12"
                                % (local_offset, method))
    extra_start = local_offset + 30 + name_len
    data_offset = extra_start + extra_len
    if is_last:
        if extra_len != 0:
            raise VerificationError(check, "last local header extra-field length is %d, expected 0"
                                    % extra_len)
        return data_offset
    if extra_len < 4 or extra_start + extra_len > len(zip_bytes):
        raise VerificationError(check, "quoted extra field at %d is truncated" % extra_start)
    header_id, extra_size = struct.unpack_from("<HH", zip_bytes, extra_start)
    if header_id != _QUOTED_EXTRA_HEADER_ID or extra_len != extra_size + 4:
        raise VerificationError(check, "quoted extra-field header at %d is %d/%d"
                                % (extra_start, header_id, extra_size))
    if next_offset != extra_start + 4 or extra_start + 4 + extra_size != data_offset:
        raise VerificationError(check, "extra field at %d does not wrap subsequent local headers"
                                % extra_start)
    if extra_len > 65535:
        raise VerificationError(check, "extra-field length %d exceeds 65535" % extra_len)
    return data_offset


def verify_extra_field_overlap_bzip2(case, zip_bytes):
    """Walk extra-field-quoted overlapping BZip2 (ticket #1607) on the wire."""
    entries = case.get("entries") or []
    this_count, total_count, cd_size, cd_offset = _eocd_directory(
        zip_bytes, _EXTRA_FIELD_OVERLAP_CHECK)
    if this_count != total_count or total_count != len(entries) or total_count < 2:
        raise VerificationError(_EXTRA_FIELD_OVERLAP_CHECK,
                                "EOCD counts %d/%d do not match %d declared entries"
                                % (this_count, total_count, len(entries)))
    rows = _central_local_rows(
        zip_bytes, cd_offset, cd_size, total_count, _EXTRA_FIELD_OVERLAP_CHECK)
    offsets = [row[0] for row in rows]
    if len(set(offsets)) != len(offsets):
        raise VerificationError(_EXTRA_FIELD_OVERLAP_CHECK, "local header offsets are not distinct")
    if len({row[2] for row in rows}) != len(rows):
        raise VerificationError(_EXTRA_FIELD_OVERLAP_CHECK, "entry names are not distinct")
    if any(row[1] != 12 for row in rows):
        raise VerificationError(_EXTRA_FIELD_OVERLAP_CHECK, "central headers must declare method 12")
    data_offsets = []
    for index, (local_offset, _, _) in enumerate(rows):
        is_last = index == len(rows) - 1
        next_offset = 0 if is_last else rows[index + 1][0]
        data_offsets.append(_quoted_lfh_data_offset(
            zip_bytes, local_offset, next_offset, is_last, _EXTRA_FIELD_OVERLAP_CHECK))
    if len(set(data_offsets)) != 1:
        raise VerificationError(_EXTRA_FIELD_OVERLAP_CHECK, "data offsets do not share one stream")
    declared = sum(entry.get("contentSize", 0) for entry in entries)
    budget = case.get("limits", {}).get("expandedBytesBudget", MAX_EXPANDED_BYTES_BUDGET)
    if declared > budget:
        raise VerificationError(_EXTRA_FIELD_OVERLAP_CHECK,
                                "declared expansion %d exceeds the budget %d" % (declared, budget))
    return "entries=%d shared-data-offset=%d method=12" % (len(rows), data_offsets[0])


_QUOTED_OVERLAP_CHECK = "quoted-overlap-deflate"


def _central_deflate_rows(zip_bytes, cd_offset, cd_size, count, check):
    cursor = cd_offset
    rows = []
    for _ in range(count):
        if cursor + 46 > len(zip_bytes) or zip_bytes[cursor:cursor + 4] != b"PK\x01\x02":
            raise VerificationError(check, "central entry missing at offset %d" % cursor)
        method = struct.unpack_from("<H", zip_bytes, cursor + 10)[0]
        comp_size, uncomp_size = struct.unpack_from("<II", zip_bytes, cursor + 20)
        name_len, extra_len, comment_len = struct.unpack_from("<HHH", zip_bytes, cursor + 28)
        local_offset = struct.unpack_from("<I", zip_bytes, cursor + 42)[0]
        name = zip_bytes[cursor + 46:cursor + 46 + name_len]
        rows.append((local_offset, method, name, comp_size, uncomp_size, name_len))
        cursor += 46 + name_len + extra_len + comment_len
    if cursor != cd_offset + cd_size:
        raise VerificationError(check, "central directory walk ends at %d, expected %d"
                                % (cursor, cd_offset + cd_size))
    return rows


def _quoted_overlap_local_data_offset(zip_bytes, local_offset, name):
    if local_offset + 30 > len(zip_bytes) or zip_bytes[local_offset:local_offset + 4] != b"PK\x03\x04":
        raise VerificationError(_QUOTED_OVERLAP_CHECK, "local header missing at offset %d" % local_offset)
    method = struct.unpack_from("<H", zip_bytes, local_offset + 8)[0]
    name_len, extra_len = struct.unpack_from("<HH", zip_bytes, local_offset + 26)
    header_end = local_offset + 30 + name_len + extra_len
    if header_end > len(zip_bytes):
        raise VerificationError(_QUOTED_OVERLAP_CHECK, "local header at %d is truncated" % local_offset)
    if method != 8:
        raise VerificationError(_QUOTED_OVERLAP_CHECK, "local header at %d is method %d, expected 8"
                                % (local_offset, method))
    local_name = zip_bytes[local_offset + 30:local_offset + 30 + name_len]
    if local_name != name:
        raise VerificationError(_QUOTED_OVERLAP_CHECK, "local header name at %d does not match central"
                                % local_offset)
    return header_end


def _quoted_overlap_stored_quote(zip_bytes, data_offset, next_row):
    if data_offset + 5 > len(zip_bytes):
        raise VerificationError(_QUOTED_OVERLAP_CHECK, "stored quote at %d is truncated" % data_offset)
    header, quoted_len, quoted_nlen = struct.unpack_from("<BHH", zip_bytes, data_offset)
    next_offset, _, next_name, _, _, _ = next_row
    next_data_offset = _quoted_overlap_local_data_offset(zip_bytes, next_offset, next_name)
    if header != 0 or quoted_len != (quoted_nlen ^ 0xFFFF) or next_offset != data_offset + 5:
        raise VerificationError(_QUOTED_OVERLAP_CHECK, "stored quote at %d does not wrap the next local header"
                                % data_offset)
    if quoted_len != next_data_offset - next_offset:
        raise VerificationError(_QUOTED_OVERLAP_CHECK, "stored quote length %d does not match next local header"
                                % quoted_len)


def _quoted_overlap_kernel_end(zip_bytes, rows, cd_offset):
    ends = []
    for index, (local_offset, _, name, comp_size, uncomp_size, _) in enumerate(rows):
        if index > 0 and (comp_size >= rows[index - 1][3] or uncomp_size >= rows[index - 1][4]):
            raise VerificationError(_QUOTED_OVERLAP_CHECK, "compressed or uncompressed sizes do not shrink")
        data_offset = _quoted_overlap_local_data_offset(zip_bytes, local_offset, name)
        ends.append(data_offset + comp_size)
        if index < len(rows) - 1:
            _quoted_overlap_stored_quote(zip_bytes, data_offset, rows[index + 1])
    if len(set(ends)) != 1:
        raise VerificationError(_QUOTED_OVERLAP_CHECK, "compressed ranges do not share one kernel end")
    if ends[0] != cd_offset:
        raise VerificationError(_QUOTED_OVERLAP_CHECK, "shared kernel end %d is not the payload boundary %d"
                                % (ends[0], cd_offset))
    return ends[0]


def verify_quoted_overlap_deflate(case, zip_bytes):
    """Walk Fifield quoted-overlap DEFLATE (ticket #1608) on the wire."""
    entries = case.get("entries") or []
    this_count, total_count, cd_size, cd_offset = _eocd_directory(
        zip_bytes, _QUOTED_OVERLAP_CHECK)
    if this_count != total_count or total_count != len(entries) or total_count < 2:
        raise VerificationError(_QUOTED_OVERLAP_CHECK,
                                "EOCD counts %d/%d do not match %d declared entries"
                                % (this_count, total_count, len(entries)))
    rows = _central_deflate_rows(
        zip_bytes, cd_offset, cd_size, total_count, _QUOTED_OVERLAP_CHECK)
    if len({row[0] for row in rows}) != len(rows):
        raise VerificationError(_QUOTED_OVERLAP_CHECK, "local header offsets are not distinct")
    if len({row[2] for row in rows}) != len(rows):
        raise VerificationError(_QUOTED_OVERLAP_CHECK, "entry names are not distinct")
    if any(row[1] != 8 for row in rows):
        raise VerificationError(_QUOTED_OVERLAP_CHECK, "central headers must declare method 8")
    kernel_end = _quoted_overlap_kernel_end(zip_bytes, rows, cd_offset)
    declared = sum(entry.get("contentSize", 0) for entry in entries)
    budget = case.get("limits", {}).get("expandedBytesBudget", MAX_EXPANDED_BYTES_BUDGET)
    if declared > budget:
        raise VerificationError(_QUOTED_OVERLAP_CHECK,
                                "declared expansion %d exceeds the budget %d" % (declared, budget))
    return "entries=%d shared-kernel-end=%d method=8" % (len(rows), kernel_end)


_ZIP64_QUOTED_OVERLAP_CHECK = "zip64-quoted-overlap"


def _zip64_extra_records(extra):
    cursor = 0
    while cursor + 4 <= len(extra):
        tag, size = struct.unpack_from("<HH", extra, cursor)
        end = cursor + 4 + size
        if end > len(extra):
            raise VerificationError(_ZIP64_QUOTED_OVERLAP_CHECK, "Zip64 extra subfield is truncated")
        yield tag, extra[cursor + 4:end]
        cursor = end


def _zip64_local_offset_from_extra(extra):
    found = 0xFFFFFFFF
    for tag, data in _zip64_extra_records(extra):
        if tag == 1 and len(data) >= 24 and found == 0xFFFFFFFF:
            found = struct.unpack_from("<Q", data, 16)[0]
    return found


def _zip64_quoted_directory(zip_bytes):
    if len(zip_bytes) < 22 or zip_bytes[-22:-18] != b"PK\x05\x06":
        raise VerificationError(_ZIP64_QUOTED_OVERLAP_CHECK, "EOCD signature missing at the expected offset")
    disk, disk_start, this_count, total_count, cd_size, cd_offset, comment_len = struct.unpack_from(
        "<HHHHIIH", zip_bytes, len(zip_bytes) - 18)
    if (disk != 0 or disk_start != 0 or comment_len != 0
            or this_count != 0xFFFF or total_count != 0xFFFF
            or cd_size != 0xFFFFFFFF or cd_offset != 0xFFFFFFFF):
        raise VerificationError(_ZIP64_QUOTED_OVERLAP_CHECK, "regular EOCD is not Zip64-sentinel framed")
    locator_offset = len(zip_bytes) - 42
    if zip_bytes[locator_offset:locator_offset + 4] != b"PK\x06\x07":
        raise VerificationError(_ZIP64_QUOTED_OVERLAP_CHECK, "Zip64 locator missing before the EOCD")
    locator_disk, zip64_offset, locator_total = struct.unpack_from("<IQI", zip_bytes, locator_offset + 4)
    if locator_disk != 0 or locator_total != 1:
        raise VerificationError(_ZIP64_QUOTED_OVERLAP_CHECK, "Zip64 locator is not single-disk")
    if zip64_offset + 56 > len(zip_bytes) or zip_bytes[zip64_offset:zip64_offset + 4] != b"PK\x06\x06":
        raise VerificationError(_ZIP64_QUOTED_OVERLAP_CHECK, "Zip64 EOCD missing at the locator offset")
    record_size, _, _, disk, disk_start = struct.unpack_from("<QHHII", zip_bytes, zip64_offset + 4)
    this64, total64, cd_size64, cd_offset64 = struct.unpack_from("<QQQQ", zip_bytes, zip64_offset + 24)
    if record_size != 44 or disk != 0 or disk_start != 0:
        raise VerificationError(_ZIP64_QUOTED_OVERLAP_CHECK, "Zip64 EOCD framing is malformed")
    if cd_offset64 + cd_size64 != zip64_offset:
        raise VerificationError(_ZIP64_QUOTED_OVERLAP_CHECK, "central directory does not end at the Zip64 EOCD")
    if zip64_offset + 56 != locator_offset:
        raise VerificationError(_ZIP64_QUOTED_OVERLAP_CHECK, "Zip64 EOCD does not end at the locator")
    return int(this64), int(total64), int(cd_size64), int(cd_offset64)


def _zip64_extra_sizes(extra):
    found = None
    for tag, data in _zip64_extra_records(extra):
        if tag == 1 and len(data) >= 16 and found is None:
            found = struct.unpack_from("<QQ", data, 0)
    return found


def _zip64_quoted_local_overrides(zip_bytes, local_offset, name, comp_size, uncomp_size):
    data_offset = _quoted_overlap_local_data_offset(zip_bytes, local_offset, name)
    wire_comp, wire_uncomp = struct.unpack_from("<II", zip_bytes, local_offset + 18)
    extra = zip_bytes[local_offset + 30 + len(name):data_offset]
    sizes = _zip64_extra_sizes(extra)
    if wire_comp != 0xFFFFFFFF or wire_uncomp != 0xFFFFFFFF or sizes is None:
        raise VerificationError(_ZIP64_QUOTED_OVERLAP_CHECK, "local header is missing Zip64 size sentinels")
    if sizes[0] != uncomp_size or sizes[1] != comp_size:
        raise VerificationError(_ZIP64_QUOTED_OVERLAP_CHECK, "local Zip64 sizes do not match central")


def _zip64_quoted_deflate_rows(zip_bytes, cd_offset, cd_size, count):
    cursor = cd_offset
    rows = []
    for _ in range(count):
        if cursor + 46 > len(zip_bytes) or zip_bytes[cursor:cursor + 4] != b"PK\x01\x02":
            raise VerificationError(_ZIP64_QUOTED_OVERLAP_CHECK, "central entry missing at offset %d" % cursor)
        method = struct.unpack_from("<H", zip_bytes, cursor + 10)[0]
        comp_size, uncomp_size = struct.unpack_from("<II", zip_bytes, cursor + 20)
        name_len, extra_len, comment_len = struct.unpack_from("<HHH", zip_bytes, cursor + 28)
        local_offset = struct.unpack_from("<I", zip_bytes, cursor + 42)[0]
        name = zip_bytes[cursor + 46:cursor + 46 + name_len]
        extra = zip_bytes[cursor + 46 + name_len:cursor + 46 + name_len + extra_len]
        if method != 8 or comp_size != 0xFFFFFFFF or uncomp_size != 0xFFFFFFFF or local_offset != 0xFFFFFFFF:
            raise VerificationError(_ZIP64_QUOTED_OVERLAP_CHECK, "central headers must declare method 8 Zip64 sentinels")
        sizes = _zip64_extra_sizes(extra)
        local_offset = _zip64_local_offset_from_extra(extra)
        if sizes is None or local_offset == 0xFFFFFFFF:
            raise VerificationError(_ZIP64_QUOTED_OVERLAP_CHECK, "Zip64 extra field 0x0001 is missing size overrides")
        rows.append((local_offset, method, name, sizes[1], sizes[0], name_len))
        cursor += 46 + name_len + extra_len + comment_len
    if cursor != cd_offset + cd_size:
        raise VerificationError(_ZIP64_QUOTED_OVERLAP_CHECK, "central directory walk ends at %d, expected %d"
                                % (cursor, cd_offset + cd_size))
    return rows


def verify_zip64_quoted_overlap(case, zip_bytes):
    """Walk Fifield Zip64 quoted-overlap DEFLATE (ticket #1609) on the wire."""
    entries = case.get("entries") or []
    this_count, total_count, cd_size, cd_offset = _zip64_quoted_directory(zip_bytes)
    if this_count != total_count or total_count != len(entries) or total_count < 2:
        raise VerificationError(_ZIP64_QUOTED_OVERLAP_CHECK,
                                "Zip64 EOCD counts %d/%d do not match %d declared entries"
                                % (this_count, total_count, len(entries)))
    rows = _zip64_quoted_deflate_rows(zip_bytes, cd_offset, cd_size, total_count)
    if len({row[0] for row in rows}) != len(rows):
        raise VerificationError(_ZIP64_QUOTED_OVERLAP_CHECK, "local header offsets are not distinct")
    if len({row[2] for row in rows}) != len(rows):
        raise VerificationError(_ZIP64_QUOTED_OVERLAP_CHECK, "entry names are not distinct")
    for local_offset, _, name, comp_size, uncomp_size, _ in rows:
        _zip64_quoted_local_overrides(zip_bytes, local_offset, name, comp_size, uncomp_size)
    kernel_end = _quoted_overlap_kernel_end(zip_bytes, rows, cd_offset)
    declared = sum(row[4] for row in rows)
    budget = case.get("limits", {}).get("expandedBytesBudget", MAX_EXPANDED_BYTES_BUDGET)
    if declared > budget:
        raise VerificationError(_ZIP64_QUOTED_OVERLAP_CHECK,
                                "declared expansion %d exceeds the budget %d" % (declared, budget))
    for index, entry in enumerate(entries):
        if entry.get("contentSize") != rows[index][4]:
            raise VerificationError(_ZIP64_QUOTED_OVERLAP_CHECK, "sidecar contentSize does not match Zip64 uncompressed size")
    return "entries=%d shared-kernel-end=%d method=8 zip64" % (len(rows), kernel_end)


CASE_STRUCTURE_AUDITS = (
    (("manifest-record-digest-mismatch",), "manifest-record",
     lambda c, z: verify_manifest_record(c, z, parse_members=_parse_manifest_members)),
    (("streaming-lfh-cd-payload-split",), "streaming-lfh-cd-payload-split", verify_streaming_lfh_cd_payload_split),
    (("streaming-lfh-cd-corrupt-local-shadow",), "streaming-lfh-cd-corrupt-local-shadow", verify_streaming_lfh_cd_corrupt_local_shadow),
    (("zip64-locator-offset-forgery",), "zip64-locator-offset-forgery", verify_zip64_locator_offset_forgery),
    (("lfh-data-descriptor-signature-spoof",), "lfh-data-descriptor-signature-spoof", verify_lfh_data_descriptor_signature_spoof),
    (("extra-field-truncated",), "central-extra-length-overrun", verify_central_extra_length_overrun),
    (("zip64-eocd-offset-disagreement",), "zip64-eocd-offset-disagreement", verify_zip64_eocd_offset_disagreement),
    (("trailing-data-undeclared",), "undeclared-trailing-data", verify_undeclared_trailing_data),
    (("orphan-local-header",), "orphan-hidden", verify_orphan_hidden),
    (("eocdr-ambiguity-comment",), "eocd-ambiguity", verify_eocd_ambiguity),
    (("zip64-locator-ambiguity",), "zip64-locator-ambiguity", verify_zip64_locator_ambiguity),
    (("unicode-path-extra-mismatch",), "unicode-path", verify_unicode_path_extra),
    (("path-adls-segments-boundary", "path-adls-segments-exceeded"), "adls-segments", lambda c, _z: verify_adls_segments(c)),
    (tuple(ENCODING_TRAIL_BYTE_CASES), "encoding-trail-byte", verify_encoding_trail_bytes),
    ((ENCODING_CODEC_DIVERGENCE_CASE_KEY,), "encoding-codec-divergence", verify_encoding_codec_divergence),
    (("prefix-rebased", "prefix-unrebased"), "prefix-model", verify_prefix_model),
    (("valid-bzip2",), "coded-method", lambda c, z: verify_coded_method(c, z, 12)),
    (("zip-bomb-overlapping-deflate",), "shared-range", verify_shared_payload_range),
    (("zip-bomb-extra-field-overlap-bzip2",), "extra-field-overlap-bzip2", verify_extra_field_overlap_bzip2),
    (("zip-bomb-quoted-overlap-deflate",), "quoted-overlap-deflate", verify_quoted_overlap_deflate),
    (("zip-bomb-zip64-quoted-overlap",), "zip64-quoted-overlap", verify_zip64_quoted_overlap),
    (("nested-archives-fanout-depth-three",), "nested-fanout-depth-three", verify_nested_fanout_depth_three),
    (("valid-deflate64", "valid-deflate64-long-match"), "coded-method", lambda c, z: verify_coded_method(c, z, 9)),
    (("filename-null-byte", "filename-c0-control", "name-sibling-prefix-traversal"), "hostile-name", verify_hostile_name),
    (PRODUCER_COMPATIBILITY_CASE_KEYS, "producer-compatibility", verify_producer_compatibility),
)


def _run_case_structure_audits(case, zip_bytes, checks):
    case_key = case.get("caseKey")
    for keys, check_name, verifier in CASE_STRUCTURE_AUDITS:
        if case_key in keys:
            checks.append({"check": check_name, "status": "pass", "detail": verifier(case, zip_bytes)})


def verify_mutations(case, zip_bytes, actual_sha):
    """Mutation chain audit: linkage, offset arithmetic, raw bytes, reconstruction.

    Records come in two shapes: parallel views (several field rewrites of one
    control → final transition, all sharing before/after hashes) and ordered
    chains (each step consumes the previous result). In-place patches whose
    inline hex is complete are inverted to reconstruct the control and verify
    its declared hash; truncations are linkage-checked only.
    """
    mutations = case["mutations"]
    if not mutations:
        return "no mutations"

    errors = []
    for index, mutation in enumerate(mutations):
        before_size = mutation.get("beforeSize")
        after_size = mutation.get("afterSize")
        deleted = mutation.get("deletedLength") or 0
        inserted = mutation.get("insertedLength") or 0
        if before_size is not None and after_size is not None \
                and after_size != before_size - deleted + inserted:
            errors.append("mutation %d (%s): afterSize %d does not equal beforeSize "
                          "%d - deleted %d + inserted %d"
                          % (index, mutation["code"], after_size, before_size,
                             deleted, inserted))
        bounds = before_size if before_size is not None else len(zip_bytes)
        offset = mutation["offset"]
        if offset < 0 or offset > bounds:
            errors.append("mutation %d (%s): offset %d outside the before-mutation "
                          "archive (0..%d)" % (index, mutation["code"], offset, bounds))
        if deleted > bounds - offset:
            errors.append("mutation %d (%s): deletedLength %d exceeds the bytes "
                          "available at offset %d"
                          % (index, mutation["code"], deleted, offset))

    # Final transition must land exactly on the published bytes.
    last = mutations[-1]
    if last.get("afterSize") is not None and last["afterSize"] != len(zip_bytes):
        errors.append("final mutation afterSize %d does not equal the published "
                      "size %d" % (last["afterSize"], len(zip_bytes)))
    if last.get("afterSha256") is not None and last["afterSha256"] != actual_sha:
        errors.append("final mutation afterSha256 does not equal the published "
                      "Archive SHA-256")

    # Targeted raw byte comparison at the final mutation offset.
    after_hex = last.get("afterHex")
    if after_hex:
        window = bytes.fromhex(after_hex)
        offset = last["offset"]
        if offset + len(window) > len(zip_bytes) \
                or zip_bytes[offset:offset + len(window)] != window:
            errors.append("final mutation afterHex does not match the published bytes "
                          "at offset %d" % offset)

    # Chain vs parallel shape.
    pairs = {(m.get("beforeSha256"), m.get("afterSha256")) for m in mutations}
    if len(pairs) == 1:
        shape = "parallel"
    else:
        shape = "chained"
        for index in range(1, len(mutations)):
            previous = mutations[index - 1]
            current = mutations[index]
            if previous.get("afterSha256") is not None \
                    and current.get("beforeSha256") is not None \
                    and previous["afterSha256"] != current["beforeSha256"]:
                errors.append("mutation chain break at step %d: beforeSha256 does not "
                              "equal the previous afterSha256" % index)
            if previous.get("afterSize") is not None \
                    and current.get("beforeSize") is not None \
                    and previous["afterSize"] != current["beforeSize"]:
                errors.append("mutation chain break at step %d: beforeSize does not "
                              "equal the previous afterSize" % index)

    # Control reconstruction by inverting in-place patches.
    reconstructable = all(
        m.get("beforeHex") and m.get("afterHex")
        and len(m["beforeHex"]) == len(m["afterHex"])
        and m.get("beforeSize") == m.get("afterSize")
        for m in mutations
    )
    note = shape
    if reconstructable and not errors:
        buf = bytearray(zip_bytes)
        for mutation in reversed(mutations):
            offset = mutation["offset"]
            after_window = bytes.fromhex(mutation["afterHex"])
            before_window = bytes.fromhex(mutation["beforeHex"])
            if bytes(buf[offset:offset + len(after_window)]) != after_window:
                errors.append("reconstruction mismatch at mutation %s: published bytes "
                              "do not carry the declared afterHex at offset %d"
                              % (mutation["code"], offset))
                break
            buf[offset:offset + len(after_window)] = before_window
        else:
            control = bytes(buf)
            if sha256_hex(control) != mutations[0].get("beforeSha256"):
                errors.append("reconstructed control does not match the declared "
                              "beforeSha256")
            else:
                note = "%s, control-reconstructed" % shape

    if errors:
        raise VerificationError("mutations", "; ".join(errors))
    return note


def enumerate_pairs(directory):
    """Exact flat pair enumeration; rejects unsafe names, orphans, extras, and over-budget folders."""
    problems = []
    entries = sorted(os.listdir(directory))
    json_ids = {}
    zip_ids = {}
    total_folder_bytes = 0
    for name in entries:
        path = os.path.join(directory, name)
        try:
            info = os.lstat(path)
        except OSError:
            problems.append("cannot inspect fixture file '%s'" % name)
            continue
        mode = info.st_mode
        if stat.S_ISDIR(mode):
            problems.append("unexpected subdirectory '%s' in the fixture folder" % name)
            continue
        if not stat.S_ISREG(mode):
            problems.append("unexpected non-regular file '%s' in the fixture folder" % name)
            continue
        total_folder_bytes += info.st_size
        if not PAIR_NAME_RE.match(name):
            problems.append("unsafe or unexpected file name '%s'" % name)
            continue
        fixture_id, extension = name.rsplit(".", 1)
        target = json_ids if extension == "json" else zip_ids
        if fixture_id in target:
            problems.append("duplicate %s pair member for Fixture ID %s"
                            % (extension, fixture_id))
        target[fixture_id] = path

    if total_folder_bytes > MAX_FOLDER_TOTAL_BYTES:
        problems.append("total fixture folder size is %d bytes, over the 256 MiB budget"
                        % total_folder_bytes)

    for fixture_id in sorted(set(json_ids) | set(zip_ids)):
        if fixture_id not in json_ids:
            problems.append("Archive %s.zip has no Expectation File" % fixture_id)
        if fixture_id not in zip_ids:
            problems.append("Expectation File %s.json has no Archive" % fixture_id)

    pairs = [(json_ids[fixture_id], zip_ids[fixture_id])
             for fixture_id in sorted(set(json_ids) & set(zip_ids))]
    return pairs, problems


def default_report_path(fixture_dir):
    parent = os.path.dirname(os.path.abspath(fixture_dir)) or "."
    name = os.path.basename(os.path.abspath(fixture_dir))
    return os.path.join(parent, name + "-verification.json")


def verify_directory(fixture_dir, schema_path, ajv_command, platforms):
    """Verifies every pair in a directory; returns (report, exit_code)."""
    report = {
        "fixtureDirectory": os.path.abspath(fixture_dir),
        "adapter": "python-zipfile",
        "adapterVersion": "%s %s" % (sys.implementation.name, sys.version.split()[0]),
        "schema": os.path.abspath(schema_path),
        "platforms": sorted(platforms),
        "directoryProblems": [],
        "fixtures": [],
    }

    ajv = AjvValidator(schema_path, ajv_command)
    prerequisite = ajv.check_prerequisite()
    if prerequisite is not None:
        report["directoryProblems"].append(prerequisite)
        return report, 1

    pairs, problems = enumerate_pairs(fixture_dir)
    report["directoryProblems"] = problems
    if not pairs and not problems:
        report["directoryProblems"].append("no Expectation Files found in %s"
                                           % fixture_dir)
        return report, 1
    if any("over the 256 MiB budget" in p for p in problems):
        return report, 1

    validation_started = time.monotonic()
    schema_hashes, batch_subprocess_count = ajv.validate_many(pairs) if pairs else (None, 0)
    # Ajv does not expose per-file timings. Charge the full batch to each
    # fixture so a slow validation cannot borrow another fixture's budget.
    schema_validation_elapsed = time.monotonic() - validation_started

    total_read = 0
    total_subprocesses = 0
    failures = list(problems)
    for json_path, zip_path in pairs:
        verifier = FixtureVerifier(json_path, zip_path, ajv, platforms, schema_hashes,
                                   schema_validation_elapsed)
        result = verifier.verify()
        if batch_subprocess_count and not report["fixtures"]:
            result["subprocessCount"] += batch_subprocess_count
        report["fixtures"].append(result)
        total_read += result.get("bytesRead", 0)
        total_subprocesses += result.get("subprocessCount", 0)
        if result["status"] == "fail":
            failures.append("%s (%s): %s" % (
                result.get("fixtureId") or os.path.basename(json_path),
                result.get("caseKey") or "unknown",
                result.get("failure") or "operation outcome outside the allowed set"))

    report["summary"] = {
        "fixtures": len(report["fixtures"]),
        "passed": sum(1 for f in report["fixtures"] if f["status"] == "pass"),
        "skipped": sum(1 for f in report["fixtures"] if f["status"] == "skipped"),
        "failed": sum(1 for f in report["fixtures"] if f["status"] == "fail"),
        "notRunOperations": sum(1 for f in report["fixtures"]
                                for op in f.get("operations", [])
                                if op.get("status") == "not-run"),
        "bytesRead": total_read,
        "subprocessCount": total_subprocesses,
    }
    return report, (1 if failures else 0)


def host_platforms():
    platforms = set()
    if os.name == "nt":
        platforms.add("windows")
    if sys.platform.startswith("linux"):
        # Ticket #888: the emoji ZWJ NAME_MAX case is evaluated on Linux hosts
        # (ext4/XFS/btrfs enforce the 255-byte component limit), mirroring the
        # Windows auto-detect above. macOS stays opt-in via ZIPPER_ATC_PLATFORMS.
        platforms.add("linux")
    platforms.update(p.strip() for p in
                     os.environ.get("ZIPPER_ATC_PLATFORMS", "").split(",") if p.strip())
    return platforms


def main(argv=None):
    parser = argparse.ArgumentParser(
        description="Independently verify published Archive Test Fixture pairs.")
    parser.add_argument("fixture_dir",
                        help="directory holding <fixtureId>.zip/.json pairs")
    parser.add_argument("--report", default=None,
                        help="report JSON path (default: sibling of the fixture directory)")
    parser.add_argument("--schema", default=DEFAULT_SCHEMA,
                        help="authoritative draft-07 JSON Schema path")
    parser.add_argument("--ajv", default=os.environ.get("ZIPPER_ATC_AJV", DEFAULT_AJV),
                        help="Ajv CLI command (default: pinned local ajv-cli via node; "
                             "a missing tool is a failure, not a skip)")
    args = parser.parse_args(argv)

    if not os.path.isdir(args.fixture_dir):
        print("not a directory: %s" % args.fixture_dir, file=sys.stderr)
        return 2

    report, exit_code = verify_directory(args.fixture_dir, args.schema, args.ajv,
                                         host_platforms())
    report_path = args.report or default_report_path(args.fixture_dir)
    with open(report_path, "w", encoding="utf-8") as handle:
        json.dump(report, handle, indent=2, sort_keys=True)
        handle.write("\n")

    for fixture in report["fixtures"]:
        if fixture["status"] == "fail":
            print("FAIL %s (%s): %s" % (fixture.get("fixtureId"),
                                        fixture.get("caseKey"),
                                        fixture.get("failure") or "operation outcome "
                                        "outside the allowed set"), file=sys.stderr)
        elif fixture["status"] == "skipped":
            print("SKIP %s (%s): %s" % (fixture.get("fixtureId"),
                                        fixture.get("caseKey"),
                                        fixture.get("skipReason", "no expectations apply")))
    for problem in report["directoryProblems"]:
        print("FAIL directory: %s" % problem, file=sys.stderr)
    if exit_code == 0:
        summary = report.get("summary", {})
        print("verified %d fixture pair(s): %d passed, %d skipped, %d failed; report: %s"
              % (summary.get("fixtures", 0), summary.get("passed", 0),
                 summary.get("skipped", 0), summary.get("failed", 0), report_path))
    return exit_code


if __name__ == "__main__":
    sys.exit(main())
