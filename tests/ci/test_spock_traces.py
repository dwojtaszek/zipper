"""NDJSON traces for ReleaseIntent and ProductionSet Spock models."""
import json
import os
import re
import shutil
import subprocess
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
SPOCK_CLI = "spock-cli@0.16.0"


def _spock_cmd():
    spock_bin = os.environ.get("SPOCK_BIN")
    if spock_bin:
        return [spock_bin]
    npx = shutil.which("npx")
    if npx is None:
        raise RuntimeError("neither SPOCK_BIN nor npx is on PATH")
    return [npx, "--yes", f"--package={SPOCK_CLI}", "spock"]


def _trace(spec, model, events):
    payload = "\n".join(json.dumps(event, separators=(",", ":")) for event in events) + "\n"
    cmd = _spock_cmd() + ["trace", str(ROOT / spec), "-", "--json", "--model", model]
    return subprocess.run(cmd, input=payload, text=True, capture_output=True, cwd=ROOT, check=False)


class SpockTraceTests(unittest.TestCase):
    def test_release_intent_happy_trace_matches(self):
        result = _trace(
            "specs/formal/ReleaseIntent.spock",
            "recovered",
            [
                {"state": {"phase": "Reserved", "was_sealed": False}},
                {"action": "seal", "state": {"phase": "Sealed", "was_sealed": True}},
                {"action": "complete", "state": {"phase": "Completed"}},
            ],
        )
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)

    def test_release_intent_skip_seal_is_rejected(self):
        events = [
            {"state": {"phase": "Reserved", "was_sealed": False}},
            {"action": "complete", "state": {"phase": "Completed"}},
        ]
        recovered = _trace("specs/formal/ReleaseIntent.spock", "recovered", events)
        self.assertEqual(14, recovered.returncode, recovered.stdout + recovered.stderr)
        skip = _trace("specs/formal/ReleaseIntent.spock", "skip_seal", events)
        self.assertEqual(12, skip.returncode, skip.stdout + skip.stderr)

    def test_production_set_validation_keeps_zips(self):
        spec = "specs/formal/ProductionSet.spock"
        before_zip = _trace(
            spec,
            "rolling",
            [
                {"state": {"phase": "Building", "created": 0, "rolled_back": False}},
                {"action": "validation_fail", "state": {"phase": "ValidationFailed"}},
            ],
        )
        self.assertEqual(0, before_zip.returncode, before_zip.stdout + before_zip.stderr)
        leftover = _trace(
            spec,
            "rolling",
            [
                {"state": {"phase": "Building", "created": 0, "rolled_back": False}},
                {"action": "create_zip", "state": {"created": 1}},
                {"action": "validation_fail", "state": {"phase": "ValidationFailed"}},
            ],
        )
        self.assertEqual(0, leftover.returncode, leftover.stdout + leftover.stderr)

    def test_production_set_io_rollback_happy_and_divergent(self):
        init = {"state": {"phase": "Building", "created": 0, "rolled_back": False}}
        create = {"action": "create_zip", "state": {"created": 1}}
        happy = _trace(
            "specs/formal/ProductionSet.spock",
            "rolling",
            [init, create, {"action": "io_fail", "state": {"phase": "RolledBack", "created": 0, "rolled_back": True}}],
        )
        self.assertEqual(0, happy.returncode, happy.stdout + happy.stderr)
        bad = _trace(
            "specs/formal/ProductionSet.spock",
            "rolling",
            [init, create, {"action": "io_fail", "state": {"phase": "RolledBack", "created": 1, "rolled_back": False}}],
        )
        self.assertEqual(14, bad.returncode, bad.stdout + bad.stderr)

    def test_spock_cli_pin_matches_formal_script_and_csharp_helper(self):
        formal_sh = (ROOT / "specs/formal/run-formal-checks.sh").read_text(encoding="utf-8")
        csharp_helper = (ROOT / "src/Zipper.Tests/TestHelpers/SpockTrace.cs").read_text(encoding="utf-8")

        sh_match = re.search(r'SPOCK_CLI_VERSION="\$\{SPOCK_CLI_VERSION:-([^}]+)\}"', formal_sh)
        cs_match = re.search(r'CliPackage\s*=\s*"([^"]+)"', csharp_helper)

        self.assertIsNotNone(sh_match, "SPOCK_CLI_VERSION pin missing from specs/formal/run-formal-checks.sh")
        self.assertIsNotNone(cs_match, "CliPackage pin missing from src/Zipper.Tests/TestHelpers/SpockTrace.cs")
        self.assertEqual(SPOCK_CLI, f"spock-cli@{sh_match.group(1)}")
        self.assertEqual(SPOCK_CLI, cs_match.group(1))
