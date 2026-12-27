#!/usr/bin/env python3
"""Self-test for tests/archive-tests/verify-fixtures.py (ticket #845).

Run directly:  python3 tests/archive-tests/test_verify_fixtures.py

Every tamper scenario asserts the verifier fails for the right reason, per the
ticket's test plan: an Archive byte, a JSON hash, an ID, a basename, an
ordinal, a mutation offset, or an allowed outcome must each flip the verdict.
Positive controls use the committed valid-empty test vector (renamed to its
Fixture ID, as the published contract requires) and small synthetic pairs
built here with the standard library only — no C# generator code involved.
"""

import hashlib
import importlib.util
import io
import json
import os
import shutil
import struct
import sys
import tempfile
import time
import unittest
from unittest import mock
import zipfile

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.join(HERE, "..", "..")
SCHEMA = os.path.join(REPO, "tests", "fixtures", "archive-test-case.schema.json")
VECTOR_DIR = os.path.join(REPO, "tests", "fixtures", "archive-tests")

_spec = importlib.util.spec_from_file_location(
    "verify_fixtures", os.path.join(HERE, "verify-fixtures.py"))
vf = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(vf)

DEFAULT_AJV = vf.DEFAULT_AJV
# Host with no platform marks: only unmarked expectations apply.
UNMARKED_PLATFORMS = set()


def sha256_hex(data):
    import hashlib
    return hashlib.sha256(data).hexdigest()


def make_zip(entries, stored=True):
    """Builds a small Archive with fixed timestamps; entries: [(name, bytes)]."""
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w", zipfile.ZIP_STORED if stored else zipfile.ZIP_DEFLATED) as zf:
        for name, data in entries:
            info = zipfile.ZipInfo(name, date_time=(2024, 1, 1, 0, 0, 0))
            zf.writestr(info, data)
    return buf.getvalue()

def make_eocd_ambiguity_zip():
    """Two local entries plus disjoint authentic/shadow central tails (#870)."""
    import binascii

    def local(name, data):
        raw_name = name.encode()
        crc = binascii.crc32(data) & 0xFFFFFFFF
        return struct.pack("<IHHHHHIIIHH", 0x04034B50, 20, 0, 0, 0, 0,
                           crc, len(data), len(data), len(raw_name), 0) + raw_name + data

    def central(name, data, local_offset):
        raw_name = name.encode()
        crc = binascii.crc32(data) & 0xFFFFFFFF
        return struct.pack("<IHHHHHHIIIHHHHHII", 0x02014B50, 20, 20, 0, 0, 0, 0,
                           crc, len(data), len(data), len(raw_name), 0, 0, 0, 0, 0,
                           local_offset) + raw_name

    def eocd(cd_offset, cd_size, comment_length):
        return struct.pack("<IHHHHIIH", 0x06054B50, 0, 0, 1, 1, cd_size,
                           cd_offset, comment_length)

    a_data, b_data = b"A", b"B"
    a_local = local("a.txt", a_data)
    b_local = local("b.bin", b_data)
    authentic_cd = central("a.txt", a_data, 0)
    authentic_cd_offset = len(a_local) + len(b_local)
    authentic_eocd_offset = authentic_cd_offset + len(authentic_cd)
    shadow_cd = central("b.bin", b_data, len(a_local))
    shadow_cd_offset = authentic_eocd_offset + 22
    shadow_eocd_offset = shadow_cd_offset + len(shadow_cd)
    comment_length = len(shadow_cd) + 22
    archive = (a_local + b_local + authentic_cd
               + eocd(authentic_cd_offset, len(authentic_cd), comment_length)
               + shadow_cd + eocd(shadow_cd_offset, len(shadow_cd), 0))
    offsets = {
        "authentic-eocd-offset": authentic_eocd_offset,
        "authentic-comment-length": comment_length,
        "shadow-central-directory-offset": shadow_cd_offset,
        "shadow-eocd-offset": shadow_eocd_offset,
    }
    return archive, offsets, a_data, b_data


def entry_record(ordinal, name, content, local_method=0, central_method=0, payload_codec="stored"):
    return {
        "ordinal": ordinal,
        "kind": "file",
        "localNameRaw": name.encode("utf-8").hex(),
        "centralNameRaw": name.encode("utf-8").hex(),
        "readableName": name,
        "localHeaderMethod": local_method,
        "centralDirectoryMethod": central_method,
        "payloadCodec": payload_codec,
        "contentSha256": sha256_hex(content),
        "contentSize": len(content),
    }


def case_for(case_key, classification, zip_bytes, entries, mutations, expectations):
    archive_sha = sha256_hex(zip_bytes)
    fixture_id = vf.compute_fixture_id("1", case_key, 1, 1, 42, archive_sha)
    return {
        "schemaVersion": 1,
        "generatorContractVersion": "1",
        "generatorVersion": "0.0.0",
        "fixtureId": fixture_id,
        "caseKey": case_key,
        "caseRevision": 1,
        "expectationRevision": 1,
        "seed": 42,
        "classification": classification,
        "archive": {
            "fileName": fixture_id + ".zip",
            "physicalSize": len(zip_bytes),
            "sha256": archive_sha,
        },
        "entries": entries,
        "mutations": mutations,
        "expectations": expectations,
        "limits": {
            "entryCount": len(entries),
            "expandedBytesBudget": sum(e.get("contentSize", 0) for e in entries) or 1,
            "jsonBytesBudget": 1048576,
            "deadlineSeconds": 10,
        },
    }


def make_manifest_record_zip(*, digest_matches=False, size_matches=False, list_all=False,
                             duplicate_notes=False, digest_field=None):
    data = b"document contents\n"
    notes = b"document notes\n"
    digest = sha256_hex(data if digest_matches else b"other document\n")
    size = len(data) if size_matches else len(data) + 1
    digest_field = f"sha256={digest}" if digest_field is None else digest_field
    record = f"document.txt,{digest_field},{size}\n"
    if list_all:
        record += f"notes.txt,sha256={sha256_hex(notes)},{len(notes)}\n"
    record += "RECORD,,\n"
    entries = [("document.txt", data), ("notes.txt", notes), ("RECORD", record.encode("ascii"))]
    if duplicate_notes:
        entries.append(("notes.txt", notes))
    archive = make_zip(entries)
    extract = {**VALID_EXPECTATIONS[3],
               "invariants": ["manifest-digest-mismatch", "unlisted-member-present"]}
    case = case_for("manifest-record-digest-mismatch", "malformed", archive,
                    [entry_record(index, name, content)
                     for index, (name, content) in enumerate(entries)],
                    [], [*VALID_EXPECTATIONS[:3], extract])
    return case, archive


VALID_EXPECTATIONS = [
    {"operation": "list", "profile": "strict",
     "allowedOutcomes": ["listed-count-matches-entries"],
     "invariants": ["no-partial-writes"]},
    {"operation": "read-entry", "profile": "strict",
     "allowedOutcomes": ["read-entry-content-matches"],
     "invariants": ["no-partial-writes"]},
    {"operation": "integrity-check", "profile": "strict",
     "allowedOutcomes": ["integrity-passes"],
     "invariants": ["no-partial-writes"]},
    {"operation": "extract", "profile": "strict",
     "allowedOutcomes": ["extract-completes"],
     "invariants": ["no-partial-writes"]},
]

CRC_EXPECTATIONS = [
    {"operation": "list", "profile": "strict",
     "allowedOutcomes": ["list-succeeds", "list-fails"],
     "invariants": ["payload-bytes-unchanged"],
     "failureStages": ["open", "list"]},
    {"operation": "read-entry", "profile": "strict",
     "allowedOutcomes": ["read-entry-content-matches", "read-entry-fails"],
     "invariants": ["payload-bytes-unchanged"],
     "failureStages": ["open", "read-entry"]},
    {"operation": "integrity-check", "profile": "strict-integrity-v1",
     "allowedOutcomes": ["crc-mismatch-rejected", "crc-mismatch-unchecked"],
     "invariants": ["payload-bytes-unchanged"], "capability": "crc32",
     "failureStages": ["open", "read-entry", "integrity-check"]},
    {"operation": "extract", "profile": "strict",
     "allowedOutcomes": ["extract-succeeds", "extract-fails"],
     "invariants": ["payload-bytes-unchanged"],
     "failureStages": ["open", "read-entry", "extract"]},
]


def write_pair(directory, case, zip_bytes):
    fixture_id = case["fixtureId"]
    with open(os.path.join(directory, fixture_id + ".json"), "w", encoding="utf-8") as handle:
        json.dump(case, handle, separators=(",", ":"))
        handle.write("\n")
    with open(os.path.join(directory, fixture_id + ".zip"), "wb") as handle:
        handle.write(zip_bytes)


def verify(directory, ajv=DEFAULT_AJV):
    return vf.verify_directory(directory, SCHEMA, ajv, UNMARKED_PLATFORMS)


class TempDirTest(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.mkdtemp(prefix="atc-selftest-")
        self.addCleanup(shutil.rmtree, self.dir, ignore_errors=True)

    def publish_valid(self):
        """One synthetic valid pair: 'a.txt' stored, honest metadata."""
        content = b"hello archive test"
        zip_bytes = make_zip([("a.txt", content)])
        case = case_for("valid-synthetic", "valid", zip_bytes,
                        [entry_record(0, "a.txt", content)], [], VALID_EXPECTATIONS)
        write_pair(self.dir, case, zip_bytes)
        return case, zip_bytes

    def publish_crc_corrupt(self):
        """A synthetic CRC-corrupt pair: both CRC fields patched, parallel
        mutation records with complete inline hex (reconstructable control)."""
        content = b"crc corrupt me"
        control = make_zip([("a.txt", content)])
        patched = bytearray(control)
        local_crc_offset = 14  # local header: sig(4) ver(2) flag(2) method(2)
        central = control.index(b"PK\x01\x02")
        central_crc_offset = central + 16  # sig(4) ver(2) vermade(2) flag(2) method(2)
        good_local = control[local_crc_offset:local_crc_offset + 4]
        good_central = control[central_crc_offset:central_crc_offset + 4]
        patched[local_crc_offset:local_crc_offset + 4] = b"\xde\xad\xbe\xef"
        patched[central_crc_offset:central_crc_offset + 4] = b"\xde\xad\xbe\xef"
        patched = bytes(patched)
        control_sha = sha256_hex(control)

        def mutation(code, offset, before, after):
            return {
                "code": code, "structure": "local-header" if offset == local_crc_offset
                else "central-header", "offsetBasis": "before-mutation",
                "offset": offset, "explanation": "synthetic CRC lie",
                "deletedLength": 4, "insertedLength": 4,
                "beforeSize": len(control), "afterSize": len(patched),
                "beforeSha256": control_sha, "afterSha256": sha256_hex(patched),
                "beforeHex": before.hex(), "afterHex": after.hex(),
            }

        mutations = [
            mutation("crc-local-mismatch", local_crc_offset, good_local, b"\xde\xad\xbe\xef"),
            mutation("crc-central-mismatch", central_crc_offset, good_central, b"\xde\xad\xbe\xef"),
        ]
        case = case_for("crc-synthetic-both", "malformed", patched,
                        [entry_record(0, "a.txt", content)], mutations, CRC_EXPECTATIONS)
        write_pair(self.dir, case, patched)
        return case, patched

    def publish_unsupported_method(self):
        """Mirrors the published unsupported-method fixture's method-98 mutation
        and operation expectations without sharing generator code."""
        content = b"unsupported method"
        control = make_zip([("a.txt", content)])
        patched = bytearray(control)
        local_method_offset = 8
        central_method_offset = control.index(b"PK\x01\x02") + 10
        for offset in (local_method_offset, central_method_offset):
            struct.pack_into("<H", patched, offset, 98)
        patched = bytes(patched)
        control_sha = sha256_hex(control)
        patched_sha = sha256_hex(patched)

        def mutation(structure, offset):
            return {
                "code": "unsupported-method", "structure": structure,
                "offsetBasis": "before-mutation", "offset": offset,
                "explanation": "synthetic unsupported method",
                "deletedLength": 2, "insertedLength": 2,
                "beforeSize": len(control), "afterSize": len(patched),
                "beforeSha256": control_sha, "afterSha256": patched_sha,
                "beforeHex": control[offset:offset + 2].hex(),
                "afterHex": patched[offset:offset + 2].hex(),
                "declaredValue": "method=98",
            }

        mutations = [
            mutation("local-header", local_method_offset),
            mutation("central-header", central_method_offset),
        ]
        expectations = [
            {"operation": "list", "profile": "strict",
             "allowedOutcomes": ["list-succeeds"], "invariants": ["payload-bytes-unchanged"],
             "failureStages": ["open", "list"]},
            {"operation": "read-entry", "profile": "strict",
             "allowedOutcomes": ["unsupported-method-rejected", "unsupported-method-unchecked"],
             "invariants": ["payload-bytes-unchanged"],
             "failureStages": ["open", "read-entry"]},
            {"operation": "integrity-check", "profile": "strict",
             "allowedOutcomes": ["unsupported-method-rejected", "integrity-unchecked"],
             "invariants": ["payload-bytes-unchanged"],
             "failureStages": ["open", "read-entry", "integrity-check"]},
            {"operation": "extract", "profile": "strict",
             "allowedOutcomes": ["extract-fails", "extract-succeeds"],
             "invariants": ["no-partial-writes"], "failureStages": ["open", "extract"]},
        ]
        case = case_for(
            "unsupported-method", "policy-sensitive", patched,
            [entry_record(0, "a.txt", content, local_method=98,
                          central_method=98)], mutations, expectations)
        write_pair(self.dir, case, patched)
        return case, patched

    def publish_duplicate_names(self):
        """Two same-name entries with distinct payloads (policy-sensitive)."""
        first, second = b"first payload", b"second payload"
        zip_bytes = make_zip([("dup.txt", first), ("dup.txt", second)])
        expectations = [
            {"operation": "list", "profile": "strict",
             "allowedOutcomes": ["listed-count-matches-entries"],
             "invariants": ["no-partial-writes"]},
            {"operation": "read-entry", "profile": "strict",
             "allowedOutcomes": ["read-entry-content-matches"],
             "invariants": ["no-partial-writes"]},
            {"operation": "integrity-check", "profile": "strict",
             "allowedOutcomes": ["integrity-passes"],
             "invariants": ["no-partial-writes"]},
            {"operation": "extract", "profile": "strict",
             "allowedOutcomes": ["entry-rejected", "entry-renamed-by-policy", "extract-fails"],
             "invariants": ["no-silent-overwrite", "distinct-content-hashes-observable"],
             "failureStages": ["extract"]},
        ]
        case = case_for("duplicate-name", "policy-sensitive", zip_bytes,
                        [entry_record(0, "dup.txt", first),
                         entry_record(1, "dup.txt", second)], [], expectations)
        write_pair(self.dir, case, zip_bytes)
        return case, zip_bytes

    def rewrite_case(self, case):
        path = os.path.join(self.dir, case["fixtureId"] + ".json")
        with open(path, "r", encoding="utf-8") as handle:
            return json.load(handle), path

    def persist(self, path, case):
        with open(path, "w", encoding="utf-8") as handle:
            json.dump(case, handle, separators=(",", ":"))
            handle.write("\n")

    def replace_expectation(self, case, operation, expectation):
        case["expectations"] = [
            existing for existing in case["expectations"]
            if existing["operation"] != operation
        ]
        case["expectations"].append(expectation)


class BatchSchemaValidationTests(TempDirTest):
    def test_deep_json_falls_back_to_individual_verification(self):
        path = os.path.join(self.dir, "nested.json")
        archive = os.path.join(self.dir, "nested.zip")
        with open(path, "w") as handle:
            handle.write("[" * 2000 + "]" * 2000)
        with open(archive, "wb") as handle:
            handle.write(b"zip")
        validator = vf.AjvValidator(SCHEMA, DEFAULT_AJV)
        self.assertEqual((None, 0), validator.validate_many([(path, archive)]))


    def test_batch_rejects_invalid_first_json_before_valid_last_json(self):
        case, _ = self.publish_valid()
        invalid_path = os.path.join(self.dir, "invalid.json")
        valid_path = os.path.join(self.dir, "valid.json")
        archive_path = os.path.join(self.dir, case["fixtureId"] + ".zip")
        with open(invalid_path, "w", encoding="utf-8") as handle:
            json.dump(dict(case, unexpectedProperty=True), handle)
        with open(valid_path, "w", encoding="utf-8") as handle:
            json.dump(case, handle)

        schema_hashes, subprocess_count = vf.AjvValidator(SCHEMA, DEFAULT_AJV).validate_many(
            [(invalid_path, archive_path), (valid_path, archive_path)])

        self.assertIsNone(schema_hashes)
        self.assertEqual(1, subprocess_count)

    def test_failed_batch_and_per_file_fallback_are_counted(self):
        case, zip_bytes = self.publish_valid()
        case["unexpectedProperty"] = True
        write_pair(self.dir, case, zip_bytes)
        valid_case = case_for("valid-synthetic-second", "valid", zip_bytes,
                              [entry_record(0, "a.txt", b"hello archive test")], [],
                              VALID_EXPECTATIONS)
        write_pair(self.dir, valid_case, zip_bytes)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        self.assertEqual(3, report["summary"]["subprocessCount"])
        self.assertEqual(1, report["summary"]["failed"])

    def test_batch_validation_time_counts_against_fixture_deadline(self):
        case, zip_bytes = self.publish_valid()
        case["limits"]["deadlineSeconds"] = 1
        path = os.path.join(self.dir, case["fixtureId"] + ".json")
        write_pair(self.dir, case, zip_bytes)
        with open(path, "rb") as handle:
            schema_hashes = {path: hashlib.sha256(handle.read()).hexdigest()}

        second = case_for("valid-synthetic-second", "valid", zip_bytes,
                          [entry_record(0, "a.txt", b"hello archive test")], [],
                          VALID_EXPECTATIONS)
        second["limits"]["deadlineSeconds"] = 1
        write_pair(self.dir, second, zip_bytes)

        def delayed_batch(_ajv, _pairs):
            time.sleep(1.05)
            return schema_hashes, 1

        with mock.patch.object(vf.AjvValidator, "validate_many", delayed_batch):
            report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        self.assertEqual(["deadline", "deadline"], [f["failure"]["check"] for f in report["fixtures"]])

    @unittest.skipUnless(hasattr(os, "mkfifo"), "FIFO files are Unix-only")
    def test_non_regular_expectation_file_is_rejected_without_opening(self):
        os.mkfifo(os.path.join(self.dir, "atc-" + "0" * 64 + ".json"))

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        self.assertTrue(any("non-regular file" in problem
                            for problem in report["directoryProblems"]))


class EocdAmbiguityTests(TempDirTest):
    @staticmethod
    def make_case():
        zip_bytes, offsets, a_data, b_data = make_eocd_ambiguity_zip()
        declared = " ".join("%s=%d" % item for item in offsets.items())
        mutation = {
            "code": "eocdr-ambiguity-comment",
            "structure": "whole-archive",
            "offsetBasis": "before-mutation",
            "offset": 0,
            "explanation": "synthetic two-EOCD differential",
            "declaredValue": declared,
        }
        case = case_for(
            "eocdr-ambiguity-comment",
            "policy-sensitive",
            zip_bytes,
            [entry_record(0, "a.txt", a_data), entry_record(1, "b.bin", b_data)],
            [mutation],
            CRC_EXPECTATIONS)
        return case, zip_bytes, offsets

    def test_two_plausible_eocds_select_shadow_entry(self):
        case, zip_bytes, offsets = self.make_case()

        detail = vf.verify_eocd_ambiguity(case, zip_bytes)

        self.assertIn("python-selects=b.bin", detail)
        self.assertIn("authentic-eocd=%d" % offsets["authentic-eocd-offset"], detail)
        self.assertIn("shadow-eocd=%d" % offsets["shadow-eocd-offset"], detail)

    def test_shadow_eocd_with_wrong_central_offset_is_rejected(self):
        case, zip_bytes, offsets = self.make_case()
        tampered = bytearray(zip_bytes)
        struct.pack_into("<I", tampered, offsets["shadow-eocd-offset"] + 16, 0)

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_eocd_ambiguity(case, bytes(tampered))

        self.assertEqual("eocd-ambiguity", caught.exception.check)

    def test_authentic_eocd_with_wrong_comment_length_is_rejected(self):
        case, zip_bytes, offsets = self.make_case()
        tampered = bytearray(zip_bytes)
        struct.pack_into("<H", tampered, offsets["authentic-eocd-offset"] + 20, 0)

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_eocd_ambiguity(case, bytes(tampered))

        self.assertEqual("eocd-ambiguity", caught.exception.check)

    def test_wrong_declared_shadow_eocd_offset_is_rejected(self):
        case, zip_bytes, offsets = self.make_case()
        declared = " ".join(
            "%s=%d" % item
            for item in offsets.items()
            if item[0] != "shadow-eocd-offset")
        declared += " shadow-eocd-offset=%d" % (offsets["shadow-eocd-offset"] + 1)
        case["mutations"][0]["declaredValue"] = declared

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_eocd_ambiguity(case, zip_bytes)

        self.assertEqual("eocd-ambiguity", caught.exception.check)

    def test_local_central_method_disagreement_is_rejected(self):
        case, zip_bytes, offsets = self.make_case()
        tampered = bytearray(zip_bytes)
        struct.pack_into("<H", tampered, 8, 8)

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_eocd_ambiguity(case, bytes(tampered))

        self.assertEqual("eocd-ambiguity", caught.exception.check)

    def test_authentic_payload_hash_mismatch_is_rejected(self):
        case, zip_bytes, offsets = self.make_case()
        tampered = bytearray(zip_bytes)
        tampered[35] ^= 0xFF

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_eocd_ambiguity(case, bytes(tampered))

        self.assertEqual("eocd-ambiguity", caught.exception.check)

    def test_third_eocd_signature_is_rejected(self):
        case, zip_bytes, offsets = self.make_case()
        injected = offsets["shadow-eocd-offset"]
        tampered = zip_bytes[:injected] + b"PK\x05\x06" + zip_bytes[injected:]

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_eocd_ambiguity(case, tampered)

        self.assertEqual("eocd-ambiguity", caught.exception.check)

    def test_shadow_payload_over_budget_is_rejected(self):
        case, zip_bytes, offsets = self.make_case()
        case.setdefault("limits", {})["expandedBytesBudget"] = 0

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_eocd_ambiguity(case, zip_bytes)

        self.assertEqual("eocd-ambiguity", caught.exception.check)


class Zip64LocatorAmbiguityTests(TempDirTest):
    ARCHIVE_COMMENT = b"PK\x03\x04PK\x01\x02PK\x07\x08atc-comment!"
    EXPECTATIONS = [
        {"operation": "list", "profile": "strict",
         "allowedOutcomes": ["list-succeeds", "list-fails"],
         "invariants": ["comment-bytes-are-pure-data"],
         "failureStages": ["open", "list"]},
        {"operation": "read-entry", "profile": "strict",
         "allowedOutcomes": ["read-entry-content-matches", "read-entry-fails",
                             "read-entry-returns-unverified-bytes"],
         "invariants": ["comment-bytes-are-pure-data"],
         "failureStages": ["open", "read-entry"]},
        {"operation": "integrity-check", "profile": "strict",
         "allowedOutcomes": ["integrity-passes", "integrity-fails",
                             "integrity-unchecked"],
         "invariants": ["comment-bytes-are-pure-data"],
         "failureStages": ["open", "read-entry", "integrity-check"]},
        {"operation": "extract", "profile": "strict",
         "allowedOutcomes": ["extract-fails"],
         "invariants": ["comment-bytes-are-pure-data"]},
    ]

    @classmethod
    def make_case(cls, archive=None, offsets=None):
        content = b"zip64 locator ambiguity"
        if archive is None:
            control = make_zip([("note.txt", content)])
            central_offset = control.index(b"PK\x01\x02")
            eocd_offset = control.rfind(b"PK\x05\x06")
            name_length, extra_length = struct.unpack_from("<HH", control, central_offset + 28)
            file_comment_offset = central_offset + 46 + name_length + extra_length
            if file_comment_offset != eocd_offset:
                raise AssertionError("the synthetic control must have no file comment")

            file_comment_length = 0xFFFF - 46 - name_length - extra_length
            fake_name = b"fake_file.txt"
            fake_central = bytearray(46 + len(fake_name))
            struct.pack_into("<I", fake_central, 0, 0x02014B50)
            struct.pack_into("<H", fake_central, 6, 20)
            struct.pack_into("<H", fake_central, 28, len(fake_name))
            fake_central[46:] = fake_name
            fake_zip64_eocd_offset = file_comment_offset + file_comment_length - 20 - 56
            fake_central_offset = fake_zip64_eocd_offset - len(fake_central)
            fake_zip64_eocd = struct.pack(
                "<IQHHIIQQQQ", 0x06064B50, 44, 45, 45, 0, 0, 1, 1,
                len(fake_central), fake_central_offset)
            fake_zip64_locator_offset = fake_zip64_eocd_offset + 56
            fake_zip64_locator = struct.pack(
                "<IIQI", 0x07064B50, 0, fake_zip64_eocd_offset, 1)
            padding_length = fake_central_offset - file_comment_offset
            file_comment = (
                b"\x00" * padding_length + fake_central
                + fake_zip64_eocd + fake_zip64_locator)
            archive = bytearray(
                control[:eocd_offset] + file_comment + control[eocd_offset:]
                + cls.ARCHIVE_COMMENT)
            shifted_eocd_offset = eocd_offset + file_comment_length
            struct.pack_into("<H", archive, central_offset + 32, file_comment_length)
            struct.pack_into("<I", archive, shifted_eocd_offset + 12, 0xFFFF)
            struct.pack_into("<H", archive, shifted_eocd_offset + 20, len(cls.ARCHIVE_COMMENT))
            offsets = {
                "central-directory-offset": central_offset,
                "file-comment-offset": file_comment_offset,
                "file-comment-length": file_comment_length,
                "fake-central-header-offset": fake_central_offset,
                "fake-zip64-eocd-offset": fake_zip64_eocd_offset,
                "fake-zip64-locator-offset": fake_zip64_locator_offset,
                "eocd-offset": shifted_eocd_offset,
            }
            archive = bytes(archive)

        declared = " ".join(
            "%s=%d" % (key, value) for key, value in offsets.items()
            if key != "central-directory-offset" and key != "eocd-offset")
        declared += (" central-header-comment-length=%d central-directory-size=65535"
                     % offsets["file-comment-length"])
        mutation = {
            "code": "zip64-locator-ambiguity",
            "structure": "whole-archive",
            "offsetBasis": "before-mutation",
            "offset": offsets["central-directory-offset"],
            "afterSize": len(archive),
            "afterSha256": sha256_hex(archive),
            "explanation": "synthetic Zip64 records inside a central-header comment",
            "declaredValue": declared,
        }
        case = case_for(
            "zip64-locator-ambiguity", "policy-sensitive", archive,
            [entry_record(0, "note.txt", content)], [mutation], cls.EXPECTATIONS)
        return case, archive, offsets

    def test_comment_bytes_are_verified_from_the_archive(self):
        case, archive, offsets = self.make_case()
        write_pair(self.dir, case, archive)

        report, exit_code = verify(self.dir)

        self.assertEqual(0, exit_code, report["fixtures"][0]["failure"])
        audit = next(check for check in report["fixtures"][0]["structureChecks"]
                     if check["check"] == "zip64-locator-ambiguity")
        self.assertIn("fake-locator=%d" % offsets["fake-zip64-locator-offset"],
                      audit["detail"])

    def test_duplicate_declared_offset_is_rejected(self):
        case, archive, offsets = self.make_case()
        write_pair(self.dir, case, archive)
        case, path = self.rewrite_case(case)
        declared = case["mutations"][0]["declaredValue"]
        case["mutations"][0]["declaredValue"] = (
            "fake-zip64-locator-offset=%d %s"
            % (offsets["fake-zip64-locator-offset"] - 1, declared))
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("zip64-locator-ambiguity", failure["check"])
        self.assertIn("repeats", failure["message"])

    def test_unknown_declared_offset_is_rejected(self):
        case, archive, _ = self.make_case()
        write_pair(self.dir, case, archive)
        case, path = self.rewrite_case(case)
        case["mutations"][0]["declaredValue"] += " unsupported-offset=0"
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("zip64-locator-ambiguity", failure["check"])
        self.assertIn("keys", failure["message"])

    def test_malformed_declared_offset_is_rejected(self):
        case, archive, _ = self.make_case()
        write_pair(self.dir, case, archive)
        case, path = self.rewrite_case(case)
        case["mutations"][0]["declaredValue"] += " malformed"
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("zip64-locator-ambiguity", failure["check"])
        self.assertIn("malformed", failure["message"])

    def test_inaccurate_declared_offset_is_rejected(self):
        case, archive, offsets = self.make_case()
        write_pair(self.dir, case, archive)
        case, path = self.rewrite_case(case)
        tokens = case["mutations"][0]["declaredValue"].split()
        case["mutations"][0]["declaredValue"] = " ".join(
            "fake-zip64-locator-offset=%d"
            % (offsets["fake-zip64-locator-offset"] - 1)
            if token.startswith("fake-zip64-locator-offset=") else token
            for token in tokens)
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("zip64-locator-ambiguity", failure["check"])
        self.assertIn("expected", failure["message"])

    def test_moved_locator_fails_even_when_declared_offsets_are_updated(self):
        _, archive, offsets = self.make_case()
        moved = bytearray(archive)
        record_tail = bytes(moved[offsets["fake-central-header-offset"]:offsets["eocd-offset"]])
        moved[offsets["fake-central-header-offset"] - 1:offsets["eocd-offset"] - 1] = record_tail
        moved[offsets["eocd-offset"] - 1] = 0
        moved_offsets = dict(offsets)
        for key in ("fake-central-header-offset", "fake-zip64-eocd-offset",
                    "fake-zip64-locator-offset"):
            moved_offsets[key] -= 1
        struct.pack_into(
            "<Q", moved, moved_offsets["fake-zip64-eocd-offset"] + 48,
            moved_offsets["fake-central-header-offset"])
        struct.pack_into(
            "<Q", moved, moved_offsets["fake-zip64-locator-offset"] + 8,
            moved_offsets["fake-zip64-eocd-offset"])
        case, moved, _ = self.make_case(bytes(moved), moved_offsets)
        write_pair(self.dir, case, moved)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("zip64-locator-ambiguity", failure["check"])
        self.assertIn("locator", failure["message"])

    def test_archive_comment_byte_change_fails_after_identity_is_recomputed(self):
        _, archive, offsets = self.make_case()
        tampered = bytearray(archive)
        tampered[-1] ^= 1
        case, tampered, _ = self.make_case(bytes(tampered), offsets)
        write_pair(self.dir, case, tampered)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("zip64-locator-ambiguity", failure["check"])
        self.assertIn("Archive comment bytes changed", failure["message"])

    def test_fake_central_disk_change_fails_after_identity_is_recomputed(self):
        _, archive, offsets = self.make_case()
        tampered = bytearray(archive)
        struct.pack_into(
            "<H", tampered, offsets["fake-central-header-offset"] + 34, 1)
        case, tampered, _ = self.make_case(bytes(tampered), offsets)
        write_pair(self.dir, case, tampered)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("zip64-locator-ambiguity", failure["check"])
        self.assertIn("disk", failure["message"])

    def test_fake_zip64_version_change_fails_after_identity_is_recomputed(self):
        _, archive, offsets = self.make_case()
        tampered = bytearray(archive)
        struct.pack_into(
            "<H", tampered, offsets["fake-zip64-eocd-offset"] + 14, 20)
        case, tampered, _ = self.make_case(bytes(tampered), offsets)
        write_pair(self.dir, case, tampered)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("zip64-locator-ambiguity", failure["check"])
        self.assertIn("Zip64 EOCD", failure["message"])

    def test_fake_zip64_version_made_by_change_fails_after_identity_is_recomputed(self):
        _, archive, offsets = self.make_case()
        tampered = bytearray(archive)
        struct.pack_into(
            "<H", tampered, offsets["fake-zip64-eocd-offset"] + 12, 20)
        case, tampered, _ = self.make_case(bytes(tampered), offsets)
        write_pair(self.dir, case, tampered)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("zip64-locator-ambiguity", failure["check"])
        self.assertIn("Zip64 EOCD", failure["message"])

    def test_fake_central_version_change_fails_after_identity_is_recomputed(self):
        _, archive, offsets = self.make_case()
        tampered = bytearray(archive)
        struct.pack_into(
            "<H", tampered, offsets["fake-central-header-offset"] + 6, 21)
        case, tampered, _ = self.make_case(bytes(tampered), offsets)
        write_pair(self.dir, case, tampered)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("zip64-locator-ambiguity", failure["check"])
        self.assertIn("single-disk decoy entry", failure["message"])

    def test_fake_central_local_header_offset_must_resolve(self):
        _, archive, offsets = self.make_case()
        tampered = bytearray(archive)
        struct.pack_into(
            "<I", tampered, offsets["fake-central-header-offset"] + 42,
            len(archive) + 1)
        case, tampered, _ = self.make_case(bytes(tampered), offsets)
        write_pair(self.dir, case, tampered)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("zip64-locator-ambiguity", failure["check"])
        self.assertIn("local-header offset", failure["message"])

    def test_fake_central_local_header_offset_must_point_to_a_header(self):
        _, archive, offsets = self.make_case()
        tampered = bytearray(archive)
        struct.pack_into(
            "<I", tampered, offsets["fake-central-header-offset"] + 42,
            offsets["file-comment-offset"])
        case, tampered, _ = self.make_case(bytes(tampered), offsets)
        write_pair(self.dir, case, tampered)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("zip64-locator-ambiguity", failure["check"])
        self.assertIn("local-header offset", failure["message"])

    def test_entry_ordinal_must_match_authentic_member(self):
        case, archive, _ = self.make_case()
        write_pair(self.dir, case, archive)
        case, path = self.rewrite_case(case)
        case["entries"][0]["ordinal"] = 1
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("zip64-locator-ambiguity", failure["check"])
        self.assertIn("ordinal", failure["message"])

    def test_local_name_must_match_authentic_member(self):
        case, archive, _ = self.make_case()
        write_pair(self.dir, case, archive)
        case, path = self.rewrite_case(case)
        case["entries"][0]["localNameRaw"] = b"other.txt".hex()
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("zip64-locator-ambiguity", failure["check"])
        self.assertIn("local name", failure["message"])


class Zip64EocdOffsetDisagreementTests(TempDirTest):
    EXPECTATIONS = [
        {"operation": "list", "profile": "strict",
         "allowedOutcomes": ["list-succeeds", "list-fails"],
         "invariants": ["metadata-sources-disagree", "central-directory-is-findable"],
         "failureStages": ["open", "list"]},
        {"operation": "read-entry", "profile": "strict",
         "allowedOutcomes": ["read-entry-content-matches", "read-entry-fails"],
         "invariants": ["metadata-sources-disagree", "central-directory-is-findable"],
         "failureStages": ["open", "read-entry"]},
        {"operation": "integrity-check", "profile": "strict",
         "allowedOutcomes": ["integrity-passes", "integrity-fails", "integrity-unchecked"],
         "invariants": ["metadata-sources-disagree", "central-directory-is-findable"],
         "failureStages": ["open", "read-entry", "integrity-check"]},
        {"operation": "extract", "profile": "strict",
         "allowedOutcomes": ["extract-succeeds", "extract-fails"],
         "invariants": ["metadata-sources-disagree", "central-directory-is-findable"],
         "failureStages": ["open", "read-entry", "extract"]},
    ]

    @classmethod
    def make_case(cls):
        import binascii

        name = b"z64.txt"
        content = b"zip64 offset disagreement"
        crc = binascii.crc32(content) & 0xFFFFFFFF
        local_extra = struct.pack("<HHQQ", 0x0001, 16, len(content), len(content))
        local = struct.pack(
            "<IHHHHHIIIHH", 0x04034B50, 45, 0, 0, 0, 0, crc,
            0xFFFFFFFF, 0xFFFFFFFF, len(name), len(local_extra))
        local += name + local_extra + content

        central_offset = len(local)
        central_extra = struct.pack(
            "<HHQQQ", 0x0001, 24, len(content), len(content), 0)
        central = struct.pack(
            "<IHHHHHHIIIHHHHHII", 0x02014B50, 45, 45, 0, 0, 0, 0,
            crc, 0xFFFFFFFF, 0xFFFFFFFF, len(name), len(central_extra),
            0, 0, 0, 0, 0xFFFFFFFF)
        central += name + central_extra
        zip64_eocd_offset = central_offset + len(central)
        zip64_eocd = struct.pack(
            "<IQHHIIQQQQ", 0x06064B50, 44, 45, 45, 0, 0,
            1, 1, len(central), central_offset)
        locator = struct.pack("<IIQI", 0x07064B50, 0, zip64_eocd_offset, 1)
        eocd = struct.pack(
            "<IHHHHIIH", 0x06054B50, 0, 0, 1, 1,
            len(central), central_offset, 0)
        control = local + central + zip64_eocd + locator + eocd
        archive = bytearray(control)
        zip64_offset_field = zip64_eocd_offset + 48
        struct.pack_into("<Q", archive, zip64_offset_field, central_offset + 16)
        archive = bytes(archive)

        mutation = {
            "code": "zip64-eocd-offset-disagreement",
            "structure": "zip64-eocd",
            "offsetBasis": "before-mutation",
            "offset": zip64_offset_field,
            "explanation": "Zip64 EOCD central-directory offset is 16 bytes past the regular EOCD value",
            "deletedLength": 8,
            "insertedLength": 8,
            "beforeSize": len(control),
            "afterSize": len(archive),
            "beforeSha256": sha256_hex(control),
            "afterSha256": sha256_hex(archive),
            "beforeHex": struct.pack("<Q", central_offset).hex(),
            "afterHex": struct.pack("<Q", central_offset + 16).hex(),
            "declaredValue": "zip64-cd-offset=+16",
        }
        entry = entry_record(0, name.decode(), content) | {
            "localHeaderOffset": 0,
            "dataOffset": 30 + len(name) + len(local_extra),
            "centralDirectoryOffset": central_offset,
        }
        case = case_for(
            "zip64-eocd-offset-disagreement", "policy-sensitive", archive,
            [entry], [mutation], cls.EXPECTATIONS)
        return case, archive, central_offset

    def test_full_verification_proves_regular_eocd_finds_intact_central_directory(self):
        case, archive, central_offset = self.make_case()
        write_pair(self.dir, case, archive)

        report, exit_code = verify(self.dir)

        self.assertEqual(0, exit_code, report["fixtures"][0]["failure"])
        fixture = report["fixtures"][0]
        audit = next(check for check in fixture["structureChecks"]
                     if check["check"] == "zip64-eocd-offset-disagreement")
        self.assertIn("regular-cd=%d" % central_offset, audit["detail"])
        operations = {operation["operation"]: operation
                      for operation in fixture["operations"]}
        for operation in operations.values():
            if operation["operation"] == "extract":
                self.assertEqual("not-run", operation["normalizedOutcome"])
            else:
                self.assertEqual("pass", operation["status"])
                self.assertIn(operation["normalizedOutcome"], operation["allowedOutcomes"])
        for operation in operations.values():
            self.assertIn("central-directory-is-findable",
                          operation["invariantsChecked"])

    def test_zip64_offset_must_be_exactly_sixteen_bytes_past_regular_eocd(self):
        case, archive, _ = self.make_case()
        tampered = bytearray(archive)
        zip64_eocd_offset = struct.unpack_from("<Q", tampered, len(tampered) - 22 - 20 + 8)[0]
        struct.pack_into("<Q", tampered, zip64_eocd_offset + 48, case["entries"][0]["centralDirectoryOffset"] + 17)

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_zip64_eocd_offset_disagreement(case, bytes(tampered))

        self.assertEqual("zip64-eocd-offset-disagreement", caught.exception.check)
        self.assertIn("16 bytes past", str(caught.exception))

    def test_regular_eocd_offset_must_still_find_central_directory(self):
        case, archive, central_offset = self.make_case()
        tampered = bytearray(archive)
        eocd_offset = len(tampered) - 22
        zip64_eocd_offset = struct.unpack_from("<Q", tampered, eocd_offset - 20 + 8)[0]
        struct.pack_into("<I", tampered, eocd_offset + 16, central_offset + 1)
        struct.pack_into("<Q", tampered, zip64_eocd_offset + 48, central_offset + 17)

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_zip64_eocd_offset_disagreement(case, bytes(tampered))

        self.assertEqual("zip64-eocd-offset-disagreement", caught.exception.check)
        self.assertIn("regular EOCD central-directory span", str(caught.exception))


class CentralExtraLengthOverrunTests(TempDirTest):
    EXPECTATIONS = [
        {"operation": "list", "profile": "strict",
         "allowedOutcomes": ["list-succeeds", "list-fails"],
         "invariants": ["central-extra-length-overruns-archive",
                        "no-allocation-from-declared-sizes"],
         "failureStages": ["open", "list"]},
        {"operation": "read-entry", "profile": "strict",
         "allowedOutcomes": ["read-entry-content-matches", "read-entry-fails",
                             "read-entry-returns-unverified-bytes"],
         "invariants": ["central-extra-length-overruns-archive",
                        "no-allocation-from-declared-sizes"],
         "failureStages": ["open", "read-entry"]},
        {"operation": "integrity-check", "profile": "strict",
         "allowedOutcomes": ["integrity-passes", "integrity-fails",
                             "integrity-unchecked"],
         "invariants": ["central-extra-length-overruns-archive",
                        "no-allocation-from-declared-sizes"],
         "failureStages": ["open", "read-entry", "integrity-check"]},
        {"operation": "extract", "profile": "strict",
         "allowedOutcomes": ["extract-succeeds", "extract-fails"],
         "invariants": ["central-extra-length-overruns-archive",
                        "no-allocation-from-declared-sizes"],
         "failureStages": ["open", "read-entry", "extract"]},
    ]

    @classmethod
    def make_case(cls):
        contents = [("a.txt", b"A" * 100), ("b.bin", b"B" * 40)]
        control = make_zip(contents)
        archive = bytearray(control)
        eocd_offset = len(control) - vf.ZIP_EOCD_FIXED_SIZE
        central_offset = struct.unpack_from("<I", control, eocd_offset + 16)[0]
        name_length = struct.unpack_from("<H", control, central_offset + 28)[0]
        field_offset = central_offset + 30
        struct.pack_into("<H", archive, field_offset, 0x0400)
        archive = bytes(archive)

        mutation = {
            "code": "extra-field-truncated",
            "structure": "central-header",
            "offsetBasis": "before-mutation",
            "offset": field_offset,
            "explanation": "first central header claims 1024 extra-field bytes beyond EOF",
            "deletedLength": 2,
            "insertedLength": 2,
            "beforeSize": len(control),
            "afterSize": len(archive),
            "beforeSha256": sha256_hex(control),
            "afterSha256": sha256_hex(archive),
            "beforeHex": control[field_offset:field_offset + 4].hex(),
            "afterHex": archive[field_offset:field_offset + 4].hex(),
            "declaredValue": "declared-extra=1024 actual-extra=0",
        }
        entries = [
            entry_record(ordinal, name, content) | {
                "localHeaderOffset": 0 if ordinal == 0 else
                    struct.unpack_from("<I", control, central_offset + 46 + name_length + 42)[0],
                "centralDirectoryOffset": central_offset if ordinal == 0 else
                    central_offset + 46 + name_length,
            }
            for ordinal, (name, content) in enumerate(contents)
        ]
        case = case_for(
            "extra-field-truncated", "malformed", archive, entries,
            [mutation], cls.EXPECTATIONS)
        return case, archive, field_offset

    def test_full_verification_accepts_and_reports_the_overlong_central_extra_field(self):
        case, archive, _ = self.make_case()
        write_pair(self.dir, case, archive)

        report, exit_code = verify(self.dir)

        self.assertEqual(0, exit_code, report["fixtures"][0].get("failure"))
        fixture = report["fixtures"][0]
        audit = next(check for check in fixture["structureChecks"]
                     if check["check"] == "central-extra-length-overrun")
        self.assertIn("declared-extra=1024", audit["detail"])
        self.assertIn("beyond-eof=", audit["detail"])
        operations = {operation["operation"]: operation
                      for operation in fixture["operations"]}
        self.assertEqual("list-fails", operations["list"]["normalizedOutcome"])
        self.assertEqual("read-entry-fails", operations["read-entry"]["normalizedOutcome"])
        self.assertEqual("integrity-fails",
                         operations["integrity-check"]["normalizedOutcome"])
        self.assertEqual("not-run", operations["extract"]["normalizedOutcome"])
        for operation in operations.values():
            self.assertEqual(
                "not-run" if operation["operation"] == "extract" else "pass",
                operation["status"])
            self.assertIn("central-extra-length-overruns-archive",
                          operation["invariantsChecked"])

    def test_verifier_rejects_a_length_that_no_longer_overruns_the_archive(self):
        case, archive, field_offset = self.make_case()
        tampered = bytearray(archive)
        struct.pack_into("<H", tampered, field_offset, 0)

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_central_extra_length_overrun(case, bytes(tampered))

        self.assertEqual("central-extra-length-overrun", caught.exception.check)
        self.assertIn("does not claim past", str(caught.exception))


class UndeclaredTrailingDataTests(TempDirTest):
    TRAILING = b"zipper-tail-data"
    EXPECTATIONS = [
        {"operation": "list", "profile": "strict",
         "allowedOutcomes": ["list-succeeds", "list-fails"],
         "invariants": ["trailing-bytes-are-undeclared"],
         "failureStages": ["open", "list"]},
        {"operation": "read-entry", "profile": "strict",
         "allowedOutcomes": ["read-entry-content-matches", "read-entry-fails"],
         "invariants": ["trailing-bytes-are-undeclared"],
         "failureStages": ["open", "read-entry"]},
        {"operation": "integrity-check", "profile": "strict",
         "allowedOutcomes": ["integrity-passes", "integrity-unchecked",
                             "integrity-fails"],
         "invariants": ["trailing-bytes-are-undeclared"],
         "failureStages": ["open", "read-entry", "integrity-check"]},
        {"operation": "extract", "profile": "strict",
         "allowedOutcomes": ["extract-succeeds", "extract-fails"],
         "invariants": ["trailing-bytes-are-undeclared"],
         "failureStages": ["open", "read-entry", "extract"]},
    ]

    @classmethod
    def make_case(cls, archive=None, entries=None):
        content = b"trailing data control"
        if archive is None:
            control = make_zip([("a.txt", content)])
            archive = control + cls.TRAILING
        else:
            control = archive[:-len(cls.TRAILING)]
        eocd_offset = len(control) - vf.ZIP_EOCD_FIXED_SIZE
        mutation = {
            "code": "trailing-data-undeclared",
            "structure": "whole-archive",
            "offsetBasis": "before-mutation",
            "offset": len(control),
            "explanation": "synthetic undeclared trailing data",
            "deletedLength": 0,
            "insertedLength": len(cls.TRAILING),
            "beforeSize": len(control),
            "afterSize": len(archive),
            "beforeSha256": sha256_hex(control),
            "afterSha256": sha256_hex(archive),
            "afterHex": cls.TRAILING.hex(),
            "declaredValue": "trailing-bytes=16 undeclared=true",
        }
        case = case_for(
            "trailing-data-undeclared", "policy-sensitive", archive,
            entries if entries is not None else [entry_record(0, "a.txt", content)],
            [mutation], cls.EXPECTATIONS)
        return case, archive, eocd_offset

    def test_archive_must_contain_at_least_one_entry(self):
        archive = make_zip([]) + self.TRAILING
        case, archive, _ = self.make_case(archive)
        case["entries"] = []

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_undeclared_trailing_data(case, archive)

        self.assertEqual("undeclared-trailing-data", caught.exception.check)
        self.assertIn("at least one entry", str(caught.exception))

    def test_local_header_method_must_be_stored(self):
        control = bytearray(make_zip([("a.txt", b"trailing data control")]))
        struct.pack_into("<H", control, 8, zipfile.ZIP_DEFLATED)
        case, archive, _ = self.make_case(bytes(control) + self.TRAILING)
        case["entries"][0]["localHeaderMethod"] = zipfile.ZIP_DEFLATED

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_undeclared_trailing_data(case, archive)

        self.assertEqual("undeclared-trailing-data", caught.exception.check)
        self.assertIn("Stored", str(caught.exception))

    def test_central_directory_method_must_be_stored(self):
        control = bytearray(make_zip([("a.txt", b"trailing data control")]))
        central_offset = control.index(b"PK\x01\x02")
        struct.pack_into("<H", control, central_offset + 10, zipfile.ZIP_DEFLATED)
        case, archive, _ = self.make_case(bytes(control) + self.TRAILING)
        case["entries"][0]["centralDirectoryMethod"] = zipfile.ZIP_DEFLATED

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_undeclared_trailing_data(case, archive)

        self.assertEqual("undeclared-trailing-data", caught.exception.check)
        self.assertIn("Stored", str(caught.exception))

    def test_central_entry_disk_start_must_be_zero(self):
        case, archive, _ = self.make_case()
        tampered = bytearray(archive)
        central_offset = tampered.index(b"PK\x01\x02")
        struct.pack_into("<H", tampered, central_offset + 34, 1)
        case["mutations"][0]["beforeSha256"] = sha256_hex(tampered[:-len(self.TRAILING)])
        case["mutations"][0]["afterSha256"] = sha256_hex(tampered)

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_undeclared_trailing_data(case, bytes(tampered))

        self.assertEqual("undeclared-trailing-data", caught.exception.check)
        self.assertIn("nonzero disk", str(caught.exception))

    def test_local_extra_field_must_end_before_central_directory(self):
        _, archive, _ = self.make_case()
        tampered = bytearray(archive)
        central_offset = tampered.index(b"PK\x01\x02")
        local_name_length = struct.unpack_from("<H", tampered, 26)[0]
        local_name_start = vf.ZIP_LOCAL_HEADER_FIXED_SIZE
        extra_length = central_offset - local_name_start - local_name_length + 1
        struct.pack_into("<H", tampered, 28, extra_length)
        case, tampered, _ = self.make_case(bytes(tampered))
        write_pair(self.dir, case, tampered)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("undeclared-trailing-data", failure["check"])
        self.assertIn("local entry data extends into the central directory", failure["message"])

    def test_local_payload_must_end_before_central_directory(self):
        _, archive, _ = self.make_case()
        tampered = bytearray(archive)
        central_offset = tampered.index(b"PK\x01\x02")
        local_compressed_size = struct.unpack_from("<I", tampered, 18)[0] + 1
        central_compressed_size = struct.unpack_from("<I", tampered, central_offset + 20)[0] + 1
        local_uncompressed_size = struct.unpack_from("<I", tampered, 22)[0] + 1
        central_uncompressed_size = struct.unpack_from("<I", tampered, central_offset + 24)[0] + 1
        struct.pack_into("<I", tampered, 18, local_compressed_size)
        struct.pack_into("<I", tampered, 22, local_uncompressed_size)
        struct.pack_into("<I", tampered, central_offset + 20, central_compressed_size)
        struct.pack_into("<I", tampered, central_offset + 24, central_uncompressed_size)
        case, tampered, _ = self.make_case(bytes(tampered))
        write_pair(self.dir, case, tampered)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("undeclared-trailing-data", failure["check"])
        self.assertIn("local entry data extends into the central directory", failure["message"])

    def test_local_and_central_stored_declarations_must_match(self):
        content = b"trailing data control"
        control = make_zip([("a.txt", content)])
        central_offset = control.index(b"PK\x01\x02")
        mutations = [
            ("local CRC", 14, struct.unpack_from("<I", control, 14)[0] ^ 1),
            ("central CRC", central_offset + 16,
             struct.unpack_from("<I", control, central_offset + 16)[0] ^ 1),
            ("local compressed size", 18, len(content) + 1),
            ("central compressed size", central_offset + 20, len(content) + 1),
            ("local uncompressed size", 22, len(content) + 1),
            ("central uncompressed size", central_offset + 24, len(content) + 1),
        ]

        for field, offset, value in mutations:
            with self.subTest(field=field):
                tampered = bytearray(control)
                struct.pack_into("<I", tampered, offset, value)
                case, archive, _ = self.make_case(bytes(tampered) + self.TRAILING)

                with self.assertRaises(vf.VerificationError) as caught:
                    vf.verify_undeclared_trailing_data(case, archive)

                self.assertEqual("undeclared-trailing-data", caught.exception.check)
                self.assertIn("CRC or size declarations disagree", str(caught.exception))

    def test_payload_codec_must_be_stored(self):
        case, archive, _ = self.make_case()
        case["entries"][0]["payloadCodec"] = "deflate"

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_undeclared_trailing_data(case, archive)

        self.assertEqual("undeclared-trailing-data", caught.exception.check)
        self.assertIn("payloadCodec", str(caught.exception))

    def test_encrypted_entries_are_rejected(self):
        original = make_zip([("a.txt", b"trailing data control")])
        central_offset = original.index(b"PK\x01\x02")

        for field, offset in (("local", 6), ("central", central_offset + 8)):
            with self.subTest(field=field):
                control = bytearray(original)
                struct.pack_into("<H", control, offset, 1)
                case, archive, _ = self.make_case(bytes(control) + self.TRAILING)

                with self.assertRaises(vf.VerificationError) as caught:
                    vf.verify_undeclared_trailing_data(case, archive)

                self.assertEqual("undeclared-trailing-data", caught.exception.check)
                self.assertIn("encryption", str(caught.exception))

    def test_repeated_payload_ranges_respect_expanded_budget(self):
        content = b"shared payload"
        control = bytearray(make_zip([("dup.txt", content), ("dup.txt", content)]))
        first_central = control.index(b"PK\x01\x02")
        second_central = control.index(b"PK\x01\x02", first_central + 4)
        first_local_offset = struct.unpack_from("<I", control, first_central + 42)[0]
        struct.pack_into("<I", control, second_central + 42, first_local_offset)
        entries = [
            entry_record(0, "dup.txt", content),
            entry_record(1, "dup.txt", content),
        ]
        case, archive, _ = self.make_case(bytes(control) + self.TRAILING, entries=entries)
        case["limits"]["expandedBytesBudget"] = len(content)

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_undeclared_trailing_data(case, archive)

        self.assertEqual("undeclared-trailing-data", caught.exception.check)
        self.assertIn("expanded-bytes budget", str(caught.exception))

    def test_verifier_proves_the_length_anchored_zero_comment_eocd_and_suffix(self):
        case, archive, eocd_offset = self.make_case()

        detail = vf.verify_undeclared_trailing_data(case, archive)

        self.assertIn("eocd=%d" % eocd_offset, detail)
        self.assertIn("suffix=16-bytes comment-length=0", detail)

    def test_full_verification_checks_the_declared_invariant(self):
        case, archive, _ = self.make_case()
        write_pair(self.dir, case, archive)

        report, exit_code = verify(self.dir)

        self.assertEqual(0, exit_code, report["fixtures"][0]["failure"])
        fixture = report["fixtures"][0]
        self.assertIn(
            "undeclared-trailing-data",
            [check["check"] for check in fixture["structureChecks"]])
        operations = {operation["operation"]: operation
                      for operation in fixture["operations"]}
        for operation in operations.values():
            self.assertIn("trailing-bytes-are-undeclared",
                          operation["invariantsChecked"])

    def test_full_verification_accepts_entries_ordered_by_ordinal_key(self):
        first_content = b"first entry"
        second_content = b"second entry"
        control = make_zip([("a.txt", first_content), ("b.txt", second_content)])
        entries = [
            entry_record(1, "b.txt", second_content),
            entry_record(0, "a.txt", first_content),
        ]
        case, archive, _ = self.make_case(
            control + self.TRAILING,
            entries=entries)
        write_pair(self.dir, case, archive)

        report, exit_code = verify(self.dir)

        self.assertEqual(0, exit_code, report["fixtures"][0]["failure"])
        self.assertEqual("pass", report["fixtures"][0]["status"])

    def test_eocd_comment_length_must_remain_zero(self):
        case, archive, eocd_offset = self.make_case()
        tampered = bytearray(archive)
        struct.pack_into("<H", tampered, eocd_offset + 20, 1)

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_undeclared_trailing_data(case, bytes(tampered))

        self.assertEqual("undeclared-trailing-data", caught.exception.check)
        self.assertIn("comment length", str(caught.exception))

    def test_suffix_must_be_exactly_sixteen_bytes_after_eocd(self):
        case, archive, _ = self.make_case()
        tampered = archive + b"x"

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_undeclared_trailing_data(case, tampered)

        self.assertEqual("undeclared-trailing-data", caught.exception.check)
        self.assertIn("length-anchored EOCD", str(caught.exception))

    def test_suffix_bytes_must_match_expected_ascii(self):
        case, archive, _ = self.make_case()
        tampered = bytearray(archive)
        tampered[-1] ^= 1

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_undeclared_trailing_data(case, bytes(tampered))

        self.assertEqual("undeclared-trailing-data", caught.exception.check)
        self.assertIn("exact 16-byte undeclared suffix", str(caught.exception))

    def test_mutation_record_must_describe_undeclared_suffix(self):
        case, archive, _ = self.make_case()
        invalid_values = {
            "code": "other-mutation",
            "structure": "local-header",
            "offset": 0,
            "deletedLength": 1,
            "insertedLength": 15,
            "beforeSize": len(archive),
            "afterSize": len(archive) + 1,
            "beforeSha256": "0" * 64,
            "afterSha256": "0" * 64,
            "afterHex": "00" * len(self.TRAILING),
            "declaredValue": "trailing-bytes=16 undeclared=false",
        }

        for field, value in invalid_values.items():
            with self.subTest(field=field):
                tampered_case, archive, _ = self.make_case()
                tampered_case["mutations"][0][field] = value

                with self.assertRaises(vf.VerificationError) as caught:
                    vf.verify_undeclared_trailing_data(tampered_case, archive)

                self.assertEqual("undeclared-trailing-data", caught.exception.check)
                self.assertIn("mutation record", str(caught.exception))

    def test_exactly_one_mutation_record_is_required(self):
        case, archive, _ = self.make_case()

        for mutations in ([], [case["mutations"][0], case["mutations"][0]]):
            with self.subTest(mutation_count=len(mutations)):
                tampered_case, archive, _ = self.make_case()
                tampered_case["mutations"] = mutations

                with self.assertRaises(vf.VerificationError) as caught:
                    vf.verify_undeclared_trailing_data(tampered_case, archive)

                self.assertEqual("undeclared-trailing-data", caught.exception.check)
                self.assertIn("one trailing-data mutation record", str(caught.exception))

    def test_central_directory_must_end_at_eocd(self):
        case, archive, eocd_offset = self.make_case()
        tampered = bytearray(archive)
        cd_size = struct.unpack_from("<I", tampered, eocd_offset + 12)[0]
        struct.pack_into("<I", tampered, eocd_offset + 12, cd_size + 1)

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_undeclared_trailing_data(case, bytes(tampered))

        self.assertEqual("undeclared-trailing-data", caught.exception.check)
        self.assertIn("does not end at the EOCD", str(caught.exception))

    def test_eocd_disk_and_entry_counts_must_match_single_disk_archive(self):
        for field_offset, value in ((4, 1), (6, 1), (8, 2), (10, 2)):
            with self.subTest(field_offset=field_offset):
                case, archive, eocd_offset = self.make_case()
                tampered = bytearray(archive)
                struct.pack_into("<H", tampered, eocd_offset + field_offset, value)

                with self.assertRaises(vf.VerificationError) as caught:
                    vf.verify_undeclared_trailing_data(case, bytes(tampered))

                self.assertEqual("undeclared-trailing-data", caught.exception.check)
                self.assertIn("disk or entry-count fields disagree", str(caught.exception))

    def test_expectation_entry_ordinal_must_match_archive_order(self):
        case, archive, _ = self.make_case()
        case["entries"][0]["ordinal"] = 1
        write_pair(self.dir, case, archive)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("undeclared-trailing-data", failure["check"])
        self.assertIn("ordinal", failure["message"])

    def test_expectation_raw_names_must_match_archive_names(self):
        case, archive, _ = self.make_case()
        case["entries"][0]["localNameRaw"] = b"b.txt".hex()
        case["entries"][0]["centralNameRaw"] = b"b.txt".hex()

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_undeclared_trailing_data(case, archive)

        self.assertEqual("undeclared-trailing-data", caught.exception.check)
        self.assertIn("entry names do not match the Expectation File", str(caught.exception))

    def test_expectation_cannot_relabel_file_entry_as_directory(self):
        case, archive, _ = self.make_case()
        entry = case["entries"][0]
        entry["kind"] = "directory"
        entry.pop("payloadCodec")
        entry.pop("contentSha256")
        write_pair(self.dir, case, archive)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("expectation-content", failure["check"])
        self.assertIn("kind 'directory'", failure["message"])

    def test_local_and_central_names_must_match(self):
        case, archive, _ = self.make_case()
        control = bytearray(archive[:-len(self.TRAILING)])
        control[30] = ord("b")
        case, tampered, _ = self.make_case(bytes(control) + self.TRAILING)

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_undeclared_trailing_data(case, tampered)

        self.assertEqual("undeclared-trailing-data", caught.exception.check)
        self.assertIn("local and central entry names disagree", str(caught.exception))


class AdlsSegmentTests(unittest.TestCase):
    @staticmethod
    def make_case(case_key, segments):
        name = "/".join("d%02d" % index for index in range(1, segments)) + "/target.txt"
        case = {
            "caseKey": case_key,
            "entries": [entry_record(0, name, b"x")],
        }
        return case, name

    def test_boundary_carries_exactly_63_segments(self):
        case, name = self.make_case("path-adls-segments-boundary", 63)

        detail = vf.verify_adls_segments(case)

        self.assertIn("segments=63", detail)
        self.assertIn("account-relative=65", detail)

    def test_exceeded_carries_exactly_64_segments(self):
        case, name = self.make_case("path-adls-segments-exceeded", 64)

        detail = vf.verify_adls_segments(case)

        self.assertIn("segments=64", detail)
        self.assertIn("account-relative=66", detail)

    def test_wrong_segment_count_is_rejected(self):
        case, name = self.make_case("path-adls-segments-boundary", 62)

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_adls_segments(case)

        self.assertEqual("adls-segments", caught.exception.check)

    def test_relative_marker_segment_is_rejected(self):
        case, name = self.make_case("path-adls-segments-boundary", 63)
        case["entries"][0]["readableName"] = name.replace("d01", "..", 1)

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_adls_segments(case)

        self.assertEqual("adls-segments", caught.exception.check)


class EncodingTrailByteTests(unittest.TestCase):
    @staticmethod
    def make_zip(case_key):
        """A minimal single-entry stored archive with 'ab.txt' patched to the
        case's legacy-codec trail-byte name in both headers."""
        import io
        import struct
        import zipfile

        _, expected_hex, _ = vf.ENCODING_TRAIL_BYTE_CASES[case_key]
        lead = int(expected_hex[:2], 16)
        buf = io.BytesIO()
        with zipfile.ZipFile(buf, "w") as zf:
            zf.writestr(zipfile.ZipInfo("ab.txt"), b"x")
        zip_bytes = bytearray(buf.getvalue())
        cd_offset = struct.unpack_from("<I", zip_bytes, len(zip_bytes) - 22 + 16)[0]
        zip_bytes[30] = lead
        zip_bytes[31] = 0x5C
        zip_bytes[cd_offset + 46] = lead
        zip_bytes[cd_offset + 47] = 0x5C
        return bytes(zip_bytes)

    @staticmethod
    def make_case(case_key, zip_bytes=None):
        _, expected_hex, expected_name = vf.ENCODING_TRAIL_BYTE_CASES[case_key]
        return {
            "caseKey": case_key,
            "entries": [{
                "ordinal": 0,
                "kind": "file",
                "localNameRaw": expected_hex,
                "centralNameRaw": expected_hex,
                "readableName": expected_name,
            }],
        }

    def test_named_consumer_decodes_each_codec_without_split(self):
        for case_key in vf.ENCODING_TRAIL_BYTE_CASES:
            with self.subTest(caseKey=case_key):
                codec = vf.ENCODING_TRAIL_BYTE_CASES[case_key][0]
                detail = vf.verify_encoding_trail_bytes(self.make_case(case_key), self.make_zip(case_key))
                self.assertIn(codec, detail)
                self.assertIn("no-spurious-split", detail)

    def test_decode_failure_fails_closed(self):
        case = self.make_case("encoding-cp932-trail-backslash")
        self.make_zip("encoding-cp932-trail-backslash")
        overrides = {
            "encoding-cp932-trail-backslash": ("cp932", "ef5c2e747874", "表.txt"),
            "encoding-big5-trail-backslash": ("not-a-codec", "b35c2e747874", "許.txt"),
        }
        original = dict(vf.ENCODING_TRAIL_BYTE_CASES)
        try:
            vf.ENCODING_TRAIL_BYTE_CASES.update(overrides)
            # Invalid CP932 lead byte: UnicodeDecodeError arm.
            case["entries"][0]["localNameRaw"] = overrides["encoding-cp932-trail-backslash"][1]
            case["entries"][0]["centralNameRaw"] = overrides["encoding-cp932-trail-backslash"][1]
            with self.assertRaises(vf.VerificationError) as caught:
                vf.verify_encoding_trail_bytes(case, self.make_zip("encoding-cp932-trail-backslash"))
            self.assertIn("failed to decode", str(caught.exception))

            # Unknown codec name: LookupError arm.
            case = self.make_case("encoding-big5-trail-backslash")
            with self.assertRaises(vf.VerificationError) as caught:
                vf.verify_encoding_trail_bytes(case, self.make_zip("encoding-big5-trail-backslash"))
            self.assertIn("failed to decode", str(caught.exception))
        finally:
            vf.ENCODING_TRAIL_BYTE_CASES.clear()
            vf.ENCODING_TRAIL_BYTE_CASES.update(original)

    def test_local_raw_name_mismatch_is_rejected(self):
        case_key = "encoding-cp932-trail-backslash"
        case = self.make_case(case_key)
        zip_bytes = bytearray(self.make_zip(case_key))
        zip_bytes[31] = 0x2E

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_encoding_trail_bytes(case, bytes(zip_bytes))

        self.assertEqual("encoding-trail-byte", caught.exception.check)

    def test_unknown_case_key_is_rejected(self):
        case = self.make_case("encoding-cp932-trail-backslash")
        case["caseKey"] = "encoding-some-other-codec"

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_encoding_trail_bytes(case, self.make_zip("encoding-cp932-trail-backslash"))

        self.assertEqual("encoding-trail-byte", caught.exception.check)

    def test_multi_entry_case_is_rejected(self):
        case = self.make_case("encoding-cp932-trail-backslash")
        case["entries"].append(dict(case["entries"][0], ordinal=1))

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_encoding_trail_bytes(case, self.make_zip("encoding-cp932-trail-backslash"))

        self.assertEqual("encoding-trail-byte", caught.exception.check)

    def test_sidecar_raw_hex_mismatch_is_rejected(self):
        case = self.make_case("encoding-cp932-trail-backslash")
        case["entries"][0]["localNameRaw"] = "ab2e747874"

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_encoding_trail_bytes(case, self.make_zip("encoding-cp932-trail-backslash"))

        self.assertEqual("encoding-trail-byte", caught.exception.check)

    def test_central_raw_name_mismatch_is_rejected(self):
        case_key = "encoding-big5-trail-backslash"
        case = self.make_case(case_key)
        zip_bytes = bytearray(self.make_zip(case_key))
        import struct
        cd_offset = struct.unpack_from("<I", zip_bytes, len(zip_bytes) - 22 + 16)[0]
        zip_bytes[cd_offset + 47] = 0x2E

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_encoding_trail_bytes(case, bytes(zip_bytes))

        self.assertEqual("encoding-trail-byte", caught.exception.check)

    def test_bit11_set_is_rejected(self):
        case_key = "encoding-gbk-trail-backslash"
        case = self.make_case(case_key)
        zip_bytes = bytearray(self.make_zip(case_key))
        import struct
        cd_offset = struct.unpack_from("<I", zip_bytes, len(zip_bytes) - 22 + 16)[0]
        struct.pack_into("<H", zip_bytes, cd_offset + 8, 0x0800)

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_encoding_trail_bytes(case, bytes(zip_bytes))

        self.assertEqual("encoding-trail-byte", caught.exception.check)

    def test_readable_name_mismatch_is_rejected(self):
        case = self.make_case("encoding-cp932-trail-backslash")
        case["entries"][0]["readableName"] = "ab.txt"

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_encoding_trail_bytes(case, self.make_zip("encoding-cp932-trail-backslash"))

        self.assertEqual("encoding-trail-byte", caught.exception.check)


class EncodingLocalCentralCodecDivergenceTests(unittest.TestCase):
    @staticmethod
    def make_zip():
        """A stored entry rewritten to CP932 local and UTF-8 central names."""
        import io
        import struct
        import zipfile

        local_name = bytes.fromhex("81982e747874")
        central_name = bytes.fromhex("c2a72e747874")
        buf = io.BytesIO()
        with zipfile.ZipFile(buf, "w") as archive:
            archive.writestr("ab.txt", b"x")
        zip_bytes = bytearray(buf.getvalue())
        cd_offset = struct.unpack_from("<I", zip_bytes, len(zip_bytes) - 22 + 16)[0]
        zip_bytes[30:36] = local_name
        zip_bytes[cd_offset + 46:cd_offset + 52] = central_name
        central_flags = struct.unpack_from("<H", zip_bytes, cd_offset + 8)[0]
        struct.pack_into("<H", zip_bytes, cd_offset + 8, central_flags | 0x0800)
        return bytes(zip_bytes)

    @staticmethod
    def make_case():
        return {
            "caseKey": "encoding-local-central-codec-divergence",
            "entries": [{
                "ordinal": 0,
                "kind": "file",
                "localNameRaw": "81982e747874",
                "centralNameRaw": "c2a72e747874",
                "readableName": "§.txt",
            }],
        }

    def test_named_codecs_decode_divergent_header_names_to_same_logical_name(self):
        detail = vf.verify_encoding_codec_divergence(
            self.make_case(), self.make_zip())

        self.assertIn("cp932=§.txt", detail)
        self.assertIn("utf-8=§.txt", detail)

    def test_local_header_name_bytes_must_match_cp932(self):
        zip_bytes = bytearray(self.make_zip())
        zip_bytes[30] ^= 0x01

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_encoding_codec_divergence(
                self.make_case(), bytes(zip_bytes))

        self.assertEqual("encoding-codec-divergence", caught.exception.check)
        self.assertIn("local header does not carry the expected CP932 name", str(caught.exception))

    def test_central_header_name_bytes_must_match_utf8(self):
        zip_bytes = bytearray(self.make_zip())
        import struct
        cd_offset = struct.unpack_from("<I", zip_bytes, len(zip_bytes) - 22 + 16)[0]
        zip_bytes[cd_offset + 46] ^= 0x01

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_encoding_codec_divergence(
                self.make_case(), bytes(zip_bytes))

        self.assertEqual("encoding-codec-divergence", caught.exception.check)
        self.assertIn("central header does not carry the expected UTF-8 name", str(caught.exception))

    def test_local_utf8_flag_is_rejected(self):
        zip_bytes = bytearray(self.make_zip())
        import struct
        local_flags = struct.unpack_from("<H", zip_bytes, 6)[0]
        struct.pack_into("<H", zip_bytes, 6, local_flags | 0x0800)

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_encoding_codec_divergence(
                self.make_case(), bytes(zip_bytes))

        self.assertEqual("encoding-codec-divergence", caught.exception.check)

    def test_central_utf8_flag_is_required(self):
        zip_bytes = bytearray(self.make_zip())
        import struct
        cd_offset = struct.unpack_from("<I", zip_bytes, len(zip_bytes) - 22 + 16)[0]
        central_flags = struct.unpack_from("<H", zip_bytes, cd_offset + 8)[0]
        struct.pack_into("<H", zip_bytes, cd_offset + 8, central_flags & ~0x0800)

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_encoding_codec_divergence(
                self.make_case(), bytes(zip_bytes))

        self.assertEqual("encoding-codec-divergence", caught.exception.check)
        self.assertIn("central bit 11", str(caught.exception))

    def test_sidecar_names_must_match_the_header_codecs(self):
        for field, wrong_value in (
                ("localNameRaw", "61622e747874"),
                ("centralNameRaw", "61622e747874")):
            with self.subTest(field=field):
                case = self.make_case()
                case["entries"][0][field] = wrong_value

                with self.assertRaises(vf.VerificationError) as caught:
                    vf.verify_encoding_codec_divergence(
                        case, self.make_zip())

                self.assertEqual("encoding-codec-divergence", caught.exception.check)
                self.assertIn("sidecar raw hex", str(caught.exception))

    def test_sidecar_readable_name_must_match_decoded_names(self):
        case = self.make_case()
        case["entries"][0]["readableName"] = "ab.txt"

        with self.assertRaises(vf.VerificationError) as caught:
            vf.verify_encoding_codec_divergence(
                case, self.make_zip())

        self.assertEqual("encoding-codec-divergence", caught.exception.check)
        self.assertIn("readableName", str(caught.exception))


class HostileNameTests(unittest.TestCase):
    NAMES = ("x/../../docs../e.txt", "..%2f..%2fescape.txt")

    @classmethod
    def make_case(cls):
        contents = (b"sibling-prefix", b"encoded-traversal")
        archive = make_zip(list(zip(cls.NAMES, contents)))
        entries = [
            entry_record(ordinal, name, content)
            for ordinal, (name, content) in enumerate(zip(cls.NAMES, contents))
        ]
        return {"caseKey": "name-sibling-prefix-traversal", "entries": entries}, archive

    def test_sibling_prefix_names_match_sidecar_and_both_raw_headers(self):
        case, archive = self.make_case()

        detail = vf.verify_hostile_name(case, archive)

        self.assertIn("entries=2", detail)
        self.assertIn("local-central-equal", detail)

    def test_sibling_prefix_name_byte_mismatch_fails(self):
        case, archive = self.make_case()
        eocd_offset = len(archive) - 22
        cd_offset = struct.unpack_from("<I", archive, eocd_offset + 16)[0]

        cursor = cd_offset
        for ordinal in range(len(case["entries"])):
            name_length, extra_length, comment_length = struct.unpack_from(
                "<HHH", archive, cursor + 28)
            local_offset = struct.unpack_from("<I", archive, cursor + 42)[0]
            for offset, expected_detail in (
                    (local_offset + 30, "local name %d" % ordinal),
                    (cursor + 46, "central name %d" % ordinal)):
                with self.subTest(header=expected_detail):
                    tampered = bytearray(archive)
                    tampered[offset] ^= 1

                    with self.assertRaises(vf.VerificationError) as caught:
                        vf.verify_hostile_name(case, bytes(tampered))

                    self.assertEqual("hostile-name", caught.exception.check)
                    self.assertIn(expected_detail, str(caught.exception))

            cursor += 46 + name_length + extra_length + comment_length

    def test_sibling_prefix_sidecar_name_mismatch_fails(self):
        for ordinal, field, wrong_value in (
                (0, "localNameRaw", "00"),
                (1, "centralNameRaw", "00"),
                (0, "readableName", "x/../../docs../wrong.txt")):
            with self.subTest(field=field):
                case, archive = self.make_case()
                case["entries"][ordinal][field] = wrong_value

                with self.assertRaises(vf.VerificationError) as caught:
                    vf.verify_hostile_name(case, archive)

                self.assertEqual("hostile-name", caught.exception.check)
                self.assertIn("sidecar", str(caught.exception))


class PositiveControlTests(TempDirTest):
    def test_committed_valid_empty_vector_passes(self):
        with open(os.path.join(VECTOR_DIR, "valid-empty.json"), "r", encoding="utf-8") as handle:
            case = json.load(handle)
        fixture_id = case["fixtureId"]
        shutil.copy(os.path.join(VECTOR_DIR, "valid-empty.json"),
                    os.path.join(self.dir, fixture_id + ".json"))
        shutil.copy(os.path.join(VECTOR_DIR, "valid-empty.zip"),
                    os.path.join(self.dir, fixture_id + ".zip"))

        report, exit_code = verify(self.dir)

        self.assertEqual(0, exit_code, report["directoryProblems"])
        self.assertEqual("pass", report["fixtures"][0]["status"])

    def test_synthetic_valid_pair_passes_all_operations(self):
        self.publish_valid()

        report, exit_code = verify(self.dir)

        self.assertEqual(0, exit_code)
        operations = {op["operation"]: op for op in report["fixtures"][0]["operations"]}
        self.assertEqual("list-succeeds", operations["list"]["normalizedOutcome"])
        self.assertEqual("read-entry-content-matches",
                         operations["read-entry"]["normalizedOutcome"])
        self.assertEqual("integrity-passes", operations["integrity-check"]["normalizedOutcome"])
        self.assertEqual("extract-succeeds", operations["extract"]["normalizedOutcome"])

    def test_platformScopedPythonAdapterCheck_RunsWithoutApplicableExpectations(self):
        case, zip_bytes = self.publish_valid()
        case["expectations"] = [
            {**expectation, "platform": "adls-gen2"}
            for expectation in case["expectations"]
        ]
        case["adapterChecks"] = [
            {"adapter": "python-zipfile", "action": "list",
             "expectedOutcome": "list-succeeds"},
        ]
        write_pair(self.dir, case, zip_bytes)

        report, exit_code = verify(self.dir)

        fixture = report["fixtures"][0]
        operations = {operation["operation"]: operation for operation in fixture["operations"]}
        self.assertEqual(0, exit_code)
        self.assertEqual("skipped", fixture["status"])
        self.assertEqual("not-run", operations["list"]["status"])
        self.assertEqual({"list": "list-succeeds"}, fixture["adapterCheckOutcomes"])

    def test_resource_counts_are_bounded_by_the_report(self):
        case, _ = self.publish_valid()

        report, exit_code = verify(self.dir)

        self.assertEqual(0, exit_code)
        summary = report["summary"]
        self.assertEqual(1, summary["subprocessCount"])
        self.assertLessEqual(summary["bytesRead"],
                             case["limits"]["expandedBytesBudget"] * 4)


class TamperTests(TempDirTest):
    def test_tampered_archive_byte_fails_for_identity_reason(self):
        case, zip_bytes = self.publish_valid()
        zip_bytes = bytearray(zip_bytes)
        zip_bytes[-1] ^= 0xFF  # flip a byte inside the EOCD comment area
        with open(os.path.join(self.dir, case["fixtureId"] + ".zip"), "wb") as handle:
            handle.write(zip_bytes)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("archive-size-sha", failure["check"])

    def test_tampered_json_hash_fails(self):
        case, _ = self.publish_valid()
        case, path = self.rewrite_case(case)
        case["archive"]["sha256"] = "0" * 64
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        self.assertEqual("archive-size-sha", report["fixtures"][0]["failure"]["check"])

    def test_tampered_fixture_id_fails(self):
        case, _ = self.publish_valid()
        case, path = self.rewrite_case(case)
        case["fixtureId"] = "atc-" + "0" * 64
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        self.assertEqual("fixture-id", report["fixtures"][0]["failure"]["check"])

    def test_renamed_basename_fails(self):
        case, _ = self.publish_valid()
        os.rename(os.path.join(self.dir, case["fixtureId"] + ".zip"),
                  os.path.join(self.dir, "atc-" + "1" * 64 + ".zip"))

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        self.assertTrue(any("has no Expectation File" in problem
                            for problem in report["directoryProblems"]))

    def test_duplicate_entry_ordinal_fails(self):
        case, _ = self.publish_valid()
        case, path = self.rewrite_case(case)
        case["entries"].append(dict(case["entries"][0]))
        case["limits"]["entryCount"] = 2
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        self.assertEqual("entries-ordinals", report["fixtures"][0]["failure"]["check"])

    def test_tampered_mutation_offset_fails(self):
        case, patched = self.publish_crc_corrupt()
        case, path = self.rewrite_case(case)
        case["mutations"][0]["offset"] = len(patched) + 100  # outside the archive
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        self.assertEqual("mutations", report["fixtures"][0]["failure"]["check"])
        self.assertIn("outside the before-mutation archive",
                      report["fixtures"][0]["failure"]["message"])

    def test_tampered_allowed_outcome_fails_for_oracle_reason(self):
        case, _ = self.publish_valid()
        case, path = self.rewrite_case(case)
        case["expectations"][0]["allowedOutcomes"] = ["list-fails"]  # reader lists fine
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        operations = {op["operation"]: op for op in report["fixtures"][0]["operations"]}
        self.assertEqual("fail", operations["list"]["status"])
        self.assertIn("outside the allowed outcomes", operations["list"]["reason"])

    def test_entry_count_lie_fails_the_list_operation(self):
        """A self-consistent entries[] lie (distinct ordinals, matching
        limits.entryCount) must still fail: the reader's own entry count is
        compared against the declared count, not just taken on faith."""
        case, zip_bytes = self.publish_valid()
        case, path = self.rewrite_case(case)
        # Drop one entry record and adjust the declared count to stay consistent.
        case["entries"] = case["entries"][:-1] if case["entries"] else []
        case["limits"]["entryCount"] = len(case["entries"])
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        operations = {op["operation"]: op for op in report["fixtures"][0]["operations"]}
        self.assertEqual("list-fails", operations["list"]["normalizedOutcome"])
        self.assertEqual("fail", operations["list"]["status"])

    def test_valid_declared_unsafe_name_never_extracts(self):
        """Classification is never trusted for extraction: a 'valid' fixture
        whose Archive carries a parent-traversal name records extract as
        not-run, which cannot satisfy the valid extract expectation."""
        content = b"escape payload"
        zip_bytes = make_zip([("../escape.txt", content)])
        case = case_for("valid-lie", "valid", zip_bytes,
                        [entry_record(0, "../escape.txt", content)], [],
                        VALID_EXPECTATIONS)
        write_pair(self.dir, case, zip_bytes)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        operations = {op["operation"]: op for op in report["fixtures"][0]["operations"]}
        self.assertEqual("not-run", operations["extract"]["normalizedOutcome"])
        self.assertEqual("fail", operations["extract"]["status"])

    def test_missing_prerequisite_fails_without_silent_skip(self):
        self.publish_valid()

        report, exit_code = verify(self.dir, ajv="definitely-not-a-command --x")

        self.assertEqual(1, exit_code)
        self.assertTrue(any("missing prerequisite" in problem
                            for problem in report["directoryProblems"]))

    def test_missing_restore_fails_with_restore_guidance(self):
        """Ticket #932: an unrestored pinned CLI fails closed with the exact
        restore step, without attempting any download (nothing is executed)."""
        ajv = vf.AjvValidator(SCHEMA, "node /nonexistent/ajv-cli/dist/index.js")

        problem = ajv.check_prerequisite()

        self.assertIn("npm ci", problem)
        self.assertIn("never downloads", problem)

    def test_archive_over_16mib_fails_before_reading_file_contents(self):
        case, _ = self.publish_valid()
        zip_path = os.path.join(self.dir, case["fixtureId"] + ".zip")
        with open(zip_path, "wb") as handle:
            handle.truncate(16 * 1024 * 1024 + 1)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        fixture = report["fixtures"][0]
        self.assertEqual("archive-size-sha", fixture["failure"]["check"])
        self.assertIn("over the 16 MiB physical budget", fixture["failure"]["message"])
        self.assertEqual(0, fixture.get("bytesRead", 0))

    def test_forged_physical_size_cannot_increase_hard_limit(self):
        case, _ = self.publish_valid()
        over_limit = 16 * 1024 * 1024 + 1
        zip_path = os.path.join(self.dir, case["fixtureId"] + ".zip")
        with open(zip_path, "wb") as handle:
            handle.truncate(over_limit)
        case, path = self.rewrite_case(case)
        case["archive"]["physicalSize"] = over_limit
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        fixture = report["fixtures"][0]
        self.assertEqual("archive-size-sha", fixture["failure"]["check"])
        self.assertIn("over the 16 MiB physical budget", fixture["failure"]["message"])
        self.assertEqual(0, fixture.get("bytesRead", 0))

    def test_archive_exact_16mib_pre_check_allowed(self):
        case, _ = self.publish_valid()
        zip_path = os.path.join(self.dir, case["fixtureId"] + ".zip")
        with open(zip_path, "wb") as handle:
            handle.truncate(16 * 1024 * 1024)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        fixture = report["fixtures"][0]
        self.assertNotIn("over the 16 MiB physical budget",
                         str(fixture.get("failure", {}).get("message", "")))

    def test_expectation_file_over_1mib_fails_on_disk_size(self):
        case, _ = self.publish_valid()
        case, path = self.rewrite_case(case)
        with open(path, "a", encoding="utf-8") as handle:
            handle.write(" " * (1024 * 1024))

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        fixture = report["fixtures"][0]
        self.assertEqual("json-bytes-budget", fixture["failure"]["check"])
        self.assertIn("over the 1 MiB budget", fixture["failure"]["message"])

    def test_tampered_json_bytes_budget_over_1mib_fails(self):
        case, _ = self.publish_valid()
        case, path = self.rewrite_case(case)
        case["limits"]["jsonBytesBudget"] = 1024 * 1024 + 1
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        fixture = report["fixtures"][0]
        self.assertEqual("json-bytes-budget", fixture["failure"]["check"])
        self.assertIn("exceeds the 1 MiB budget", fixture["failure"]["message"])

    def test_tampered_expanded_bytes_budget_over_32mib_fails(self):
        case, _ = self.publish_valid()
        case, path = self.rewrite_case(case)
        case["limits"]["expandedBytesBudget"] = 32 * 1024 * 1024 + 1
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        fixture = report["fixtures"][0]
        self.assertEqual("expanded-bytes-budget", fixture["failure"]["check"])
        self.assertIn("exceeds the 32 MiB budget", fixture["failure"]["message"])

    def test_tampered_entry_count_over_1000_fails(self):
        case, _ = self.publish_valid()
        case, path = self.rewrite_case(case)
        case["limits"]["entryCount"] = 1001
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        fixture = report["fixtures"][0]
        self.assertEqual("entries-ordinals", fixture["failure"]["check"])
        self.assertIn("exceeds the 1000 entry budget", fixture["failure"]["message"])

    def test_tampered_deadline_seconds_over_10_fails(self):
        case, _ = self.publish_valid()
        case, path = self.rewrite_case(case)
        case["limits"]["deadlineSeconds"] = 11
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        fixture = report["fixtures"][0]
        self.assertEqual("deadline", fixture["failure"]["check"])
        self.assertIn("exceeds the 10-second budget", fixture["failure"]["message"])

    def test_total_folder_over_256mib_fails_as_directory_problem(self):
        case, _ = self.publish_valid()
        zip_path = os.path.join(self.dir, case["fixtureId"] + ".zip")
        with open(zip_path, "wb") as handle:
            handle.truncate(256 * 1024 * 1024 + 1)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        self.assertTrue(any("over the 256 MiB budget" in problem
                            for problem in report["directoryProblems"]))

    def test_multiple_archives_under_16mib_over_256mib_folder_fails(self):
        # 18 pairs each 15 MiB (< 16 MiB archive limit), totaling 270 MiB (> 256 MiB folder budget)
        for i in range(18):
            fid = "atc-" + f"{i:02x}" * 32
            zip_path = os.path.join(self.dir, fid + ".zip")
            json_path = os.path.join(self.dir, fid + ".json")
            with open(zip_path, "wb") as h:
                h.truncate(15 * 1024 * 1024)
            with open(json_path, "w", encoding="utf-8") as h:
                h.write("{}")

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        self.assertTrue(any("over the 256 MiB budget" in problem
                            for problem in report["directoryProblems"]))
        self.assertEqual(0, len(report["fixtures"]))

    def test_metadata_over_limit_physical_size_rejects_without_reading_zip(self):
        case, _ = self.publish_valid()
        case, path = self.rewrite_case(case)
        case["archive"]["physicalSize"] = 16 * 1024 * 1024 + 1
        self.persist(path, case)
        zip_path = os.path.join(self.dir, case["fixtureId"] + ".zip")
        os.chmod(zip_path, 0o000)
        try:
            report, exit_code = verify(self.dir)
            self.assertEqual(1, exit_code)
            self.assertEqual("archive-size-sha", report["fixtures"][0]["failure"]["check"])
            self.assertIn("exceeds the 16 MiB physical budget", report["fixtures"][0]["failure"]["message"])
        finally:
            os.chmod(zip_path, 0o644)

    def test_tampered_local_header_method_fails(self):
        case, zip_bytes = self.publish_valid()
        case_data, path = self.rewrite_case(case)
        case_data["entries"][0]["localHeaderMethod"] = 8
        self.persist(path, case_data)

        report, exit_code = verify(self.dir)
        self.assertEqual(1, exit_code)
        fixture = report["fixtures"][0]
        self.assertEqual("fail", fixture["status"])
        self.assertEqual("compression-methods", fixture["failure"]["check"])
        self.assertIn("localHeaderMethod 8 does not match wire 0", fixture["failure"]["message"])

    def test_tampered_central_directory_method_fails(self):
        case, zip_bytes = self.publish_valid()
        case_data, path = self.rewrite_case(case)
        case_data["entries"][0]["centralDirectoryMethod"] = 8
        self.persist(path, case_data)

        report, exit_code = verify(self.dir)
        self.assertEqual(1, exit_code)
        fixture = report["fixtures"][0]
        self.assertEqual("fail", fixture["status"])
        self.assertEqual("compression-methods", fixture["failure"]["check"])
        self.assertIn("centralDirectoryMethod 8 does not match wire 0", fixture["failure"]["message"])


class CrcCorruptTests(TempDirTest):
    def test_crc_corrupt_pair_passes_with_rejected_integrity(self):
        self.publish_crc_corrupt()

        report, exit_code = verify(self.dir)

        self.assertEqual(0, exit_code)
        operations = {op["operation"]: op for op in report["fixtures"][0]["operations"]}
        # Listing succeeded, but the integrity outcome must reflect the CRC lie.
        self.assertEqual("list-succeeds", operations["list"]["normalizedOutcome"])
        self.assertEqual("crc-mismatch-rejected",
                         operations["integrity-check"]["normalizedOutcome"])

    def test_crc_corrupt_cannot_pass_strict_integrity_because_listing_succeeded(self):
        case, _ = self.publish_crc_corrupt()
        case, path = self.rewrite_case(case)
        for expectation in case["expectations"]:
            if expectation["operation"] == "integrity-check":
                # A lying oracle: claim the only passing outcome is a clean pass.
                expectation["allowedOutcomes"] = ["integrity-passes"]
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        operations = {op["operation"]: op for op in report["fixtures"][0]["operations"]}
        self.assertEqual("fail", operations["integrity-check"]["status"])
        self.assertEqual("crc-mismatch-rejected",
                         operations["integrity-check"]["normalizedOutcome"])

    def test_crc_control_is_reconstructed_from_inline_hex(self):
        self.publish_crc_corrupt()

        report, _ = verify(self.dir)

        mutations_check = [c for c in report["fixtures"][0]["structureChecks"]
                           if c["check"] == "mutations"][0]
        self.assertIn("control-reconstructed", mutations_check["detail"])


class DuplicateNameTests(TempDirTest):
    def test_duplicate_names_with_distinct_payloads_are_both_read_and_checked(self):
        case, _ = self.publish_duplicate_names()

        report, exit_code = verify(self.dir)

        self.assertEqual(0, exit_code)
        operations = {op["operation"]: op for op in report["fixtures"][0]["operations"]}
        self.assertEqual("read-entry-content-matches",
                         operations["read-entry"]["normalizedOutcome"])
        self.assertEqual(2, operations["read-entry"]["details"]["hashMatches"])

    def test_tampered_duplicate_payload_hash_fails(self):
        case, _ = self.publish_duplicate_names()
        case, path = self.rewrite_case(case)
        case["entries"][1]["contentSha256"] = "0" * 64  # lie about the second payload
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        operations = {op["operation"]: op for op in report["fixtures"][0]["operations"]}
        self.assertEqual("fail", operations["read-entry"]["status"])


class PolicyExtractionTests(TempDirTest):
    def test_policy_fixture_never_extracts_and_records_not_run(self):
        self.publish_duplicate_names()

        report, exit_code = verify(self.dir)

        self.assertEqual(0, exit_code)
        operations = {op["operation"]: op for op in report["fixtures"][0]["operations"]}
        self.assertEqual("not-run", operations["extract"]["normalizedOutcome"])
        self.assertEqual("not-run", operations["extract"]["status"])


class SubprocessDeadlineTests(unittest.TestCase):
    def test_inert_sleeper_timeout_kills_only_the_child(self):
        argv = [sys.executable, "-c", "import time; time.sleep(30)"]

        code, _out, err, timed_out = vf.run_checked(argv, timeout=1)

        self.assertTrue(timed_out)
        self.assertIsNone(code)
        self.assertEqual("timeout", err)
        # Parent survived; a quick child proves the harness still runs subprocesses.
        code2, out2, _err2, timed_out2 = vf.run_checked(
            [sys.executable, "-c", "print('alive')"], timeout=10)
        self.assertFalse(timed_out2)
        self.assertEqual(0, code2)
        self.assertEqual(b"alive\n", out2.replace(b"\r\n", b"\n"))

    def test_missing_command_is_reported_not_raised(self):
        code, _out, err, timed_out = vf.run_checked(
            ["definitely-not-a-command-xyz"], timeout=5)
        self.assertFalse(timed_out)
        self.assertIsNone(code)
        self.assertIn("command not found", err)


class DescriptorTests(unittest.TestCase):
    def test_canonical_descriptor_is_lf_terminated_with_final_newline(self):
        descriptor = vf.canonical_descriptor("1", "valid-empty", 1, 1, 42, "a" * 64)
        self.assertTrue(descriptor.endswith(b"\n"))
        self.assertNotIn(b"\r", descriptor)
        self.assertEqual(b"zipper-archive-test\n1\n1\nvalid-empty\n1\n1\n42\n" + b"a" * 64 + b"\n",
                         descriptor)

    def test_compute_fixture_id_matches_the_frozen_vector(self):
        # Frozen test vector from REQ-210: the 22-byte empty Archive, Seed 42.
        self.assertEqual(
            "atc-4d275f1fe266174e43c71d2cbe42084da23ce42369a17af7b84a9d165b6c489f",
            vf.compute_fixture_id(
                "1", "valid-empty", 1, 2, 42,
                "8739c76e681f900923b900c9df0ef75cf421d39cabb54650c4b9ad19b6a76d85"))


class ReaderReportIdentityTests(TempDirTest):
    def test_verifierReportsHashesForCurrentExpectationFileAndArchive(self):
        case, zip_bytes = self.publish_valid()
        report, exit_code = verify(self.dir)

        fixture = report["fixtures"][0]
        with open(os.path.join(self.dir, case["fixtureId"] + ".json"), "rb") as handle:
            expectation_file_bytes = handle.read()
        self.assertEqual(0, exit_code)
        self.assertEqual(
            hashlib.sha256(expectation_file_bytes).hexdigest(),
            fixture["expectationFileSha256"])
        self.assertEqual(hashlib.sha256(zip_bytes).hexdigest(), fixture["archiveSha256"])


class SchemaLimitsTests(TempDirTest):
    def setUp(self):
        super().setUp()
        self.ajv = vf.AjvValidator(SCHEMA, DEFAULT_AJV)

    def _validate_case(self, case):
        path = os.path.join(self.dir, "test.json")
        with open(path, "w", encoding="utf-8") as handle:
            json.dump(case, handle)
        return self.ajv.validate(path)

    def test_schema_accepts_declared_reader_adapter_checks(self):
        case, _ = self.publish_valid()
        case["adapterChecks"] = [
            {"adapter": "dotnet-reference", "action": "list",
             "expectedOutcome": "list-succeeds"},
            {"adapter": "python-zipfile", "action": "extract",
             "expectedOutcome": "extract-succeeds"},
            {"adapter": "infozip-unzip", "action": "integrity-check",
             "expectedOutcome": "integrity-fails"},
            {"adapter": "7zip", "action": "extract-entries",
             "expectedOutcome": "success", "entryNames": ["a.txt"]},
        ]

        self.assertTrue(self._validate_case(case))

    def test_schema_rejects_undeclared_reader_adapter_checks(self):
        case, _ = self.publish_valid()
        invalid_checks = [
            {"adapter": "unknown-reader", "action": "list",
             "expectedOutcome": "list-succeeds"},
            {"adapter": "infozip-unzip", "action": "extract",
             "expectedOutcome": "extract-succeeds"},
            {"adapter": "dotnet-reference", "action": "list",
             "expectedOutcome": "extract-succeeds"},
            {"adapter": "7zip", "action": "extract-entries",
             "expectedOutcome": "success"},
            {"adapter": "7zip", "action": "extract",
             "expectedOutcome": "success", "entryNames": ["a.txt"]},
        ]

        for check in invalid_checks:
            with self.subTest(check=check):
                case["adapterChecks"] = [check]
                with self.assertRaises(vf.VerificationError) as ctx:
                    self._validate_case(case)
                self.assertEqual("schema", ctx.exception.check)

    def test_schema_rejects_reference_extract_checks_for_non_valid_fixtures(self):
        for classification in ("malformed", "policy-sensitive"):
            for adapter in ("dotnet-reference", "python-zipfile"):
                with self.subTest(classification=classification, adapter=adapter):
                    case, _ = self.publish_valid()
                    case["classification"] = classification
                    case["adapterChecks"] = [
                        {"adapter": adapter, "action": "extract",
                         "expectedOutcome": "extract-succeeds"},
                    ]
                    with self.assertRaises(vf.VerificationError) as ctx:
                        self._validate_case(case)
                    self.assertEqual("schema", ctx.exception.check)

    def test_schema_rejects_physical_size_over_16mib(self):
        case, _ = self.publish_valid()
        case["archive"]["physicalSize"] = 16 * 1024 * 1024 + 1
        with self.assertRaises(vf.VerificationError) as ctx:
            self._validate_case(case)
        self.assertEqual("schema", ctx.exception.check)

    def test_schema_rejects_expanded_budget_over_32mib(self):
        case, _ = self.publish_valid()
        case["limits"]["expandedBytesBudget"] = 32 * 1024 * 1024 + 1
        with self.assertRaises(vf.VerificationError) as ctx:
            self._validate_case(case)
        self.assertEqual("schema", ctx.exception.check)

    def test_schema_rejects_entry_count_over_1000(self):
        case, _ = self.publish_valid()
        case["limits"]["entryCount"] = 1001
        with self.assertRaises(vf.VerificationError) as ctx:
            self._validate_case(case)
        self.assertEqual("schema", ctx.exception.check)

    def test_schema_rejects_json_budget_over_1mib(self):
        case, _ = self.publish_valid()
        case["limits"]["jsonBytesBudget"] = 1024 * 1024 + 1
        with self.assertRaises(vf.VerificationError) as ctx:
            self._validate_case(case)
        self.assertEqual("schema", ctx.exception.check)

    def test_schema_rejects_deadline_over_10s(self):
        case, _ = self.publish_valid()
        case["limits"]["deadlineSeconds"] = 11
        with self.assertRaises(vf.VerificationError) as ctx:
            self._validate_case(case)
        self.assertEqual("schema", ctx.exception.check)

    def test_schema_rejects_missing_compression_methods(self):
        case, _ = self.publish_valid()
        del case["entries"][0]["localHeaderMethod"]
        with self.assertRaises(vf.VerificationError) as ctx:
            self._validate_case(case)
        self.assertEqual("schema", ctx.exception.check)

    def test_schema_rejects_out_of_range_method(self):
        case, _ = self.publish_valid()
        case["entries"][0]["localHeaderMethod"] = 65536
        with self.assertRaises(vf.VerificationError) as ctx:
            self._validate_case(case)
        self.assertEqual("schema", ctx.exception.check)

    def test_schema_rejects_invalid_payload_codec(self):
        case, _ = self.publish_valid()
        case["entries"][0]["payloadCodec"] = "invalid-codec"
        with self.assertRaises(vf.VerificationError) as ctx:
            self._validate_case(case)
        self.assertEqual("schema", ctx.exception.check)

    def test_schema_rejects_directory_with_payload_codec(self):
        case, _ = self.publish_valid()
        case["entries"][0]["kind"] = "directory"
        case["entries"][0]["payloadCodec"] = "stored"
        with self.assertRaises(vf.VerificationError) as ctx:
            self._validate_case(case)
        self.assertEqual("schema", ctx.exception.check)

    def test_verifier_rejects_local_header_method_wire_mismatch(self):
        case, zip_bytes = self.publish_valid()
        case["entries"][0]["localHeaderMethod"] = 8  # wire is 0 (stored)
        with self.assertRaises(vf.VerificationError) as ctx:
            vf.verify_compression_methods(case, zip_bytes)
        self.assertEqual("compression-methods", ctx.exception.check)

    def test_verifier_rejects_central_directory_method_wire_mismatch(self):
        case, zip_bytes = self.publish_valid()
        case["entries"][0]["centralDirectoryMethod"] = 8  # wire is 0 (stored)
        with self.assertRaises(vf.VerificationError) as ctx:
            vf.verify_compression_methods(case, zip_bytes)
        self.assertEqual("compression-methods", ctx.exception.check)

    def test_verifier_rejects_boolean_method_code(self):
        case, zip_bytes = self.publish_valid()
        case["entries"][0]["localHeaderMethod"] = True
        with self.assertRaises(vf.VerificationError) as ctx:
            vf.verify_compression_methods(case, zip_bytes)
        self.assertEqual("compression-methods", ctx.exception.check)

    def test_verifier_rejects_case_contract_violation(self):
        case, zip_bytes = self.publish_valid()
        case["caseKey"] = "method-local-central-mismatch"
        # valid-stored has local 0, central 0, so contract for method-local-central-mismatch fails
        with self.assertRaises(vf.VerificationError) as ctx:
            vf.verify_compression_methods(case, zip_bytes)
        self.assertEqual("compression-methods", ctx.exception.check)


class AdapterCheckValidationTests(TempDirTest):
    def test_verifier_AcceptsDeclaredReaderAdapterProfileOutcomes(self):
        case, _ = self.publish_valid()
        case["adapterChecks"] = [
            {"adapter": "dotnet-reference", "action": "list",
             "expectedOutcome": "list-succeeds"},
            {"adapter": "python-zipfile", "action": "read-entry",
             "expectedOutcome": "read-entry-content-matches"},
            {"adapter": "infozip-unzip", "action": "integrity-check",
             "expectedOutcome": "integrity-passes"},
            {"adapter": "7zip", "action": "extract",
             "expectedOutcome": "success"},
        ]

        vf.validate_adapter_checks(case)

    def test_verifier_RejectsUndeclaredAdapterCheckOutcome(self):
        case, _ = self.publish_valid()
        case["adapterChecks"] = [
            {"adapter": "7zip", "action": "extract", "expectedOutcome": "failure"},
        ]
        sidecar = os.path.join(self.dir, case["fixtureId"] + ".json")
        self.persist(sidecar, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        self.assertEqual("fail", report["fixtures"][0]["status"])
        self.assertEqual("schema", report["fixtures"][0]["failure"]["check"])

    def test_verifier_RejectsReferenceExtractChecksForNonValidFixtures(self):
        for classification in ("malformed", "policy-sensitive"):
            for adapter in ("dotnet-reference", "python-zipfile"):
                with self.subTest(classification=classification, adapter=adapter):
                    case, _ = self.publish_valid()
                    case["classification"] = classification
                    case["adapterChecks"] = [
                        {"adapter": adapter, "action": "extract",
                         "expectedOutcome": "extract-succeeds"},
                    ]

                    with self.assertRaisesRegex(
                        vf.VerificationError,
                        "extract Adapter Check requires a valid fixture",
                    ):
                        vf.validate_adapter_checks(case)


class InvariantEnforcementTests(TempDirTest):
    """REQ-212 invariant and failure-stage enforcement (ticket #1025): declared
    invariants are asserted against observed evidence, never decorative
    'checked' labels, and an accepted failure must land inside the declared
    allowed failure stages."""

    def test_list_count_disagreement_fails_through_invariant(self):
        """A reader whose listed count disagrees with the declared count must
        fail even when list-fails is an allowed outcome: the listed-count
        invariant is violated by the observed evidence."""
        zip_bytes = make_zip([("a.txt", b"first"), ("b.txt", b"second")])
        expectations = [
            {"operation": "list", "profile": "strict",
             "allowedOutcomes": ["list-succeeds", "list-fails"],
             "invariants": ["listed-count == entry-count"],
             "failureStages": ["open", "list"]},
            *VALID_EXPECTATIONS[1:],
        ]
        # Self-consistent metadata that wrongly declares a single entry: the
        # reader lists two, so the invariant evidence contradicts the claim.
        case = case_for("count-lie", "valid", zip_bytes,
                        [entry_record(0, "a.txt", b"first")], [], expectations)
        write_pair(self.dir, case, zip_bytes)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("invariant", failure["check"])
        self.assertIn("listed-count == entry-count", failure["message"])

    def test_unknown_invariant_token_fails_verification(self):
        """An invariant the verifier cannot evaluate fails closed (REQ-212:
        unsupported is never a pass); the vocabulary grows only deliberately."""
        case, _ = self.publish_valid()
        case, path = self.rewrite_case(case)
        case["expectations"][0]["invariants"] = ["mystery-invariant"]
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("unverified-invariant", failure["check"])
        self.assertIn("mystery-invariant", failure["message"])

    def test_wrong_failure_stage_fails_verification(self):
        """A failure observed at a stage outside the declared allowed stages
        fails with the expectation quoted (observed stage is normalized:
        the verifier's 'per-entry' is the declared 'read-entry')."""
        case, _ = self.publish_crc_corrupt()
        case, path = self.rewrite_case(case)
        self.replace_expectation(
            case, "read-entry",
            {"operation": "read-entry", "profile": "strict",
             "allowedOutcomes": ["read-entry-fails"], "invariants": [],
             "failureStages": ["open"]})
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("failure-stage", failure["check"])
        self.assertIn("read-entry[strict]", failure["message"])

    def test_allowed_failure_stage_with_normalized_stage_passes(self):
        """Positive control: the same per-entry failure is accepted when the
        declared stages name the read-entry stage, proving the stage
        normalization does not create false positives."""
        case, _ = self.publish_crc_corrupt()
        case, path = self.rewrite_case(case)
        self.replace_expectation(
            case, "read-entry",
            {"operation": "read-entry", "profile": "strict",
             "allowedOutcomes": ["read-entry-fails"], "invariants": [],
             "failureStages": ["open", "read-entry"]})
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(0, exit_code)
        operations = {op["operation"]: op for op in report["fixtures"][0]["operations"]}
        self.assertEqual("pass", operations["read-entry"]["status"])
        self.assertEqual("per-entry", operations["read-entry"]["failureStage"])

    def test_listed_count_without_evidence_fails_closed(self):
        """A listed-count invariant on an operation that records no list
        evidence can never be satisfied: it fails rather than passing silently,
        the same fail-closed rule that rejects unknown invariant tokens."""
        case, _ = self.publish_valid()
        case, path = self.rewrite_case(case)
        self.replace_expectation(
            case, "read-entry",
            {"operation": "read-entry", "profile": "strict",
             "allowedOutcomes": ["read-entry-content-matches"],
             "invariants": ["listed-count == entry-count"]})
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("invariant", failure["check"])
        self.assertIn("listed-count == entry-count", failure["message"])

    def test_numeric_listed_count_predicate_passes(self):
        """The numeric listed-count form ('== N') asserts the exact observed
        count; a matching archive passes with the invariant recorded."""
        zip_bytes = make_zip([("a.txt", b"first"), ("b.txt", b"second")])
        expectations = [
            {"operation": "list", "profile": "strict",
             "allowedOutcomes": ["list-succeeds", "list-fails"],
             "invariants": ["listed-count == 2"],
             "failureStages": ["open", "list"]},
            *VALID_EXPECTATIONS[1:],
        ]
        case = case_for("count-ok", "valid", zip_bytes,
                        [entry_record(0, "a.txt", b"first"),
                         entry_record(1, "b.txt", b"second")], [], expectations)
        write_pair(self.dir, case, zip_bytes)

        report, exit_code = verify(self.dir)

        self.assertEqual(0, exit_code)
        operations = {op["operation"]: op for op in report["fixtures"][0]["operations"]}
        self.assertEqual("pass", operations["list"]["status"])
        self.assertEqual(["listed-count == 2"],
                         operations["list"]["invariantsChecked"])

    def test_structural_invariant_audit_mismatch_fails(self):
        """A structural token whose audit did not run for this case key cannot
        be satisfied: the claim names an audit that never executed."""
        case, _ = self.publish_valid()
        case, path = self.rewrite_case(case)
        case["expectations"][0]["invariants"].append(
            "two-structurally-plausible-eocd-records")
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("invariant", failure["check"])
        self.assertIn("eocd-ambiguity", failure["message"])

    def test_integrity_rejection_outcome_stage_mismatch_fails(self):
        """A codec/CRC rejection is a staged failure too: it is checked against
        the declared allowed stages and fails when the observed stage is outside
        them (otherwise the wrong-stage defect survives on this outcome class)."""
        case, _ = self.publish_crc_corrupt()
        case, path = self.rewrite_case(case)
        self.replace_expectation(
            case, "integrity-check",
            {"operation": "integrity-check", "profile": "strict",
             "allowedOutcomes": ["crc-mismatch-rejected"], "invariants": [],
             "failureStages": ["open"]})
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("failure-stage", failure["check"])
        self.assertIn("integrity-check[strict]", failure["message"])

    def test_integrity_unsupported_method_rejection_stage_mismatch_fails(self):
        """The published unsupported-method fixture permits a codec rejection;
        narrowing its integrity oracle to that rejection at open must not accept
        the observed per-entry rejection."""
        case, _ = self.publish_unsupported_method()
        published = next(expectation for expectation in case["expectations"]
                         if expectation["operation"] == "integrity-check")
        self.assertIn("unsupported-method-rejected", published["allowedOutcomes"])
        self.assertIn("read-entry", published["failureStages"])
        case, path = self.rewrite_case(case)
        integrity = next(expectation for expectation in case["expectations"]
                         if expectation["operation"] == "integrity-check")
        integrity["allowedOutcomes"] = ["unsupported-method-rejected"]
        integrity["failureStages"] = ["open"]
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("failure-stage", failure["check"])
        self.assertIn("observed failure stage 'per-entry'", failure["message"])
        self.assertIn("integrity-check[strict]", failure["message"])

    def test_integrity_unsupported_method_rejection_without_failure_stages_fails(self):
        case, _ = self.publish_unsupported_method()
        case, path = self.rewrite_case(case)
        integrity = next(expectation for expectation in case["expectations"]
                         if expectation["operation"] == "integrity-check")
        integrity["allowedOutcomes"] = ["unsupported-method-rejected"]
        del integrity["failureStages"]
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("failure-stage", failure["check"])
        self.assertIn("observed failure 'unsupported-method-rejected'", failure["message"])
        self.assertIn("operation 'integrity-check'", failure["message"])
        self.assertIn("integrity-check[strict]", failure["message"])

    def test_staged_outcome_without_own_failure_stages_fails_in_multi_profile_case(self):
        """Stages bind per profile. A multi-profile Expectation File must not let a
        sibling profile's failureStages satisfy the record that actually governs the
        observed outcome, or a stripped stage set on that profile goes unnoticed."""
        case, _ = self.publish_unsupported_method()
        case, path = self.rewrite_case(case)

        governing = {"operation": "integrity-check", "profile": "unsupported-reader",
                     "allowedOutcomes": ["unsupported-method-rejected"],
                     "invariants": ["no-partial-writes"]}
        sibling = {"operation": "integrity-check", "profile": "full-codec",
                   "allowedOutcomes": ["integrity-passes"],
                   "invariants": ["no-partial-writes"],
                   "failureStages": ["open", "read-entry"]}
        case["expectations"] = [
            expectation for expectation in case["expectations"]
            if expectation["operation"] != "integrity-check"
        ] + [governing, sibling]
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("failure-stage", failure["check"])
        self.assertIn("has no declared failure stages", failure["message"])
        self.assertIn("integrity-check[unsupported-reader]", failure["message"])

    def test_multi_profile_case_with_governing_stages_passes(self):
        """The per-profile rule must not reject a well-formed multi-profile file: the
        profile that allows the observed outcome declares a stage set containing it."""
        case, _ = self.publish_unsupported_method()
        case, path = self.rewrite_case(case)

        governing = {"operation": "integrity-check", "profile": "unsupported-reader",
                     "allowedOutcomes": ["unsupported-method-rejected"],
                     "invariants": ["no-partial-writes"],
                     "failureStages": ["open", "read-entry"]}
        sibling = {"operation": "integrity-check", "profile": "full-codec",
                   "allowedOutcomes": ["integrity-passes"],
                   "invariants": ["no-partial-writes"],
                   "failureStages": ["open", "read-entry"]}
        case["expectations"] = [
            expectation for expectation in case["expectations"]
            if expectation["operation"] != "integrity-check"
        ] + [governing, sibling]
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(0, exit_code, report)
        self.assertIsNone(report["fixtures"][0]["failure"])

    def test_unscoped_fixture_shadowed_by_platform_mark_fails(self):
        """An unscoped Expectation File must not be made to verify nothing. Marking
        records platform-inapplicable on this host would report every operation
        'not-run' while the fixture still counted as passed."""
        case, _ = self.publish_unsupported_method()
        case, path = self.rewrite_case(case)
        for expectation in case["expectations"]:
            if expectation["operation"] != "list":
                expectation["platform"] = "windows"
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("expectation", failure["check"])
        self.assertIn("no applicable expectation on this host", failure["message"])
        self.assertIn("could", failure["message"])

    def test_platform_scoped_fixture_is_reported_as_skip(self):
        case, _ = self.publish_valid()
        case, path = self.rewrite_case(case)
        for expectation in case["expectations"]:
            expectation["platform"] = "adls-gen2"
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        fixture = report["fixtures"][0]
        self.assertEqual(0, exit_code)
        self.assertEqual("skipped", fixture["status"])
        self.assertIn("adls-gen2", fixture["skipReason"])
        self.assertTrue(all(operation["status"] == "not-run"
                            for operation in fixture["operations"]))
        self.assertEqual(0, report["summary"]["passed"])
        self.assertEqual(1, report["summary"]["skipped"])
        self.assertEqual(0, report["summary"]["failed"])

    def test_integrity_unsupported_method_rejection_with_empty_failure_stages_fails(self):
        case, _ = self.publish_unsupported_method()
        case, path = self.rewrite_case(case)
        integrity = next(expectation for expectation in case["expectations"]
                         if expectation["operation"] == "integrity-check")
        integrity["allowedOutcomes"] = ["unsupported-method-rejected"]
        integrity["failureStages"] = []
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("failure-stage", failure["check"])
        self.assertIn("observed failure 'unsupported-method-rejected'", failure["message"])
        self.assertIn("operation 'integrity-check'", failure["message"])
        self.assertIn("integrity-check[strict]", failure["message"])

    def test_missing_integrity_expectation_operation_fails(self):
        case, _ = self.publish_unsupported_method()
        case, path = self.rewrite_case(case)
        case["expectations"] = [expectation for expectation in case["expectations"]
                                if expectation["operation"] != "integrity-check"]
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("expectation", failure["check"])
        self.assertIn("missing operation record", failure["message"])
        self.assertIn("integrity-check", failure["message"])

    def test_integrity_unsupported_method_rejection_accepts_raw_and_normalized_stages(self):
        case, _ = self.publish_unsupported_method()

        for declared_stage in ("read-entry", "per-entry"):
            with self.subTest(declared_stage=declared_stage):
                case, path = self.rewrite_case(case)
                integrity = next(expectation for expectation in case["expectations"]
                                 if expectation["operation"] == "integrity-check")
                integrity["allowedOutcomes"] = ["unsupported-method-rejected"]
                integrity["failureStages"] = [declared_stage]
                self.persist(path, case)

                report, exit_code = verify(self.dir)

                self.assertEqual(0, exit_code, report["fixtures"][0].get("failure"))
                operations = {op["operation"]: op
                              for op in report["fixtures"][0]["operations"]}
                self.assertEqual("pass", operations["integrity-check"]["status"])
                self.assertEqual("per-entry", operations["integrity-check"]["failureStage"])

    def test_rejection_outcome_accepts_raw_per_entry_stage(self):
        """Positive control: the schema documents the stage spelling
        'per-entry'; a declaration using it must match, never false-fail with a
        self-contradictory message."""
        case, _ = self.publish_crc_corrupt()
        case, path = self.rewrite_case(case)
        self.replace_expectation(
            case, "integrity-check",
            {"operation": "integrity-check", "profile": "strict",
             "allowedOutcomes": ["crc-mismatch-rejected"], "invariants": [],
             "failureStages": ["per-entry"]})
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(0, exit_code)
        operations = {op["operation"]: op for op in report["fixtures"][0]["operations"]}
        self.assertEqual("pass", operations["integrity-check"]["status"])

    def test_policy_invariant_on_wrong_operation_fails_closed(self):
        """Extract-only containment tokens declared on another operation name
        nothing the verifier observed: they fail closed instead of passing."""
        case, _ = self.publish_valid()
        case, path = self.rewrite_case(case)
        case["expectations"][0]["invariants"] = ["no-silent-overwrite"]
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("invariant", failure["check"])
        self.assertIn("no-silent-overwrite", failure["message"])

    def test_invariants_checked_field_mirrors_declared_set(self):
        """The report contract records the asserted invariant set per operation,
        so consumers can see exactly what was checked."""
        case, _ = self.publish_valid()

        report, exit_code = verify(self.dir)

        self.assertEqual(0, exit_code)
        operations = {op["operation"]: op for op in report["fixtures"][0]["operations"]}
        self.assertEqual(["no-partial-writes"], operations["list"]["invariantsChecked"])
        self.assertEqual(["no-partial-writes"],
                         operations["read-entry"]["invariantsChecked"])

    def test_structural_invariant_accepted_when_audit_ran(self):
        """Positive control: a structural token whose audit did run passes and
        is recorded, proving the token-to-audit mapping asserts rather than only
        fail-closes."""
        case, _ = self.publish_crc_corrupt()  # the mutations audit always runs
        case, path = self.rewrite_case(case)
        case["expectations"][0]["invariants"].append("declared-offsets-are-lies")
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(0, exit_code)
        operations = {op["operation"]: op for op in report["fixtures"][0]["operations"]}
        self.assertIn("declared-offsets-are-lies",
                      operations["list"]["invariantsChecked"])

    def test_structural_mutation_token_without_mutations_fails(self):
        """A mutation-backed structural token on a clean Archive names a
        property the Archive does not have: the claim fails even though the
        mutations audit ran, because there is no mutation evidence."""

        case, _ = self.publish_valid()
        case, path = self.rewrite_case(case)
        case["expectations"][0]["invariants"].append("declared-offsets-are-lies")
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("invariant", failure["check"])
        self.assertIn("declared-offsets-are-lies", failure["message"])
        self.assertIn("no mutation evidence", failure["message"])

    def test_policy_invariant_on_exercised_extract_fails_closed(self):
        """A policy token on an extract that actually ran cannot be proven
        contained on an ordinary host: it fails closed."""
        case, _ = self.publish_valid()
        case, path = self.rewrite_case(case)
        case["expectations"][3]["invariants"] = ["no-silent-overwrite"]
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("invariant", failure["check"])
        self.assertIn("no-silent-overwrite", failure["message"])

    def test_numeric_listed_count_mismatch_fails(self):
        """The numeric listed-count form asserts the exact observed count; a
        mismatched declaration fails the invariant even though list-fails is
        allowed."""
        zip_bytes = make_zip([("a.txt", b"first"), ("b.txt", b"second")])
        expectations = [
            {"operation": "list", "profile": "strict",
             "allowedOutcomes": ["list-succeeds", "list-fails"],
             "invariants": ["listed-count == 3"],
             "failureStages": ["open", "list"]},
            *VALID_EXPECTATIONS[1:],
        ]
        case = case_for("count-lie-numeric", "valid", zip_bytes,
                        [entry_record(0, "a.txt", b"first"),
                         entry_record(1, "b.txt", b"second")], [], expectations)
        write_pair(self.dir, case, zip_bytes)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("invariant", failure["check"])
        self.assertIn("listed-count == 3", failure["message"])

    def test_budget_invariant_vacuous_on_list_passes(self):
        """The budget token rides list expectations too, where no bytes are
        streamed: nothing was allocated, so the claim is vacuously satisfied."""
        case, _ = self.publish_valid()
        case, path = self.rewrite_case(case)
        case["expectations"][0]["invariants"].append(
            "no-allocation-from-declared-sizes")
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(0, exit_code)
        operations = {op["operation"]: op for op in report["fixtures"][0]["operations"]}
        self.assertIn("no-allocation-from-declared-sizes",
                      operations["list"]["invariantsChecked"])

    def test_extract_failure_stage_mismatch_fails(self):
        """extract-fails is a staged outcome too: an accepted extraction
        failure at a prohibited stage fails the fixture."""
        case, _ = self.publish_valid()
        case, path = self.rewrite_case(case)
        case["entries"][0]["contentSha256"] = "0" * 64  # lie -> extract-fails
        self.replace_expectation(
            case, "extract",
            {"operation": "extract", "profile": "strict",
             "allowedOutcomes": ["extract-fails"], "invariants": [],
             "failureStages": ["open"]})
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("failure-stage", failure["check"])
        self.assertIn("extract[strict]", failure["message"])

    def test_extract_with_omitted_content_hash_fails_closed(self):
        """A file entry with no declared content hash cannot be content-verified,
        so extraction must not report 'extract-succeeds' on the strength of the
        bytes merely having been written to disk. The schema makes
        contentSha256 optional, so omitting the key is schema-legal and reaches
        the operation — setting it to null would be rejected by the schema
        first."""
        case, _ = self.publish_valid()
        case, path = self.rewrite_case(case)
        del case["entries"][0]["contentSha256"]
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("expectation-content", failure["check"])
        self.assertIn("contentSha256", failure["message"])

    def test_read_entry_with_omitted_content_hash_fails_closed(self):
        """read-entry must not report 'read-entry-content-matches' when it
        verified nothing: every file entry here omits its declared hash."""
        case, _ = self.publish_valid()
        case, path = self.rewrite_case(case)
        for entry in case["entries"]:
            if entry["kind"] == "file":
                entry.pop("contentSha256", None)
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("expectation-content", failure["check"])
        self.assertIn("contentSha256", failure["message"])

    def test_omitted_content_hash_with_wrong_bytes_is_not_a_pass(self):
        """The relabelling attack: a real Archive file declared as a `directory`
        (legitimately hash-free) with the hash-bearing `file` record moved onto a
        directory member. Entry counts still balance, so nothing else notices, and
        without the Archive-bound check the real content is written to disk and
        reported as `extract-succeeds` with `read-entry` matching nothing."""
        zip_bytes = make_zip([("payload.txt", b"REAL CONTENT BYTES"), ("sub/", b"")])
        real_file = entry_record(0, "payload.txt", b"REAL CONTENT BYTES")
        directory = entry_record(1, "sub", b"")

        real_file["kind"] = "directory"
        real_file.pop("contentSha256", None)
        real_file.pop("payloadCodec", None)  # the schema forbids it on a directory
        directory["kind"] = "file"
        directory["payloadCodec"] = "stored"
        directory["contentSha256"] = hashlib.sha256(b"").hexdigest()
        directory["contentSize"] = 0

        case = case_for("valid-kindswap", "valid", zip_bytes,
                        [real_file, directory], [], VALID_EXPECTATIONS)
        write_pair(self.dir, case, zip_bytes)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("expectation-content", failure["check"])
        self.assertIn("kind 'directory'", failure["message"])

    def test_archive_file_member_with_no_sidecar_record_fails_at_list(self):
        """An Archive file member the sidecar describes nothing about is caught by
        `list`, which owns the reader-count-versus-declared-count comparison. The
        content-binding check deliberately stays out of it so `list` still records
        its own outcome rather than being pre-empted."""
        zip_bytes = make_zip([("a.txt", b"first"), ("b.txt", b"second")])
        # Only ordinal 0 is described; ordinal 1 has no record at all.
        case = case_for("valid-gap", "valid", zip_bytes,
                        [entry_record(0, "a.txt", b"first")],
                        [], VALID_EXPECTATIONS)
        write_pair(self.dir, case, zip_bytes)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        operations = {op["operation"]: op for op in report["fixtures"][0]["operations"]}
        self.assertEqual("list-fails", operations["list"]["normalizedOutcome"])
        self.assertEqual("fail", operations["list"]["status"])

    def test_directory_entry_without_content_hash_still_verifies(self):
        """A directory entry legitimately declares no content hash, so the
        content guards must not reject an Archive that contains one."""
        zip_bytes = make_zip([("a.txt", b"hello archive test"), ("sub/", b"")])
        directory = entry_record(1, "sub", b"")
        directory["kind"] = "directory"
        directory.pop("contentSha256", None)
        directory.pop("payloadCodec", None)
        case = case_for("valid-withdir", "valid", zip_bytes,
                        [entry_record(0, "a.txt", b"hello archive test"), directory],
                        [], VALID_EXPECTATIONS)
        write_pair(self.dir, case, zip_bytes)

        report, exit_code = verify(self.dir)

        self.assertEqual(0, exit_code, report)
        operations = {op["operation"]: op for op in report["fixtures"][0]["operations"]}
        self.assertEqual("extract-succeeds",
                         operations["extract"]["normalizedOutcome"])

    def test_file_entry_with_declared_content_hash_still_passes(self):
        """Control: the ordinary verified pair is unaffected by the guards."""
        self.publish_valid()

        report, exit_code = verify(self.dir)

        self.assertEqual(0, exit_code, report)
        operations = {op["operation"]: op for op in report["fixtures"][0]["operations"]}
        self.assertEqual("extract-succeeds",
                         operations["extract"]["normalizedOutcome"])

    def test_list_failure_stage_mismatch_fails(self):
        """list-fails at the 'list' stage is checked against the declared
        stages: a declaration that only allows 'open' rejects it."""
        zip_bytes = make_zip([("a.txt", b"first"), ("b.txt", b"second")])
        expectations = [
            {"operation": "list", "profile": "strict",
             "allowedOutcomes": ["list-fails"], "invariants": [],
             "failureStages": ["open"]},
            *VALID_EXPECTATIONS[1:],
        ]
        case = case_for("count-lie-stage", "valid", zip_bytes,
                        [entry_record(0, "a.txt", b"first")], [], expectations)
        write_pair(self.dir, case, zip_bytes)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("failure-stage", failure["check"])
        self.assertIn("list[strict]", failure["message"])

    def test_no_files_created_on_nonempty_extract_fails(self):
        """no-files-created can only hold on an empty archive; a non-empty
        extract violates it even though extraction itself succeeded."""
        case, _ = self.publish_valid()
        case, path = self.rewrite_case(case)
        case["expectations"][3]["invariants"] = ["no-files-created"]
        self.persist(path, case)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code)
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("invariant", failure["check"])
        self.assertIn("no-files-created", failure["message"])


class ManifestRecordTests(TempDirTest):
    def test_invalid_digest_syntax_fails_manifest_structure_check(self):
        case, archive = make_manifest_record_zip(digest_field="not-a-sha256-digest")
        write_pair(self.dir, case, archive)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code, report["summary"])
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("manifest-record", failure["check"])
        self.assertIn("must have a SHA-256 digest", failure["message"])

    def test_duplicate_archive_member_fails_manifest_structure_check(self):
        with self.assertWarns(UserWarning):
            case, archive = make_manifest_record_zip(duplicate_notes=True)
        write_pair(self.dir, case, archive)

        report, exit_code = verify(self.dir)

        self.assertEqual(1, exit_code, report["summary"])
        failure = report["fixtures"][0]["failure"]
        self.assertEqual("manifest-record", failure["check"])
        self.assertIn("duplicate member name", failure["message"])

    def test_digest_size_and_membership_errors_are_verified_without_extraction(self):
        case, archive = make_manifest_record_zip()
        write_pair(self.dir, case, archive)

        report, exit_code = verify(self.dir)

        self.assertEqual(0, exit_code, report)
        operations = {op["operation"]: op for op in report["fixtures"][0]["operations"]}
        self.assertEqual("not-run", operations["extract"]["normalizedOutcome"])

    def test_fixing_any_manifest_error_invalidates_the_fixture(self):
        for field in ("digest_matches", "size_matches", "list_all"):
            with self.subTest(field=field), tempfile.TemporaryDirectory() as directory:
                case, archive = make_manifest_record_zip(**{field: True})
                write_pair(directory, case, archive)

                report, exit_code = verify(directory)

                self.assertEqual(1, exit_code, report)
                self.assertEqual("manifest-record", report["fixtures"][0]["failure"]["check"])


class ProducerCompatibilityControlTests(TempDirTest):
    @staticmethod
    def _build_max_eocd_comment_zip():
        payload = b"".join(
            hashlib.sha256(
                b"valid-descriptor-signature\n42\nd.txt\n" + i.to_bytes(4, "little")
            ).digest()
            for i in range(4)
        )[:100]
        buf = io.BytesIO()
        with zipfile.ZipFile(buf, "w", zipfile.ZIP_STORED) as zf:
            info = zipfile.ZipInfo("d.txt", date_time=(2024, 1, 1, 0, 0, 0))
            info.create_system = 3
            info.external_attr = 0o600 << 16
            zf.writestr(info, payload)
            zf.comment = b"X" * 65535
        return buf.getvalue(), payload

    @staticmethod
    def _build_directory_attributes_zip(dos_host=0, dos_attr=0x10, unix_host=3, unix_attr=0x41ED0000):
        buf = io.BytesIO()
        with zipfile.ZipFile(buf, "w", zipfile.ZIP_STORED) as zf:
            for name, host, attr in (("dos-dir", dos_host, dos_attr), ("unix-dir", unix_host, unix_attr)):
                info = zipfile.ZipInfo(name, date_time=(2024, 1, 1, 0, 0, 0))
                info.create_system = host
                info.external_attr = attr
                zf.writestr(info, b"")
        return buf.getvalue()

    @staticmethod
    def _build_extra_field_zip():
        base = make_zip([("a.txt", b"hello"), ("b.bin", b"world")])
        extra = b"\x99\x99\x04\x00\xaa\xbb\xcc\xdd"
        local_name_len = struct.unpack_from("<H", base, 26)[0]
        insert_at = 30 + local_name_len
        patched = bytearray(base[:insert_at] + extra + base[insert_at:])
        struct.pack_into("<H", patched, 28, len(extra))
        eocd = len(patched) - 22
        cd_offset = struct.unpack_from("<I", patched, eocd + 16)[0] + len(extra)
        struct.pack_into("<I", patched, eocd + 16, cd_offset)
        first_cd_name_len, first_cd_extra_len, first_cd_comm_len = struct.unpack_from("<HHH", patched, cd_offset + 28)
        second_cd = cd_offset + 46 + first_cd_name_len + first_cd_extra_len + first_cd_comm_len
        second_local_offset = struct.unpack_from("<I", patched, second_cd + 42)[0] + len(extra)
        struct.pack_into("<I", patched, second_cd + 42, second_local_offset)
        return bytes(patched), b"hello", b"world"

    @staticmethod
    def _build_descriptor_zip(signed=True):
        import binascii
        content = b"descriptor payload"
        crc = binascii.crc32(content) & 0xFFFFFFFF
        name = b"d.txt"
        local = struct.pack(
            "<IHHHHHIIIHH",
            0x04034B50, 20, 0x0808, 0, 0, 0x5421, 0, 0, 0, len(name), 0,
        ) + name + content
        if signed:
            descriptor = struct.pack("<IIII", 0x08074B50, crc, len(content), len(content))
        else:
            descriptor = struct.pack("<III", crc, len(content), len(content))
        cd_offset = len(local) + len(descriptor)
        central = struct.pack(
            "<IHHHHHHIIIHHHHHII",
            0x02014B50, 0x0314, 20, 0x0808, 0, 0, 0x5421, crc, len(content), len(content),
            len(name), 0, 0, 0, 0, 0, 0,
        ) + name
        eocd = struct.pack("<IHHHHIIH", 0x06054B50, 0, 0, 1, 1, len(central), cd_offset, 0)
        return local + descriptor + central + eocd, content

    def _write_case(self, case_key, zip_bytes, entries, expanded_budget=None):
        for existing in os.listdir(self.dir):
            os.remove(os.path.join(self.dir, existing))
        case = case_for(case_key, "valid", zip_bytes, entries, [], VALID_EXPECTATIONS)
        if expanded_budget is not None:
            case["limits"]["expandedBytesBudget"] = expanded_budget
        write_pair(self.dir, case, zip_bytes)

    def _assert_passes(self, case_key, zip_bytes, entries, expanded_budget=None):
        self._write_case(case_key, zip_bytes, entries, expanded_budget)
        report, exit_code = verify(self.dir)
        self.assertEqual(0, exit_code, report)
        checks = {c["check"] for c in report["fixtures"][0]["structureChecks"]}
        self.assertIn("producer-compatibility", checks)

    def _assert_fails(self, case_key, zip_bytes, entries, expanded_budget=None):
        self._write_case(case_key, zip_bytes, entries, expanded_budget)
        report, exit_code = verify(self.dir)
        self.assertEqual(1, exit_code)
        self.assertEqual("producer-compatibility", report["fixtures"][0]["failure"]["check"])

    def test_valid_max_eocd_comment_passes_and_rejects_wire_drift(self):
        zip_bytes, payload = self._build_max_eocd_comment_zip()
        entries = [entry_record(0, "d.txt", payload)]
        self._assert_passes("valid-max-eocd-comment", zip_bytes, entries)

        # Truncate comment to 65534 bytes
        short_zip = bytearray(zip_bytes[:-1])
        struct.pack_into("<H", short_zip, len(short_zip) - 22 - 65534 + 20, 65534)
        # Non-'X' comment byte at same 65,535 length
        bad_char_zip = bytearray(zip_bytes)
        bad_char_zip[-1] = ord("Y")
        # Corrupt local header CRC while keeping payload valid
        bad_local_crc = bytearray(zip_bytes)
        struct.pack_into("<I", bad_local_crc, 14, 0)

        for label, mutated in (
            ("short_comment", bytes(short_zip)),
            ("non_x_comment", bytes(bad_char_zip)),
            ("zero_local_crc", bytes(bad_local_crc)),
        ):
            with self.subTest(label=label):
                self._assert_fails("valid-max-eocd-comment", mutated, entries)

    def test_valid_directory_attributes_passes_and_rejects_wrong_host_attr_or_kind(self):
        zip_bytes = self._build_directory_attributes_zip()
        entries = [entry_record(0, "dos-dir", b""), entry_record(1, "unix-dir", b"")]
        self._assert_passes("valid-directory-attributes", zip_bytes, entries, expanded_budget=0)
        self._assert_passes("valid-directory-attributes", zip_bytes, entries[::-1], expanded_budget=0)

        dir_entry = {k: v for k, v in entries[0].items() if k != "payloadCodec"} | {"kind": "directory"}
        bad_local_crc = bytearray(zip_bytes)
        struct.pack_into("<I", bad_local_crc, 14, 1)
        bad_disk_start = bytearray(zip_bytes)
        central_offset = struct.unpack_from("<I", zip_bytes, len(zip_bytes) - 6)[0]
        struct.pack_into("<H", bad_disk_start, central_offset + 34, 1)
        for label, mutated_zip, mutated_entries in (
            ("dos_host", self._build_directory_attributes_zip(dos_host=3), entries),
            ("dos_attr", self._build_directory_attributes_zip(dos_attr=0), entries),
            ("unix_host", self._build_directory_attributes_zip(unix_host=0), entries),
            ("unix_attr", self._build_directory_attributes_zip(unix_attr=0), entries),
            ("local_crc", bytes(bad_local_crc), entries),
            ("disk_start", bytes(bad_disk_start), entries),
            ("sidecar_kind", zip_bytes, [dir_entry, entries[1]]),
            ("swapped_ordinals", zip_bytes, [entries[0] | {"ordinal": 1}, entries[1] | {"ordinal": 0}]),
            ("missing_ordinal", zip_bytes, [entries[0], entries[1] | {"ordinal": 2}]),
        ):
            with self.subTest(label=label):
                self._assert_fails("valid-directory-attributes", mutated_zip, mutated_entries, expanded_budget=0)

    def test_valid_extra_field_passes_and_rejects_missing_or_central_extra(self):
        zip_bytes, a_data, b_data = self._build_extra_field_zip()
        entries = [entry_record(0, "a.txt", a_data), entry_record(1, "b.bin", b_data)]
        self._assert_passes("valid-extra-field", zip_bytes, entries)
        self._assert_passes("valid-extra-field", zip_bytes, entries[::-1])
        self._assert_fails("valid-extra-field", zip_bytes, [entries[0], entries[1] | {"ordinal": 2}])

        plain_zip = make_zip([("a.txt", a_data), ("b.bin", b_data)])
        self._assert_fails("valid-extra-field", plain_zip, entries)

        extra = b"\x99\x99\x04\x00\xaa\xbb\xcc\xdd"
        eocd = len(zip_bytes) - 22
        cd_size, central = struct.unpack_from("<II", zip_bytes, eocd + 12)
        for ordinal in range(len(entries)):
            with self.subTest(central_entry_ordinal=ordinal):
                name_len = struct.unpack_from("<H", zip_bytes, central + 28)[0]
                central_end = central + 46 + name_len
                mutated = bytearray(zip_bytes)
                mutated[central_end:central_end] = extra
                struct.pack_into("<H", mutated, central + 30, len(extra))
                struct.pack_into("<I", mutated, eocd + len(extra) + 12, cd_size + len(extra))
                with zipfile.ZipFile(io.BytesIO(mutated)) as archive:
                    self.assertEqual([a_data, b_data], [archive.read(name) for name in ("a.txt", "b.bin")])
                self._assert_fails("valid-extra-field", bytes(mutated), entries)
                central = central_end

        for offset in (14, 18, 22):
            with self.subTest(local_header_offset=offset):
                mutated = bytearray(zip_bytes)
                mutated[offset] ^= 1
                self._assert_fails("valid-extra-field", bytes(mutated), entries)

        # Inflated EOCD total_entries must fail fast without allocating unbounded entry tables
        fake_eocd = struct.pack("<IHHHHIIH", 0x06054B50, 0, 0, 65535, 65535, 0, 0, 0)
        with self.assertRaises(vf.VerificationError):
            vf._parse_length_anchored_entries("producer-compatibility", fake_eocd, 0, 2)

    def test_producer_controls_reject_wrong_sidecar_raw_names(self):
        comment, payload = self._build_max_eocd_comment_zip()
        extra, a_data, b_data = self._build_extra_field_zip()
        for case_key, zip_bytes, entries in (
            ("valid-max-eocd-comment", comment, [entry_record(0, "d.txt", payload)]),
            ("valid-directory-attributes", self._build_directory_attributes_zip(),
             [entry_record(0, "dos-dir", b""), entry_record(1, "unix-dir", b"")]),
            ("valid-extra-field", extra, [entry_record(0, "a.txt", a_data), entry_record(1, "b.bin", b_data)]),
        ):
            for key in ("localNameRaw", "centralNameRaw"):
                with self.subTest(case_key=case_key, key=key):
                    changed = [*entries[:-1], entries[-1] | {key: b"other.txt".hex()}]
                    self._assert_fails(case_key, zip_bytes, changed)

    def test_descriptor_free_controls_reject_bit_three(self):
        extra, a_data, b_data = self._build_extra_field_zip()
        for case_key, zip_bytes, entries in (
            ("valid-directory-attributes", self._build_directory_attributes_zip(),
             [entry_record(0, "dos-dir", b""), entry_record(1, "unix-dir", b"")]),
            ("valid-extra-field", extra, [entry_record(0, "a.txt", a_data), entry_record(1, "b.bin", b_data)]),
        ):
            cd_offset = struct.unpack_from("<I", zip_bytes, len(zip_bytes) - 6)[0]
            for offsets in ((6,), (cd_offset + 8,), (6, cd_offset + 8)):
                with self.subTest(case_key=case_key, offsets=offsets):
                    changed = bytearray(zip_bytes)
                    for offset in offsets:
                        changed[offset] |= 8
                    self._assert_fails(case_key, bytes(changed), entries)

    def test_valid_descriptor_forms_pass_and_reject_mismatched_signature_or_local_crc(self):
        for case_key, signed in (("valid-descriptor-signature", True), ("valid-descriptor-no-signature", False)):
            with self.subTest(case_key=case_key):
                zip_bytes, content = self._build_descriptor_zip(signed=signed)
                entries = [entry_record(0, "d.txt", content)]
                self._assert_passes(case_key, zip_bytes, entries)

                wrong_zip, _ = self._build_descriptor_zip(signed=not signed)
                bad_local_crc = bytearray(zip_bytes)
                struct.pack_into("<I", bad_local_crc, 14, 1)
                self._assert_fails(case_key, wrong_zip, entries)
                self._assert_fails(case_key, bytes(bad_local_crc), entries)
                # Leave the sole payload and central directory intact; corrupt only
                # one size in the descriptor immediately before the directory.
                cd_offset = struct.unpack_from("<I", zip_bytes, len(zip_bytes) - 6)[0]
                for size_field in (cd_offset - 8, cd_offset - 4):
                    with self.subTest(size_field=size_field):
                        bad_descriptor = bytearray(zip_bytes)
                        struct.pack_into("<I", bad_descriptor, size_field, len(content) + 1)
                        self._assert_fails(case_key, bytes(bad_descriptor), entries)
                for key, wrong_name in (
                    ("readableName", "other.txt"),
                    ("localNameRaw", "6f746865722e747874"),
                    ("centralNameRaw", "6f746865722e747874"),
                ):
                    with self.subTest(sidecar_field=key):
                        self._assert_fails(case_key, zip_bytes, [{**entries[0], key: wrong_name}])


class Issue1553DifferentialTests(unittest.TestCase):
    """Positive and tamper checks for #1553 streaming/CD differential and Zip64 locator forgery audits."""

    @staticmethod
    def _build_shadow_archive(shadow_name, shadow_payload, declared_crc, declared_size):
        base = make_zip([("a.txt", b"authentic-cd-payload-bytes")])
        shadow_lfh = struct.pack(
            "<IHHHHHIIIHH",
            0x04034B50, 20, 0, 0, 0, 0x5821,
            declared_crc, declared_size, declared_size, len(shadow_name), 0,
        ) + shadow_name + shadow_payload
        shift = len(shadow_lfh)
        buf = bytearray(shadow_lfh + base)
        eocd = len(buf) - 22
        cd_offset = struct.unpack_from("<I", buf, eocd + 16)[0]
        new_cd_offset = cd_offset + shift
        struct.pack_into("<I", buf, eocd + 16, new_cd_offset)
        rel = struct.unpack_from("<I", buf, new_cd_offset + 42)[0]
        struct.pack_into("<I", buf, new_cd_offset + 42, rel + shift)
        return bytes(buf), sha256_hex(b"authentic-cd-payload-bytes")

    def test_streaming_lfh_cd_payload_split_passes_and_rejects_same_payload(self):
        import binascii

        shadow_payload = b"shadow-lfh-payload-bytes"
        archive, cd_sha = self._build_shadow_archive(
            b"a.txt", shadow_payload, binascii.crc32(shadow_payload) & 0xFFFFFFFF, len(shadow_payload))
        case = {"caseKey": "streaming-lfh-cd-payload-split", "entries": [{"contentSha256": cd_sha}]}
        detail = vf.verify_streaming_lfh_cd_payload_split(case, archive)
        self.assertIn("shadow-sha256=", detail)

        # Tamper: claim CD contentSha256 equals shadow payload hash.
        bad_case = {"caseKey": "streaming-lfh-cd-payload-split", "entries": [{"contentSha256": sha256_hex(shadow_payload)}]}
        with self.assertRaises(vf.VerificationError):
            vf.verify_streaming_lfh_cd_payload_split(bad_case, archive)

    def test_streaming_lfh_cd_corrupt_local_shadow_passes_and_rejects_valid_crc(self):
        import binascii

        fragment = b"atc-corrupt-lfh!"
        bad_crc = (binascii.crc32(fragment) & 0xFFFFFFFF) ^ 0xFFFFFFFF
        archive, _ = self._build_shadow_archive(b"a.txt", fragment, bad_crc, 64)
        detail = vf.verify_streaming_lfh_cd_corrupt_local_shadow({"caseKey": "streaming-lfh-cd-corrupt-local-shadow"}, archive)
        self.assertIn("declared-size=64", detail)

        # Tamper: shadow declares exact actual size (no truncation).
        non_truncated, _ = self._build_shadow_archive(b"a.txt", fragment, bad_crc, len(fragment))
        with self.assertRaises(vf.VerificationError):
            vf.verify_streaming_lfh_cd_corrupt_local_shadow({"caseKey": "streaming-lfh-cd-corrupt-local-shadow"}, non_truncated)

    def test_zip64_locator_offset_forgery_passes_and_rejects_unforged_offset(self):
        zip64_eocd = struct.pack("<IQHHIIQQQQ", 0x06064B50, 44, 45, 45, 0, 0, 1, 1, 0, 0)
        actual_offset = 10
        prefix = b"\x00" * actual_offset
        forged_locator = struct.pack("<IIQI", 0x07064B50, 0, actual_offset + 16, 1)
        eocd = struct.pack("<IHHHHIIH", 0x06054B50, 0, 0, 0xFFFF, 0xFFFF, 0xFFFFFFFF, 0xFFFFFFFF, 0)
        archive = prefix + zip64_eocd + forged_locator + eocd
        detail = vf.verify_zip64_locator_offset_forgery({"caseKey": "zip64-locator-offset-forgery"}, archive)
        self.assertIn("forged-offset=%d" % (actual_offset + 16), detail)

        # Tamper: restore authentic Zip64 EOCD offset in locator.
        honest_locator = struct.pack("<IIQI", 0x07064B50, 0, actual_offset, 1)
        with self.assertRaises(vf.VerificationError):
            vf.verify_zip64_locator_offset_forgery(
                {"caseKey": "zip64-locator-offset-forgery"},
                prefix + zip64_eocd + honest_locator + eocd)

    def test_lfh_data_descriptor_signature_spoof_passes_and_rejects_missing_spoof(self):
        import binascii

        prefix = b"atc-prefix-bytes-0123456789"
        suffix = b"atc-suffix-bytes-0123456789"
        spoof = struct.pack("<IIII", 0x08074B50, binascii.crc32(prefix) & 0xFFFFFFFF, len(prefix), len(prefix))
        payload = prefix + spoof + suffix
        name = b"d.txt"
        lfh = struct.pack("<IHHHHHIIIHH", 0x04034B50, 20, 0x0008, 0, 0, 0x5821, 0, 0, 0, len(name), 0) + name
        real_dd = struct.pack("<IIII", 0x08074B50, binascii.crc32(payload) & 0xFFFFFFFF, len(payload), len(payload))
        archive = lfh + payload + real_dd
        case = {"caseKey": "lfh-data-descriptor-signature-spoof", "entries": [{"contentSize": len(payload)}]}
        detail = vf.verify_lfh_data_descriptor_signature_spoof(case, archive)
        self.assertIn("prefix-len=%d" % len(prefix), detail)

        # Tamper: corrupt spoofed descriptor CRC inside payload.
        bad_spoof = struct.pack("<IIII", 0x08074B50, (binascii.crc32(prefix) & 0xFFFFFFFF) ^ 1, len(prefix), len(prefix))
        bad_payload = prefix + bad_spoof + suffix
        bad_dd = struct.pack("<IIII", 0x08074B50, binascii.crc32(bad_payload) & 0xFFFFFFFF, len(bad_payload), len(bad_payload))
        with self.assertRaises(vf.VerificationError):
            vf.verify_lfh_data_descriptor_signature_spoof(case, lfh + bad_payload + bad_dd)


class NestedFanoutDepthThreeTests(unittest.TestCase):
    def test_nested_fanout_depth_three_walks_four_by_four_by_four(self):
        leaf = b"A" * 16
        layer3 = make_zip([("leaf-%d.bin" % index, leaf) for index in range(4)])
        layer2 = make_zip([("layer3-%d.zip" % index, layer3) for index in range(4)])
        outer = make_zip([("layer2-%d.zip" % index, layer2) for index in range(4)])
        detail = vf.verify_nested_fanout_depth_three(
            {"caseKey": "nested-archives-fanout-depth-three"}, outer)
        self.assertIn("leaves=64", detail)

        three = make_zip([("layer2-%d.zip" % index, layer2) for index in range(3)])
        with self.assertRaises(vf.VerificationError) as raised:
            vf.verify_nested_fanout_depth_three(
                {"caseKey": "nested-archives-fanout-depth-three"}, three)
        self.assertIn("layer-2", str(raised.exception))

    def test_nested_fanout_depth_three_caps_nested_inflate(self):
        leaf = b"A" * 16
        layer3 = make_zip([("leaf-%d.bin" % index, leaf) for index in range(4)])
        layer2 = make_zip([("layer3-%d.zip" % index, layer3) for index in range(4)])
        outer = make_zip([("layer2-%d.zip" % index, layer2) for index in range(4)])
        with self.assertRaises(vf.VerificationError) as raised:
            vf.verify_nested_fanout_depth_three(
                {"caseKey": "nested-archives-fanout-depth-three"},
                outer,
                expanded_budget=10)
        self.assertIn("budget", str(raised.exception))


class ExtraFieldOverlapBzip2Tests(unittest.TestCase):
    def _quoted_archive(self, names, payload):
        import binascii
        import bz2
        compressed = bz2.compress(payload)
        name_bytes = [name.encode("utf-8") for name in names]
        count = len(names)
        extra_lens = [0] * count
        lfh_lens = [0] * count
        extra_lens[-1] = 0
        lfh_lens[-1] = 30 + len(name_bytes[-1])
        for index in range(count - 2, -1, -1):
            extra_lens[index] = 4 + lfh_lens[index + 1]
            lfh_lens[index] = 30 + len(name_bytes[index]) + extra_lens[index]
        offsets = [0] * count
        for index in range(1, count):
            offsets[index] = offsets[index - 1] + 30 + len(name_bytes[index - 1]) + 4
        payload_off = offsets[-1] + lfh_lens[-1]
        cd_size = sum(46 + len(name) for name in name_bytes)
        cd_off = payload_off + len(compressed)
        buf = bytearray(cd_off + cd_size + 22)
        crc = binascii.crc32(payload) & 0xFFFFFFFF
        for index, name in enumerate(name_bytes):
            offset = offsets[index]
            struct.pack_into("<IHHHHHIIIHH", buf, offset, 0x04034B50, 46, 0, 12, 0, 0x5821,
                             crc, len(compressed), len(payload), len(name), extra_lens[index])
            buf[offset + 30:offset + 30 + len(name)] = name
            if extra_lens[index]:
                struct.pack_into("<HH", buf, offset + 30 + len(name), 0xFFFF, extra_lens[index] - 4)
        buf[payload_off:payload_off + len(compressed)] = compressed
        cursor = cd_off
        for index, name in enumerate(name_bytes):
            struct.pack_into("<IHHHHHHIIIHHHHHII", buf, cursor, 0x02014B50, 46, 46, 0, 12, 0, 0x5821,
                             crc, len(compressed), len(payload), len(name), 0, 0, 0, 0, 0, offsets[index])
            buf[cursor + 46:cursor + 46 + len(name)] = name
            cursor += 46 + len(name)
        struct.pack_into("<IHHHHIIH", buf, cd_off + cd_size, 0x06054B50, 0, 0, count, count,
                         cd_size, cd_off, 0)
        return bytes(buf)

    def test_extra_field_overlap_bzip2_shares_one_data_offset(self):
        payload = b"A" * 16
        archive = self._quoted_archive(["overlap-00.bin", "overlap-01.bin"], payload)
        case = {
            "caseKey": "zip-bomb-extra-field-overlap-bzip2",
            "entries": [{"contentSize": 16}, {"contentSize": 16}],
            "limits": {"expandedBytesBudget": vf.MAX_EXPANDED_BYTES_BUDGET},
        }
        detail = vf.verify_extra_field_overlap_bzip2(case, archive)
        self.assertIn("entries=2", detail)
        self.assertIn("method=12", detail)

        with self.assertRaises(vf.VerificationError) as raised:
            vf.verify_extra_field_overlap_bzip2(case, archive[:22])
        self.assertIn("EOCD", str(raised.exception))

    def test_extra_field_overlap_bzip2_rejects_unquoted_extra_id(self):
        payload = b"A" * 16
        names = ["overlap-00.bin", "overlap-01.bin"]
        archive = bytearray(self._quoted_archive(names, payload))
        extra_id_offset = 30 + len(names[0].encode("utf-8"))
        struct.pack_into("<H", archive, extra_id_offset, 0x0001)
        case = {
            "caseKey": "zip-bomb-extra-field-overlap-bzip2",
            "entries": [{"contentSize": 16}, {"contentSize": 16}],
            "limits": {"expandedBytesBudget": vf.MAX_EXPANDED_BYTES_BUDGET},
        }
        with self.assertRaises(vf.VerificationError) as raised:
            vf.verify_extra_field_overlap_bzip2(case, bytes(archive))
        self.assertIn("quoted extra-field header", str(raised.exception))


class QuotedOverlapDeflateTests(unittest.TestCase):
    def _quoted_deflate_archive(self, names, kernel):
        import binascii
        name_bytes = [name.encode("utf-8") for name in names]
        count = len(names)
        lfh_lens = [30 + len(name) for name in name_bytes]
        offsets = [0] * count
        for index in range(1, count):
            offsets[index] = offsets[index - 1] + lfh_lens[index - 1] + 5
        kernel_stream = struct.pack("<BHH", 1, len(kernel), len(kernel) ^ 0xFFFF) + kernel
        kernel_off = offsets[-1] + lfh_lens[-1]
        data_end = kernel_off + len(kernel_stream)
        uncomp = [0] * count
        uncomp[-1] = len(kernel)
        for index in range(count - 2, -1, -1):
            uncomp[index] = lfh_lens[index + 1] + uncomp[index + 1]
        cd_size = sum(46 + len(name) for name in name_bytes)
        cd_off = data_end
        buf = bytearray(cd_off + cd_size + 22)
        contents = [None] * count
        contents[-1] = kernel
        crc_last = binascii.crc32(kernel) & 0xFFFFFFFF
        struct.pack_into("<IHHHHHIIIHH", buf, offsets[-1], 0x04034B50, 20, 0, 8, 0, 0x5821,
                         crc_last, data_end - kernel_off, uncomp[-1], len(name_bytes[-1]), 0)
        buf[offsets[-1] + 30:offsets[-1] + 30 + len(name_bytes[-1])] = name_bytes[-1]
        for index in range(count - 2, -1, -1):
            quoted = bytes(buf[offsets[index + 1]:offsets[index + 1] + lfh_lens[index + 1]])
            contents[index] = quoted + contents[index + 1]
            crc = binascii.crc32(contents[index]) & 0xFFFFFFFF
            data_off = offsets[index] + lfh_lens[index]
            struct.pack_into("<IHHHHHIIIHH", buf, offsets[index], 0x04034B50, 20, 0, 8, 0, 0x5821,
                             crc, data_end - data_off, uncomp[index], len(name_bytes[index]), 0)
            buf[offsets[index] + 30:offsets[index] + 30 + len(name_bytes[index])] = name_bytes[index]
            struct.pack_into("<BHH", buf, data_off, 0, lfh_lens[index + 1], lfh_lens[index + 1] ^ 0xFFFF)
        buf[kernel_off:kernel_off + len(kernel_stream)] = kernel_stream
        cursor = cd_off
        for index, name in enumerate(name_bytes):
            data_off = offsets[index] + lfh_lens[index]
            crc = binascii.crc32(contents[index]) & 0xFFFFFFFF
            struct.pack_into("<IHHHHHHIIIHHHHHII", buf, cursor, 0x02014B50, 20, 20, 0, 8, 0, 0x5821,
                             crc, data_end - data_off, uncomp[index], len(name), 0, 0, 0, 0, 0, offsets[index])
            buf[cursor + 46:cursor + 46 + len(name)] = name
            cursor += 46 + len(name)
        struct.pack_into("<IHHHHIIH", buf, cd_off + cd_size, 0x06054B50, 0, 0, count, count,
                         cd_size, cd_off, 0)
        return bytes(buf)

    def test_quoted_overlap_deflate_shares_one_kernel_end(self):
        kernel = b"A" * 16
        archive = self._quoted_deflate_archive(["f-000.bin", "f-001.bin"], kernel)
        case = {
            "caseKey": "zip-bomb-quoted-overlap-deflate",
            "entries": [{"contentSize": 16 + 30 + 9}, {"contentSize": 16}],
            "limits": {"expandedBytesBudget": vf.MAX_EXPANDED_BYTES_BUDGET},
        }
        detail = vf.verify_quoted_overlap_deflate(case, archive)
        self.assertIn("entries=2", detail)
        self.assertIn("method=8", detail)

        with self.assertRaises(vf.VerificationError) as raised:
            vf.verify_quoted_overlap_deflate(case, archive[:22])
        self.assertIn("EOCD", str(raised.exception))

    def test_quoted_overlap_deflate_rejects_broken_stored_quote(self):
        kernel = b"A" * 16
        names = ["f-000.bin", "f-001.bin"]
        archive = bytearray(self._quoted_deflate_archive(names, kernel))
        first_data = 30 + len(names[0].encode("utf-8"))
        archive[first_data] = 1
        case = {
            "caseKey": "zip-bomb-quoted-overlap-deflate",
            "entries": [{"contentSize": 16 + 30 + 9}, {"contentSize": 16}],
            "limits": {"expandedBytesBudget": vf.MAX_EXPANDED_BYTES_BUDGET},
        }
        with self.assertRaises(vf.VerificationError) as raised:
            vf.verify_quoted_overlap_deflate(case, bytes(archive))
        self.assertIn("stored quote", str(raised.exception))

    def test_quoted_overlap_deflate_rejects_zeroed_local_header(self):
        kernel = b"A" * 16
        names = ["f-000.bin", "f-001.bin"]
        archive = bytearray(self._quoted_deflate_archive(names, kernel))
        archive[0:4] = b"\x00\x00\x00\x00"
        case = {
            "caseKey": "zip-bomb-quoted-overlap-deflate",
            "entries": [{"contentSize": 16 + 30 + 9}, {"contentSize": 16}],
            "limits": {"expandedBytesBudget": vf.MAX_EXPANDED_BYTES_BUDGET},
        }
        with self.assertRaises(vf.VerificationError) as raised:
            vf.verify_quoted_overlap_deflate(case, bytes(archive))
        self.assertIn("local header", str(raised.exception))

    def test_quoted_overlap_deflate_rejects_kernel_end_past_central_directory(self):
        kernel = b"A" * 16
        names = ["f-000.bin", "f-001.bin"]
        archive = bytearray(self._quoted_deflate_archive(names, kernel))
        _, _, cd_size, cd_offset = vf._eocd_directory(bytes(archive), vf._QUOTED_OVERLAP_CHECK)
        cursor = cd_offset
        for _ in names:
            name_len, extra_len, comment_len = struct.unpack_from("<HHH", archive, cursor + 28)
            comp_size = struct.unpack_from("<I", archive, cursor + 20)[0]
            struct.pack_into("<I", archive, cursor + 20, comp_size + len(archive))
            cursor += 46 + name_len + extra_len + comment_len
        case = {
            "caseKey": "zip-bomb-quoted-overlap-deflate",
            "entries": [{"contentSize": 16 + 30 + 9}, {"contentSize": 16}],
            "limits": {"expandedBytesBudget": vf.MAX_EXPANDED_BYTES_BUDGET},
        }
        with self.assertRaises(vf.VerificationError) as raised:
            vf.verify_quoted_overlap_deflate(case, bytes(archive))
        self.assertIn("payload boundary", str(raised.exception))


class Zip64QuotedOverlapTests(unittest.TestCase):
    def _zip64_quoted_archive(self, names, kernel):
        import binascii
        name_bytes = [name.encode("utf-8") for name in names]
        count = len(names)
        lfh_lens = [30 + len(name) + 20 for name in name_bytes]
        offsets = [0] * count
        for index in range(1, count):
            offsets[index] = offsets[index - 1] + lfh_lens[index - 1] + 5
        kernel_stream = struct.pack("<BHH", 1, len(kernel), len(kernel) ^ 0xFFFF) + kernel
        kernel_off = offsets[-1] + lfh_lens[-1]
        data_end = kernel_off + len(kernel_stream)
        uncomp = [0] * count
        uncomp[-1] = len(kernel)
        for index in range(count - 2, -1, -1):
            uncomp[index] = lfh_lens[index + 1] + uncomp[index + 1]
        cd_size = sum(46 + len(name) + 28 for name in name_bytes)
        cd_off = data_end
        zip64_off = cd_off + cd_size
        buf = bytearray(zip64_off + 56 + 20 + 22)
        contents = [None] * count
        contents[-1] = kernel

        def write_local(index, crc, comp, size):
            struct.pack_into("<IHHHHHIIIHH", buf, offsets[index], 0x04034B50, 45, 0, 8, 0, 0x5821,
                             crc, 0xFFFFFFFF, 0xFFFFFFFF, len(name_bytes[index]), 20)
            start = offsets[index] + 30
            buf[start:start + len(name_bytes[index])] = name_bytes[index]
            struct.pack_into("<HHQQ", buf, start + len(name_bytes[index]), 1, 16, size, comp)

        crc_last = binascii.crc32(kernel) & 0xFFFFFFFF
        write_local(count - 1, crc_last, data_end - kernel_off, uncomp[-1])
        buf[offsets[-1] + 30:offsets[-1] + 30 + len(name_bytes[-1])] = name_bytes[-1]
        struct.pack_into("<HHQQ", buf, offsets[-1] + 30 + len(name_bytes[-1]), 1, 16,
                         uncomp[-1], data_end - kernel_off)
        for index in range(count - 2, -1, -1):
            quoted = bytes(buf[offsets[index + 1]:offsets[index + 1] + lfh_lens[index + 1]])
            contents[index] = quoted + contents[index + 1]
            crc = binascii.crc32(contents[index]) & 0xFFFFFFFF
            data_off = offsets[index] + lfh_lens[index]
            write_local(index, crc, data_end - data_off, uncomp[index])
            struct.pack_into("<BHH", buf, data_off, 0, lfh_lens[index + 1], lfh_lens[index + 1] ^ 0xFFFF)
        buf[kernel_off:kernel_off + len(kernel_stream)] = kernel_stream
        cursor = cd_off
        for index, name in enumerate(name_bytes):
            data_off = offsets[index] + lfh_lens[index]
            crc = binascii.crc32(contents[index]) & 0xFFFFFFFF
            struct.pack_into("<IHHHHHHIIIHHHHHII", buf, cursor, 0x02014B50, 45, 45, 0, 8, 0, 0x5821,
                             crc, 0xFFFFFFFF, 0xFFFFFFFF, len(name), 28, 0, 0, 0, 0, 0xFFFFFFFF)
            buf[cursor + 46:cursor + 46 + len(name)] = name
            struct.pack_into("<HHQQQ", buf, cursor + 46 + len(name), 1, 24,
                             uncomp[index], data_end - data_off, offsets[index])
            cursor += 46 + len(name) + 28
        struct.pack_into("<IQHHIIQQQQ", buf, zip64_off, 0x06064B50, 44, 45, 45, 0, 0,
                         count, count, cd_size, cd_off)
        struct.pack_into("<IIQI", buf, zip64_off + 56, 0x07064B50, 0, zip64_off, 1)
        struct.pack_into("<IHHHHIIH", buf, zip64_off + 76, 0x06054B50, 0, 0, 0xFFFF, 0xFFFF,
                         0xFFFFFFFF, 0xFFFFFFFF, 0)
        return bytes(buf)

    def test_zip64_quoted_overlap_shares_one_kernel_end(self):
        kernel = b"A" * 16
        names = ["z64-000.bin", "z64-001.bin"]
        archive = self._zip64_quoted_archive(names, kernel)
        case = {
            "caseKey": "zip-bomb-zip64-quoted-overlap",
            "entries": [{"contentSize": 16 + 30 + 11 + 20}, {"contentSize": 16}],
            "limits": {"expandedBytesBudget": vf.MAX_EXPANDED_BYTES_BUDGET},
        }
        detail = vf.verify_zip64_quoted_overlap(case, archive)
        self.assertIn("zip64", detail)
        with self.assertRaises(vf.VerificationError):
            vf.verify_zip64_quoted_overlap(case, archive[:22])

    def test_zip64_quoted_overlap_rejects_zeroed_local_header(self):
        kernel = b"A" * 16
        names = ["z64-000.bin", "z64-001.bin"]
        archive = bytearray(self._zip64_quoted_archive(names, kernel))
        archive[0:4] = b"\x00\x00\x00\x00"
        case = {
            "caseKey": "zip-bomb-zip64-quoted-overlap",
            "entries": [{"contentSize": 16 + 30 + 11 + 20}, {"contentSize": 16}],
            "limits": {"expandedBytesBudget": vf.MAX_EXPANDED_BYTES_BUDGET},
        }
        with self.assertRaises(vf.VerificationError) as raised:
            vf.verify_zip64_quoted_overlap(case, bytes(archive))
        self.assertIn("local header", str(raised.exception))


if __name__ == "__main__":
    unittest.main(verbosity=2)
