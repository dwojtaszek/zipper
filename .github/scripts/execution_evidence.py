"""Reconcile successful runner completions with registrations in this checkout."""
import collections
import os
from pathlib import Path
import re
import subprocess
import sys
import unittest
import xml.etree.ElementTree as ET


def reconcile(label, expected, passed, skipped=(), failed=(), optional=()):
    required = set(expected)
    observed = collections.Counter(passed)
    skipped, failed = set(skipped), set(failed)
    executed = observed.keys() | failed
    missing = required - executed - skipped
    duplicates = {name for name, count in observed.items() if count > 1}
    unknown = (executed | skipped) - required
    summary = (f'{label}: expected {len(required)}, executed {len(executed & required)}, '
               f'skipped {len(skipped)}, missing {len(missing)}, failed {len(failed)}')
    print(summary)
    if path := os.environ.get('GITHUB_STEP_SUMMARY'):
        with open(path, 'a', encoding='utf-8') as output:
            print(summary + '\n', file=output)
    if not required:
        raise SystemExit(f'{label}: empty discovery')
    issues = {'missing': missing, 'duplicate': duplicates, 'unexpected': unknown,
              'required skip': skipped - set(optional), 'failed': failed}
    problems = [f'{reason}: {sorted(names)}' for reason, names in issues.items() if names]
    if problems:
        raise SystemExit(f'{label}: ' + '; '.join(problems))


def cases(suite):
    for test in suite:
        if isinstance(test, unittest.TestSuite):
            yield from cases(test)
        else:
            yield test.id()


class Completions(unittest.TextTestResult):
    def __init__(self, *args, **kwargs):
        super().__init__(*args, **kwargs)
        self.passed = []

    def addSuccess(self, test):
        super().addSuccess(test)
        self.passed.append(test.id())


def verifier_tests():
    suite = unittest.defaultTestLoader.discover('tests/conformance')
    expected = list(cases(suite))
    result = unittest.TextTestRunner(resultclass=Completions, verbosity=2).run(suite)
    reconcile('Verifier tests', expected, result.passed,
              [test.id() for test, _ in result.skipped],
              [test.id() for test, _ in result.errors + result.failures])
    if not result.wasSuccessful():
        raise SystemExit(1)


def bash_executable():
    # Windows System32 can resolve bash to the WSL launcher in cmd jobs.
    shell = Path(os.environ.get('ProgramFiles', 'C:/Program Files')) / 'Git/bin/bash.exe'
    return str(shell) if os.name == 'nt' and shell.is_file() else 'bash'


def inventory(scope):
    if scope == 'conformance':
        return list(conformance_catalog())
    if scope in ('sh-core', 'sh-roundtrip', 'sh-archive'):
        archive = {'tests/test-archive-test-suites', 'reader/7zip'}
        roundtrip = {'tests/test-round-trip', 'tests/test-answer-key', 'tests/test-chaos-anomaly-coverage'}
        groups = dict.fromkeys(archive, 'sh-archive') | dict.fromkeys(roundtrip, 'sh-roundtrip')
        return [name for name in inventory('sh') if groups.get(name, 'sh-core') == scope]
    if scope not in ('sh', 'bat'):
        raise SystemExit(f'Unknown execution scope: {scope}')
    return ['reader/7zip'] + subprocess.check_output(
        [bash_executable(), 'tests/validate-e2e-parity.sh', '--inventory', scope], text=True).splitlines()


def _quoted_keys(text):
    return re.findall(r'"([\w-]+)"', text)


def conformance_catalog():
    workflow = Path('src/Conformance/ConformanceCliWorkflow.cs').read_text(encoding='utf-8')
    smoke = re.search(r'private const string CaseKey = "([\w-]+)"', workflow)
    catalog = {}
    for suite, rhs in re.findall(r'^\s*\["([\w-]+)"\] = (.+)$', workflow, re.MULTILINE):
        rhs = rhs.rstrip(',').strip()
        if rhs.endswith('.Keys'):
            type_name = rhs.split('.', 1)[0]
            source = next(Path('src/Conformance').rglob(f'{type_name}.cs'))
            body = re.search(r'static readonly string\[\] Keys\s*=\s*\[(.*?)\];',
                             source.read_text(encoding='utf-8'), re.S)
            catalog[suite] = _quoted_keys(body.group(1) if body else '')
        elif 'CaseKey' in rhs:
            catalog[suite] = [smoke.group(1)] if smoke else []
        else:
            catalog[suite] = _quoted_keys(rhs)
    return catalog


def reconcile_conformance_keys(keys_dir):
    catalog = conformance_catalog()
    if not catalog:
        raise SystemExit('conformance: empty Case Key catalog')
    for suite, expected in catalog.items():
        report = Path(keys_dir, f'{suite}.keys')
        if not report.is_file():
            raise SystemExit(f'{suite}: missing Case Key evidence {report}')
        reconcile(f'{suite} Case Keys', expected, report.read_text(encoding='utf-8-sig').splitlines())


def raw_unit_cases():
    return Path('tests/raw-collections/m0-cases.txt').read_text(encoding='utf-8').splitlines()


def reconcile_raw_unit(report):
    expected = raw_unit_cases()
    if len(set(expected)) != len(expected):
        raise SystemExit('raw-unit: duplicate case in M0 selection')
    passed, skipped, failed = [], [], []
    for case in ET.parse(report).iterfind('.//{*}UnitTestResult'):
        name = case.get('testName')
        if name in expected:
            outcome = case.get('outcome')
            if outcome == 'Passed':
                passed.append(name)
            elif outcome == 'NotExecuted':
                skipped.append(name)
            else:
                failed.append(name)
    label = f"Raw Collections M0 {os.environ.get('RUNNER_OS', sys.platform)} {os.environ.get('GITHUB_JOB', 'local')}"
    reconcile(label, expected, passed, skipped, failed)


if __name__ == '__main__':
    group = sys.argv[1]
    if group == 'raw-unit':
        reconcile_raw_unit(Path(sys.argv[2]))
    elif group == 'verifiers':
        verifier_tests()
    else:
        report = Path(sys.argv[2])
        if not report.is_file():
            raise SystemExit(f'{group}: missing execution report {report}')
        passed = report.read_text(encoding='utf-8-sig').splitlines()
        skips = []
        if group in ('sh', 'bat', 'sh-archive'):
            reader = Path(str(report) + '.7zip')
            if reader.is_file():
                disposition = reader.read_text().strip()
                if disposition == 'unavailable':
                    skips.append('reader/7zip')
                elif disposition == 'checked':
                    passed.append('reader/7zip')
                else:
                    raise SystemExit(f'Unknown reader disposition: {disposition}')
        reconcile(group, inventory(group), passed, skips, optional=['reader/7zip'])
        if group == 'conformance' and len(sys.argv) > 3:
            reconcile_conformance_keys(sys.argv[3])
