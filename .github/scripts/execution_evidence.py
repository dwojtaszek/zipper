"""Reconcile successful runner completions with registrations in this checkout."""
import collections
import os
from pathlib import Path
import re
import subprocess
import sys
import unittest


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
        source = Path('src/Conformance/ConformanceCliWorkflow.cs').read_text(encoding='utf-8')
        return re.findall(r'^\s*\["([\w-]+)"\] = ', source, re.MULTILINE)
    if scope not in ('sh', 'bat'):
        raise SystemExit(f'Unknown execution scope: {scope}')
    return ['reader/7zip'] + subprocess.check_output(
        [bash_executable(), 'tests/validate-e2e-parity.sh', '--inventory', scope], text=True).splitlines()


if __name__ == '__main__':
    group = sys.argv[1]
    if group == 'verifiers':
        verifier_tests()
    else:
        report = Path(sys.argv[2])
        if not report.is_file():
            raise SystemExit(f'{group}: missing execution report {report}')
        passed = report.read_text(encoding='utf-8-sig').splitlines()
        skips = []
        if group in ('sh', 'bat'):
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
