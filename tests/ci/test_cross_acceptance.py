"""Offline controls for comparing native Standard deliveries across platforms."""
import hashlib
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
SCRIPT = ROOT / ".github" / "scripts" / "compare_acceptance.py"
EXPECTED_ARGS = [
    "--type", "pdf", "--count", "3", "--seed", "42",
    "--load-file-format", "csv", "--with-text",
]


def _make_standard(rows, entries, **overrides):
    sample = {
        "seed": 42,
        "args": EXPECTED_ARGS,
        "os": "Linux-test",
        "reader": "zipfile 3.12.0",
        "entries": entries,
        "rows": rows,
    }
    sample.update(overrides)
    return sample


class CrossAcceptanceTests(unittest.TestCase):
    def _build_fixture(self, root):
        entries = []
        rows = []
        for i in range(3):
            pdf = f"Case/É{i}.pdf"
            txt = f"Case/É{i}.txt"
            entries.append([pdf, f"{i}" * 64])
            entries.append([txt, f"{i + 3}" * 64])
            rows.append([f"DOC0000000{i + 1}", pdf, txt])
        records = {}
        for name in ("zipper-linux-x64", "zipper-osx-arm64", "zipper-win-x64.exe"):
            folder = root / (name + "-artifact")
            folder.mkdir()
            (folder / name).write_bytes(name.encode())
            record = {
                "file": name,
                "source_sha": "abc",
                "version": "1.2.3",
                "sha256": hashlib.sha256(name.encode()).hexdigest(),
                "standard": _make_standard(rows, entries, os=f"OS-{name}"),
            }
            (folder / "acceptance.json").write_text(json.dumps(record), encoding="utf-8")
            records[name] = (folder / "acceptance.json", record)
        return records, rows, entries

    def _run(self, root, sha="abc"):
        return subprocess.run(
            [sys.executable, str(SCRIPT), str(root), sha],
            cwd=ROOT,
            capture_output=True,
            text=True,
            check=False,
        )

    def test_matching_native_deliveries_pass_preserving_unicode_and_case(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            self._build_fixture(root)
            result = self._run(root)
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertIn("zipper-linux-x64", result.stdout)
            self.assertIn("zipper-win-x64.exe", result.stdout)
            self.assertIn("zipper-osx-arm64", result.stdout)

    def test_altered_identity_content_order_and_missing_entry_fail_with_concise_diff(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            records, rows, entries = self._build_fixture(root)
            evidence_path, base = records["zipper-win-x64.exe"]

            altered_id = [list(r) for r in rows]
            altered_id[1][0] = "DOC00000099"

            altered_case = [[e[0].lower(), e[1]] for e in entries]
            altered_case_rows = [[r[0], r[1].lower(), r[2].lower()] for r in rows]

            altered_hash = [list(e) for e in entries]
            altered_hash[0][1] = "f" * 64

            cases = [
                ("altered identity", dict(base, standard=_make_standard(altered_id, entries)), "Standard row 2 differs"),
                ("reordered rows", dict(base, standard=_make_standard(rows[::-1], entries)), "Standard row 1 differs"),
                ("altered content hash", dict(base, standard=_make_standard(rows, altered_hash)), "Standard entry 1 differs"),
                ("reordered inventory", dict(base, standard=_make_standard(rows, entries[::-1])), "Standard entry 1 differs"),
                ("case drift", dict(base, standard=_make_standard(altered_case_rows, altered_case)), "Standard entry 1 differs"),
                ("missing entry", dict(base, standard=_make_standard(rows, entries[:-1])), "missing=['Case/É2.txt']"),
                ("missing row", dict(base, standard=_make_standard(rows[:-1], entries)), "missing=['DOC00000003']"),
                ("mixed revision", dict(base, source_sha="def"), "mixed-revision"),
                ("mixed version", dict(base, version="9.9.9"), "mixed-revision"),
                ("tampered binary digest", dict(base, sha256="0" * 64), "mixed-revision"),
                ("missing standard block", {k: v for k, v in base.items() if k != "standard"}, "Incomplete"),
                ("changed args", dict(base, standard=_make_standard(rows, entries, args=["--type", "pdf"])), "Incomplete"),
            ]
            for label, variant, expected in cases:
                with self.subTest(case=label):
                    evidence_path.write_text(json.dumps(variant), encoding="utf-8")
                    result = self._run(root)
                    self.assertNotEqual(result.returncode, 0, f"{label} unexpectedly passed")
                    self.assertIn(expected, result.stderr)

    def test_identical_summaries_that_omit_text_relationships_are_rejected(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            records, rows, entries = self._build_fixture(root)
            pdf_only_rows = [[r[0], r[1], r[1]] for r in rows]
            for evidence_path, base in records.values():
                evidence_path.write_text(
                    json.dumps(dict(base, standard=_make_standard(pdf_only_rows, entries))),
                    encoding="utf-8",
                )
            result = self._run(root)
            self.assertNotEqual(result.returncode, 0)
            self.assertIn("path relationships differ from archive inventory", result.stderr)

    def test_incomplete_macos_evidence_is_reported_even_when_windows_differs(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            records, rows, entries = self._build_fixture(root)
            win_path, win_base = records["zipper-win-x64.exe"]
            mac_path, mac_base = records["zipper-osx-arm64"]
            win_path.write_text(
                json.dumps(dict(win_base, standard=_make_standard(rows[::-1], entries))),
                encoding="utf-8",
            )
            mac_path.write_text(json.dumps(dict(mac_base, source_sha="other")), encoding="utf-8")
            result = self._run(root)
            self.assertNotEqual(result.returncode, 0)
            self.assertIn("Incomplete or mixed-revision evidence for zipper-osx-arm64", result.stderr)

    def test_missing_acceptance_json_or_missing_asset_reports_incomplete(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            records, _, _ = self._build_fixture(root)
            evidence_path, _ = records["zipper-osx-arm64"]
            evidence_path.unlink()
            result = self._run(root)
            self.assertNotEqual(result.returncode, 0)
            self.assertIn("Incomplete evidence for zipper-osx-arm64", result.stderr)

            (evidence_path.parent / "zipper-osx-arm64").unlink()
            result = self._run(root)
            self.assertNotEqual(result.returncode, 0)
            self.assertIn("Incomplete evidence for zipper-osx-arm64", result.stderr)
