"""Feed completed runner evidence to the same entry point as CI."""
import os
from pathlib import Path
import runpy
import subprocess
import sys
import tempfile
import unittest
import xml.etree.ElementTree as ET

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

    def test_raw_unit_requires_each_theory_row_and_rejects_skips(self):
        names = MODULE['raw_unit_cases']()
        self.assertIn('Zipper.Tests.RawFilePlanTests.LegacyExample_PreservesLooseAndExpandedTotals', names)
        doc = ET.Element('TestRun', xmlns='http://microsoft.com/schemas/VisualStudio/TeamTest/2010')
        results = ET.SubElement(doc, 'Results')
        for name in names:
            ET.SubElement(results, 'UnitTestResult', testName=name, outcome='Passed')
        ET.ElementTree(doc).write(self.report)
        self.check('raw-unit')
        for outcome, reason in [('NotExecuted', 'required skip'), ('Failed', 'failed')]:
            results[-1].set('outcome', outcome)
            ET.ElementTree(doc).write(self.report)
            self.check('raw-unit', reason)
        results[-1].set('outcome', 'Passed')
        results[-1].set('testName', 'Unrelated.PassingCase')
        ET.ElementTree(doc).write(self.report)
        self.check('raw-unit', 'missing:')

    def test_equal_totals_do_not_mask_missing_suite(self):
        suites = MODULE['inventory']('conformance')
        self.assertIn('genai', suites)
        self.report.write_text('\n'.join(suites))
        self.check('conformance')
        self.report.write_text('\n'.join('smoke' if x == 'genai' else x for x in suites))
        self.check('conformance', "missing: ['genai']")
        self.assertIn('missing 1', self.summary.read_text())

    def write_keys(self, suite, keys):
        path = Path(self.report.parent, f'{suite}.keys')
        path.write_text('\n'.join(keys) + ('\n' if keys else ''))
        return path

    def check_keys(self, error=None):
        catalog = MODULE['conformance_catalog']()
        self.report.write_text('\n'.join(catalog))
        result = subprocess.run(
            [sys.executable, str(GATE), 'conformance', str(self.report), str(self.report.parent)],
            cwd=ROOT, env=dict(os.environ, GITHUB_STEP_SUMMARY=str(self.summary)),
            capture_output=True, text=True, check=False)
        self.assertEqual(result.returncode, int(error is not None), result.stdout + result.stderr)
        if error:
            self.assertIn(error, result.stderr)

    def test_full_rsmf_suite_keys_pass_and_partial_selection_fails_gate(self):
        catalog = MODULE['conformance_catalog']()
        self.assertEqual(catalog['smoke'], ['smoke-text'])
        self.assertEqual(len(catalog['rsmf']), 7)
        self.assertIn('rsmf-valid-slack', catalog['rsmf'])
        for suite, keys in catalog.items():
            self.write_keys(suite, keys)
        self.check_keys()
        self.write_keys('rsmf', ['rsmf-valid-slack'])
        self.check_keys("missing: ['rsmf-dangling-attachment'")

    def test_duplicate_unexpected_and_missing_key_evidence_fail(self):
        catalog = MODULE['conformance_catalog']()
        for suite, keys in catalog.items():
            self.write_keys(suite, keys)
        self.write_keys('rsmf', catalog['rsmf'] + catalog['rsmf'][:1])
        self.check_keys('duplicate:')
        self.write_keys('rsmf', catalog['rsmf'] + ['rsmf-not-a-case'])
        self.check_keys("unexpected: ['rsmf-not-a-case']")
        self.write_keys('rsmf', catalog['rsmf'])
        Path(self.report.parent, 'cloud.keys').unlink()
        self.check_keys('missing Case Key evidence')

    def test_missing_evidence(self):
        self.check('sh', 'missing execution report')
        with self.assertRaisesRegex(SystemExit, 'empty discovery'):
            MODULE['reconcile']('verifier', [], [])

    def test_outcomes(self):
        with self.assertRaisesRegex(SystemExit, 'required skip'):
            MODULE['reconcile']('verifier', ['case'], [], skipped=['case'])
        with self.assertRaisesRegex(SystemExit, 'failed'):
            MODULE['reconcile']('verifier', ['case'], ['case'], failed=['case'])

    def test_linux_shards_cover_each_registration_once(self):
        core = MODULE['inventory']('sh-core')
        archive = MODULE['inventory']('sh-archive')
        roundtrip = MODULE['inventory']('sh-roundtrip')
        self.assertEqual(len(roundtrip), 3)
        self.assertCountEqual(core + archive + roundtrip, MODULE['inventory']('sh'))
        self.assertCountEqual(archive, ['tests/test-archive-test-suites', 'reader/7zip'])
        workflow = (ROOT / '.github/workflows/ci.yml').read_text().split('  e2e-unix:')[1]
        for scope in ('sh-core', 'sh-roundtrip', 'sh-archive'):
            self.assertEqual(workflow.count('scope: ' + scope), 1)
        self.report.write_text('tests/test-archive-test-suites')
        self.check('sh-archive', 'reader/7zip')
        self.report.with_suffix('.7zip').write_text('checked')
        self.check('sh-archive')
        self.check('sh-core', 'unexpected')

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


@unittest.skipUnless(sys.platform.startswith('linux'), 'Linux CI worker scheduling')
class ParallelSuiteTests(unittest.TestCase):
    def test_failed_worker_frees_slot_and_gets_no_pass_record(self):
        runner = (ROOT / 'tests/run-tests.sh').read_text().split('# --- Test Configuration ---')[0]
        with tempfile.TemporaryDirectory() as directory:
            result = subprocess.run(['bash', '-c', runner + """
(( BASH_VERSINFO[0]*100 + BASH_VERSINFO[1] >= 501 )) || exit 77
RUN_TESTS_JOBS=2
ZIPPER_EVIDENCE=passes
print_info() { :; }
print_success() { :; }
print_error() { echo "$1"; }
run_worker() { shift 2; "$@"; }
echo "for i in {1..100}; do [[ -f ready ]] && exit 0; sleep .05; done; exit 1" > slow.sh
echo "exit 1" > bad.sh
echo "touch ready" > release.sh
run_standalone_suite slow bash slow.sh
run_standalone_suite bad bash bad.sh
while kill -0 "${PARALLEL_PIDS[1]}" 2>/dev/null; do sleep .01; done
run_standalone_suite release bash release.sh
flush_parallel_suites
"""], cwd=directory, capture_output=True, text=True, timeout=15)
            if result.returncode == 77:
                self.skipTest('requires Bash 5.1')
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual(result.stdout.strip(), 'bad.sh failed.')
            self.assertCountEqual((Path(directory) / 'passes').read_text().splitlines(), ['slow', 'release'])
