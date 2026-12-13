"""Negative controls for file-based gates, without generating a delivery."""
import os
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]


class RepositoryGuardTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)

    def test_registered_targets_must_exist_even_when_both_runners_agree(self):
        tests = self.root / "tests"
        tests.mkdir()
        for name in ("validate-e2e-parity.sh", "run-tests.sh", "run-tests.bat"):
            shutil.copyfile(ROOT / "tests" / name, tests / name)
        for directory in ("tests", ".github/actions/coverage-gate"):
            for path in (ROOT / directory).glob("*"):
                if path.suffix in (".sh", ".bat") and path.is_file():
                    target = self.root / directory / path.name
                    target.parent.mkdir(parents=True, exist_ok=True)
                    target.touch()

        def run(*args):
            return subprocess.run(["bash", tests / "validate-e2e-parity.sh", *args],
                                  cwd=self.root, capture_output=True, text=True)

        missing = ("test-production-sets.sh", "test-production-sets.bat", "test-run-tests-fatal.bat")
        for name in missing:
            (tests / name).unlink()
        result = run("--strict")
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        for name in missing:
            self.assertIn(f"Missing registered suite: tests/{name}", result.stdout)
        self.assertEqual(run().returncode, 0)
        (tests / "test-production-sets.sh").touch()
        (tests / "test-run-tests-fatal.bat").touch()
        self.assertEqual(run("--strict").returncode, 1)
        (tests / "test-production-sets.bat").touch()
        self.assertEqual(run("--strict").returncode, 0)

        # A comment on the other platform cannot own execution of a live suite.
        shared = tests / "shared.py"
        shared.write_text("pass\n")
        (tests / "scheduled-only.sh").write_text("python3 tests/shared.py\n")
        (self.root / "README.md").write_text("bash ./tests/example.sh\n")
        (tests / "test-production-sets.sh").write_text("python3 tests/shared.py\n")
        (tests / "test-production-sets.bat").write_text("python tests\\shared.py\n")
        self.assertEqual(run("--strict").returncode, 0)
        for suffix, invocation, comment in (
            ("bat", r"call .\tests\test-production-sets.bat", "REM "),
            ("sh", 'run_standalone_suite "Production', "# "),
        ):
            runner = tests / f"run-tests.{suffix}"
            original = runner.read_text()
            line = next(line for line in original.splitlines() if invocation.lower() in line.lower()
                        and "test-production-sets" in line)
            runner.write_text(original.replace(line, comment + line + "\necho " + line))
            result = run("--strict")
            self.assertEqual(result.returncode, 1, result.stdout)
            self.assertIn("tests/test-production-sets", result.stdout)
            self.assertNotIn("tests/test-production-sets", run("--inventory", suffix).stdout)
            runner.write_text(original)

    def test_formal_model_needs_both_configs(self):
        script = self.root / "run-formal-checks.sh"
        shutil.copyfile(ROOT / "specs/formal" / script.name, script)
        (self.root / "Sample.tla").touch()
        (self.root / "Sample.cfg").touch()
        checker = self.root / "everystate"
        checker.write_text('#!/bin/sh\ncase "$3" in *_mutant.cfg) exit 12;; esac\n')
        checker.chmod(0o755)
        env = dict(os.environ, PATH=f"{self.root}:{os.environ['PATH']}")
        result = subprocess.run(["bash", script], env=env, capture_output=True, text=True)
        self.assertEqual(result.returncode, 1)
        self.assertIn("Sample_mutant.cfg", result.stderr)
        (self.root / "Sample_mutant.cfg").touch()
        result = subprocess.run(["bash", script], env=env, capture_output=True, text=True)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("2/2", result.stdout)
