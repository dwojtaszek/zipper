"""Exercise the actual retry loop with a deterministic child, without running Zipper."""
import os
import runpy
from pathlib import Path
import subprocess
import tempfile
import unittest

RUNNER = Path(__file__).resolve().parents[1] / "run-e2e-loadfile.sh"
FAKE = r"""#!/bin/bash
dir=${!#}
echo attempt >> calls
if [[ $1 == retry && -s completed ]]; then set -- cancel; fi
case "$1" in
    early) exit 42 ;;
    survivor) (trap '' INT; exec sleep 5) & ;;
esac
trap 'rm -f "$dir"/x*; exit 130' INT
case "$1" in
    cancel|survivor) ;;
    *)
        trap '' INT
        if [[ $1 == late ]]; then trap 'exit 42' INT; fi
        printf 'þControl Numberþ\024þNameþ\nþ1þ\024þdocþ\n' > "$dir/x.dat"
        printf '1,V,a,Y,,,2\n2,V,b,,,,\n' > "$dir/x.opt"
        echo '{"fileName":"x.opt","totalRecords":2}' > "$dir/x.opt_properties.json"
        echo '{"fileName":"x.dat","totalRecords":1}' > "$dir/x_properties.json"
        case "$1" in
            late) ;;
            truncated) echo '1,V,a,Y,,,2' > "$dir/x.opt"; exit 0 ;;
            count) echo '{"fileName":"x.dat","totalRecords":2}' > "$dir/x_properties.json"; exit 0 ;;
            deleted) rm "$dir/sentinel.txt"; exit 0 ;;
            changed) echo changed > "$dir/sentinel.txt"; exit 0 ;;
            *) echo done > completed; exit 0 ;;
        esac
        ;;
esac
: > "$dir/x.dat"
: > "$dir/x_properties.json"
while :; do :; done
"""


class RestartTests(unittest.TestCase):
    def test_stale_reservation_prevents_restart(self):
        restart = runpy.run_path(str(RUNNER.with_name("verify_loadfile_cancellation.py")))["restart"]
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "sentinel.txt").write_text("sentinel data\n")
            (root / ".stale").touch()
            with self.assertRaisesRegex(ValueError, "Leftover output"):
                restart(root, ["must-not-launch"])


@unittest.skipIf(os.name == "nt", "POSIX process groups")
class CancellationTests(unittest.TestCase):
    def probe(self, scenario, attempts, success=False):
        script = RUNNER.read_text()
        body = script[script.index("CANCEL_OUT="):script.index("# Restart after a confirmed interruption")]
        body = body.replace("20000 200000 1000000", "1 1 1")
        with tempfile.TemporaryDirectory() as tmp:
            child = Path(tmp, "fake")
            child.write_text(FAKE)
            child.chmod(0o755)
            prefix = """
set -eu
print_info() { echo "$@"; }
print_error() { echo "$@"; exit 1; }
print_success() { echo "$@"; }
TEST_OUTPUT_DIR=.
PASSED=0
BINARY=(./fake "$1")
"""
            result = subprocess.run(
                ["bash", "-c", prefix + body, str(RUNNER), scenario],
                cwd=tmp, capture_output=True, text=True, timeout=8, check=False,
            )
            log = result.stdout + result.stderr
            self.assertEqual(result.returncode, 0 if success else 1, log)
            self.assertEqual(Path(tmp, "calls").read_text().splitlines(), ["attempt"] * attempts, log)
            return log

    def test_only_complete_runs_retry(self):
        self.assertIn("misses 1", self.probe("retry", 2, success=True))
        self.assertIn("all 3 attempts missed", self.probe("miss", 3))

    def test_failures_stop_before_retry(self):
        for scenario in ("early", "late", "truncated", "count", "deleted", "changed"):
            with self.subTest(scenario=scenario):
                self.probe(scenario, 1)

    def test_survivor_fails_after_parent_exit(self):
        self.assertIn("process group survived", self.probe("survivor", 1))
