"""Feed completed runner evidence to the same entry point as CI."""
import os
from pathlib import Path
import runpy
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
GATE = ROOT / '.github/scripts/execution_evidence.py'
MODULE = runpy.run_path(str(GATE))


class ExecutionEvidenceTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.report = Path(tmp.name, 'events')
        self.summary = Path(tmp.name, 'summary')

    def check(self, group, error=None):
        result = subprocess.run([sys.executable, str(GATE), group, str(self.report)], cwd=ROOT,
                                env=dict(os.environ, GITHUB_STEP_SUMMARY=str(self.summary)),
                                capture_output=True, text=True, check=False)
        self.assertEqual(result.returncode, int(error is not None), result.stdout + result.stderr)
        if error:
            self.assertIn(error, result.stderr)

    def test_equal_totals_do_not_mask_missing_suite(self):
        suites = MODULE['inventory']('conformance')
        self.assertIn('genai', suites)
        self.report.write_text('\n'.join(suites))
        self.check('conformance')
        self.report.write_text('\n'.join('smoke' if x == 'genai' else x for x in suites))
        self.check('conformance', "missing: ['genai']")
        self.assertIn('missing 1', self.summary.read_text())

    def test_missing_evidence(self):
        self.check('sh', 'missing execution report')
        with self.assertRaisesRegex(SystemExit, 'empty discovery'):
            MODULE['reconcile']('verifier', [], [])

    def test_outcomes(self):
        with self.assertRaisesRegex(SystemExit, 'required skip'):
            MODULE['reconcile']('verifier', ['case'], [], skipped=['case'])
        with self.assertRaisesRegex(SystemExit, 'failed'):
            MODULE['reconcile']('verifier', ['case'], ['case'], failed=['case'])

    def test_native_runners_require_explicit_optional_reader_disposition(self):
        for group in ('bat', 'sh'):
            events = MODULE['inventory'](group)
            events.remove('reader/7zip')
            self.assertIn('Test Case 21', events)
            self.assertIn('tests/test-archive-test-suites', events)
            self.report.write_text('\n'.join(events))
            reader = self.report.with_suffix('.7zip')
            reader.unlink(missing_ok=True)
            self.check(group, 'reader/7zip')
            reader.write_text('unavailable')
            self.check(group)
            self.assertIn('skipped 1, missing 0', self.summary.read_text())
            reader.write_text('checked')
            self.check(group)

    def test_success_message_cannot_replace_invocation(self):
        runner = (ROOT / 'tests/run-tests.sh').read_text()
        functions = '\n'.join(runner[runner.index(start):runner.index('\n}', runner.index(start)) + 2]
                              for start in ('record_pass() {', 'function run_test_case() {',
                                            'function print_success() {', 'function print_info() {'))
        subprocess.run([MODULE["bash_executable"](), '-ec', functions + """
zipper() { return 0; }
run_test_case "Test Case 1: smoke"
print_success "Test Case 1 passed."
print_success "Test Case 2 passed."
"""], env=dict(os.environ, ZIPPER_EVIDENCE=self.report.as_posix()), capture_output=True, check=True)
        self.assertEqual(self.report.read_text().splitlines(), ['Test Case 1'])
