"""Negative controls for the shared native CLI rejection checks."""
from pathlib import Path
import runpy
import tempfile
import unittest

CHECKS = runpy.run_path(str(Path(__file__).resolve().parents[1] / "verify_cli_rejections.py"))


class CliRejectionTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.case = Path(temp.name, "--production-set without --bates-prefix")
        self.output = self.case / "out"
        self.output.mkdir(parents=True)
        (self.output / "sentinel.txt").write_text("sentinel\n")
        (self.case / "status").write_text("1\n")
        (self.case / "stdout").write_text("")
        (self.case / "stderr").write_text("Error: --production-set requires --bates-prefix.\n")
        CHECKS["verify"](self.case)

    def test_false_passes(self):
        for file, value in (
            ("stderr", "Error: --count is required.\n"),
            ("status", "127"),
            ("status", "0"),
            ("stdout", "Error: --production-set requires --bates-prefix."),
            ("stderr", "Error: --production-set requires --bates-prefix.\nUnhandled Exception"),
            ("out/sentinel.txt", "modified"),
            ("out/extra.zip", ""),
            ("out.zip", ""),
        ):
            with self.subTest(file=file, value=value):
                path = self.case / file
                original = path.read_bytes() if path.exists() else None
                path.write_text(value)
                with self.assertRaises(ValueError):
                    CHECKS["verify"](self.case)
                if original is None:
                    path.unlink()
                else:
                    path.write_bytes(original)

    def test_missing_cases_fail(self):
        with self.assertRaisesRegex(ValueError, "Missing"):
            CHECKS["verify_all"](self.case.parent)
