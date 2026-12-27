"""Verify real Git change classification and bounded check status propagation."""
import os
import runpy
import json
import shutil
from contextlib import contextmanager
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
SCOPE = ROOT / '.github/scripts/change-scope.py'
CHECK = ROOT / '.github/scripts/run-check.py'
def find_git_bash(location):
    for parent in tuple(Path(location).parents)[:4]:
        candidate = parent / 'bin/bash.exe'
        if candidate.is_file():
            return str(candidate)
    return None


def git_bash(git):
    direct = find_git_bash(git)
    if direct:
        return direct
    try:
        execution = subprocess.check_output([str(git), '--exec-path'], text=True,
                                            encoding='utf-8', timeout=10).strip()
    except (OSError, subprocess.SubprocessError):
        return None
    return find_git_bash(execution)


BASH = shutil.which('bash')
if os.name == 'nt':
    BASH = git_bash(shutil.which('git')) if shutil.which('git') else None


class ChangeScopeTests(unittest.TestCase):
    def test_docs_scope_distinguishes_docs_from_product_and_fixture_text(self):
        is_doc = runpy.run_path(str(SCOPE))['is_doc']
        for path in ('README.md', 'AGENTS.md', 'Requirements.md', 'UBIQUITOUS_LANGUAGE.md', 'docs/cicd.md',
                     'docs/architecture.md', 'docs/notes.txt', 'src/folder/README.md', 'CHANGELOG.md'):
            self.assertTrue(is_doc(path), path)
        for path in ('BannedSymbols.txt', 'BannedSyntaxes.txt', 'tests/fixtures/chaos-anomaly-types.txt',
                     'tests/fixtures/profiles/expected-headers/full.txt', 'src/Program.cs', 'zipper.sln'):
            self.assertFalse(is_doc(path), path)

    def test_git_bash_discovery_handles_cmd_and_mingw_git_layouts(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory) / 'Git'
            bash = root / 'bin/bash.exe'
            bash.parent.mkdir(parents=True)
            bash.touch()
            for relative in ('cmd/git.exe', 'mingw64/bin/git.exe', 'bin/git.exe'):
                self.assertEqual(git_bash(root / relative), str(bash))
            self.assertIsNone(git_bash(Path(directory) / 'other/git.exe'))

    @unittest.skipIf(os.name == 'nt', 'POSIX executable shim fixture')
    def test_git_bash_discovery_follows_a_git_shim(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            bash = root / 'Git/bin/bash.exe'
            bash.parent.mkdir(parents=True)
            bash.touch()
            shim = root / 'shims/git'
            shim.parent.mkdir()
            execution = root / 'Git/mingw64/libexec/git-core'
            shim.write_bytes(f'#!{sys.executable}\nprint({str(execution)!r})\n'.encode())
            shim.chmod(0o755)
            self.assertEqual(git_bash(shim), str(bash))

        for paths, expected in [
            ([], False),
            (['.github/scripts/check-sonar.py'], True),
            (['tests/ci/test_dev_cli.py', 'README.md'], True),
            (['ruff.toml', '.pi-lens.json'], True),
            (['.ratchet/checks.yaml'], True),
            (['.ratchet/checks.yaml', 'README.md'], True),
            (['.ratchet/checks.yaml', 'src/Program.cs'], False),
            (['.zipper-runner/runner.py'], False),
            (['README.md'], False),
            (['.github/scripts/check-sonar.py', 'src/Program.cs'], False),
            (['.github/scripts/check-sonar.py', '.github/workflows/pr.yml'], False),
            (['.github/scripts/validate-hooks.py'], False),
            (['.github/scripts/check-sonar.py', 'dev.sh'], False),
            (['.github/scripts/check-sonar.py', 'tests/run-tests.sh'], False),
        ]:
            with self.subTest(paths=paths):
                result = subprocess.run([sys.executable, str(SCOPE)], input='\0'.join(paths),
                                        text=True, capture_output=True, check=True)
                self.assertIn('only_ci_scripts=' + str(expected).lower(), result.stdout)

    def test_runner_only_never_admits_product_or_gate_changes(self):
        for paths, expected in [
            ([], False),
            (['.zipper-runner/runner.py'], True),
            (['.zipper-runner/AGENT_PREFERENCES.md'], True),
            (['.zipper-runner/tests/test.py', 'README.md'], True),
            (['README.md'], False),
            (['.zipper-runner/runner.py', 'src/Program.cs'], False),
            (['.zipper-runner/runner.py', '.github/workflows/pr.yml'], False),
            (['.zipper-runner/runner.py', 'Directory.Build.props'], False),
            (['.zipper-runner/runner.py', 'src/docs/Program.cs'], False),
            (['.zipper-runner/../src/Program.cs'], False),
        ]:
            with self.subTest(paths=paths):
                result = subprocess.run([sys.executable, str(SCOPE)], input='\0'.join(paths),
                                        text=True, capture_output=True, check=True)
                self.assertIn('only_runner=' + str(expected).lower(), result.stdout)

    def test_staged_move_from_product_to_runner_remains_full_scope(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            def git(*args):
                return subprocess.run(['git', '-C', directory, *args], check=True, capture_output=True,
                                      env={**os.environ, 'GIT_AUTHOR_NAME': 'Test', 'GIT_AUTHOR_EMAIL': 'test@example.com',
                                           'GIT_COMMITTER_NAME': 'Test', 'GIT_COMMITTER_EMAIL': 'test@example.com'})
            git('init')
            (root / 'src').mkdir()
            (root / 'src/old.py').write_text('retained content')
            git('add', '.')
            git('commit', '-m', 'base')
            (root / '.zipper-runner').mkdir()
            git('mv', 'src/old.py', '.zipper-runner/moved.py')
            result = subprocess.run([sys.executable, str(SCOPE), '--staged'], cwd=root,
                                    text=True, capture_output=True, check=True)
            self.assertIn('only_runner=false', result.stdout)

    def test_failed_diff_cannot_produce_a_skip(self):
        result = subprocess.run([sys.executable, str(SCOPE), '--base', 'missing-ref'], cwd=ROOT,
                                text=True, capture_output=True)
        self.assertNotEqual(result.returncode, 0)
        self.assertNotIn('=true', result.stdout)

    def test_hook_ci_classification_includes_perf_measure_and_excludes_product_and_runner(self):
        for paths, expected in [
            ([], False),
            (['tests/test-perf-measure.sh'], True),
            (['tests/test-perf-measure.bat', 'README.md'], True),
            (['tests/perf/measure.sh'], True),
            (['.github/workflows/ci.yml', 'dev.sh'], True),
            (['README.md'], False),
            (['.zipper-runner/runner.py'], False),
            (['tests/test-perf-measure.sh', '.zipper-runner/runner.py'], False),
            (['tests/test-perf-measure.sh', 'src/Program.cs'], False),
            (['tests/run-tests.sh'], False),
        ]:
            with self.subTest(paths=paths):
                result = subprocess.run([sys.executable, str(SCOPE)], input='\0'.join(paths),
                                        text=True, capture_output=True, check=True)
                self.assertIn('only_hook_ci=' + str(expected).lower(), result.stdout)

    def test_hooks_do_not_duplicate_inline_ci_matched_regex(self):
        for hook_name in ('pre-commit', 'pre-push'):
            content = (ROOT / '.github/hooks' / hook_name).read_text(encoding='utf-8')
            self.assertNotIn(
                'CI_MATCHED=',
                content,
                f'.github/hooks/{hook_name} must classify hook CI scope via .github/scripts/change-scope.py (only_hook_ci=true) instead of duplicating a regex.',
            )


class BoundedCheckTests(unittest.TestCase):
    def test_keeps_full_log_and_nonzero_exit_without_dumping_large_lines(self):
        with tempfile.TemporaryDirectory() as directory:
            log = Path(directory) / 'check.log'
            result = subprocess.run([sys.executable, str(CHECK), '--log', str(log), '--', sys.executable,
                                     '-c', 'print("x" * 100000); print("FAIL: actual failure"); raise SystemExit(7)'],
                                    text=True, capture_output=True)
            self.assertEqual(result.returncode, 7)
            self.assertGreater(log.stat().st_size, 100000)
            self.assertLess(len(result.stdout), 12000)
            self.assertIn('FAIL: actual failure', result.stdout)
            self.assertIn('exit_status=7', result.stdout)

    def test_nonzero_without_marker_still_shows_full_20_line_tail(self):
        with tempfile.TemporaryDirectory() as directory:
            log = Path(directory) / 'check.log'
            result = subprocess.run([sys.executable, str(CHECK), '--log', str(log), '--', sys.executable,
                                     '-c', '[print(f"line-{i}") for i in range(25)]; raise SystemExit(2)'],
                                    text=True, capture_output=True)
            self.assertEqual(result.returncode, 2)
            self.assertIn('line-5', result.stdout)
            self.assertIn('line-24', result.stdout)

    def test_reports_early_failure_even_when_cleanup_fills_tail(self):
        with tempfile.TemporaryDirectory() as directory:
            result = subprocess.run([sys.executable, str(CHECK), '--log', str(Path(directory) / 'check.log'),
                                     '--', sys.executable, '-c',
                                     'print("FAIL: early failure"); [print("cleanup") for _ in range(100)]; raise SystemExit(3)'],
                                    text=True, capture_output=True)
            self.assertEqual(result.returncode, 3)
            self.assertIn('FAIL: early failure', result.stdout)
            self.assertLessEqual(len(result.stdout.splitlines()), 21)


class HookFixture:
    @contextmanager
    def fixture(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory) / 'repo'
            root.mkdir()
            env = {**os.environ, 'GIT_AUTHOR_NAME': 'Test', 'GIT_AUTHOR_EMAIL': 'test@example.com',
                   'GIT_COMMITTER_NAME': 'Test', 'GIT_COMMITTER_EMAIL': 'test@example.com',
                   'GIT_CONFIG_GLOBAL': os.devnull, 'GIT_CONFIG_NOSYSTEM': '1',
                   'PYTHONUTF8': '1'}
            def git(*args):
                return subprocess.run(['git', *args], cwd=root, env=env, check=True, capture_output=True)
            git('init', '-b', 'main')
            git('config', 'core.hooksPath', os.devnull)
            (root / '.github/scripts').mkdir(parents=True)
            for script in (SCOPE, CHECK):
                shutil.copy(script, root / '.github/scripts' / script.name)
            shutil.copy(ROOT / 'dev.sh', root / 'dev.sh')
            (root / 'src/Zipper.Tests').mkdir(parents=True)
            (root / 'src/Zipper.Tests/Zipper.Tests.csproj').write_text('<Project />')
            (root / 'src/Foo.cs').write_text('class Foo {}')
            suite = root / '.zipper-runner/tests'
            suite.mkdir(parents=True)
            (root / '.zipper-runner/input.txt').write_text('expected')
            (root / '.zipper-runner/AGENT_PREFERENCES.md').write_text('baseline')
            (suite / 'test_outcome.py').write_text('import pathlib, unittest\nclass Outcome(unittest.TestCase):\n    def test_file(self):\n        self.assertEqual(pathlib.Path(".zipper-runner/input.txt").read_text(), "expected")\n')
            (root / 'tests').mkdir()
            for script in ('run-mutation-smoke.sh', 'run-e2e-basic.sh'):
                (root / 'tests' / script).write_text('#!/bin/sh\nexit 0\n')
            git('add', '.')
            git('commit', '-m', 'test: base')
            base = git('rev-parse', 'HEAD').stdout.decode().strip()
            git('update-ref', 'refs/remotes/origin/main', base)
            binary = Path(directory) / 'bin'
            binary.mkdir()
            dotnet = binary / 'dotnet'
            dotnet.write_bytes(b'#!/bin/sh\nprintf "%s\\n" "$*" >> "$DOTNET_CALLS"\n')
            dotnet.chmod(0o755)
            calls = Path(directory) / 'dotnet-calls'
            env.update(PATH=str(binary) + os.pathsep + env['PATH'], DOTNET_CALLS=str(calls))
            yield root, env, git, calls, base

    def push(self, root, env, head, base, extra=False):
        refs = f'refs/heads/main {head} refs/heads/main {base}\n'
        if extra:
            refs += f'refs/heads/copy {head} refs/heads/copy {base}\n'
        return subprocess.run([BASH, (ROOT / '.github/hooks/pre-push').as_posix()], cwd=root, env=env,
                              input=refs, text=True, encoding='utf-8', capture_output=True)


@unittest.skipIf(os.name == 'nt' or BASH is None, 'POSIX hook boundary')
class RunnerHookTests(HookFixture, unittest.TestCase):
    def test_whitespace_failure_precedes_dotnet(self):
        with self.fixture() as (root, env, git, calls, _):
            (root / 'README.md').write_text('bad trailing space \n')
            git('add', 'README.md')
            result = subprocess.run(['bash', str(ROOT / '.github/hooks/pre-commit')],
                                    cwd=root, env=env, text=True, capture_output=True)
            self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
            self.assertIn('trailing whitespace', result.stdout + result.stderr)
            self.assertFalse(calls.exists(), 'cheap checks must fail before SDK work')

    def test_precommit_test_scoping_does_not_fire_for_helpers_or_config_files(self):
        cases = [
            ('shared test helper', {'src/Zipper.Tests/TestHelpers/SharedHelper.cs': 'class SharedHelper {}\n'}),
            ('config alongside test', {
                'src/Zipper.Tests/FooTests.cs': 'class FooTests {}\n',
                '.editorconfig': 'root = true\n',
            }),
        ]
        for label, files in cases:
            with self.subTest(case=label), self.fixture() as (root, env, git, calls, _):
                for rel, content in files.items():
                    target = root / rel
                    target.parent.mkdir(parents=True, exist_ok=True)
                    target.write_text(content)
                git('add', *files.keys())
                result = subprocess.run(['bash', str(ROOT / '.github/hooks/pre-commit')],
                                        cwd=root, env=env, text=True, capture_output=True)
                self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
                test_calls = [line for line in calls.read_text().splitlines() if line.startswith('test ')]
                self.assertTrue(test_calls, 'expected dotnet test invocation')
                self.assertNotIn('--filter', test_calls[0], f'{label} must not scope unit tests: {test_calls[0]}')
                pending = (root / '.git/zipper-hooks/pre-commit.pending').read_text()
                self.assertIn('scope=full', pending)

    def test_precommit_pure_test_class_change_scopes_safely_and_does_not_record_full_scope(self):
        with self.fixture() as (root, env, git, calls, base):
            test_file = root / 'src/Zipper.Tests/FooTests.cs'
            test_file.write_text('class FooTests {}\n')
            git('add', 'src/Zipper.Tests/FooTests.cs')
            result = subprocess.run(['bash', str(ROOT / '.github/hooks/pre-commit')],
                                    cwd=root, env=env, text=True, capture_output=True)
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
            test_calls = [line for line in calls.read_text().splitlines() if line.startswith('test ')]
            self.assertEqual(len(test_calls), 1, test_calls)
            self.assertIn('--filter', test_calls[0])
            for expected in ('FullyQualifiedName~FooTests', 'FullyQualifiedName~AgentTextPolicyTests',
                             'FullyQualifiedName~PropertyTestConventionsTests'):
                self.assertIn(expected, test_calls[0])
            pending = (root / '.git/zipper-hooks/pre-commit.pending').read_text()
            self.assertIn('scope=scoped-tests', pending)
            self.assertNotIn('scope=full', pending)

            # Promote sentinel via commit + post-commit, then prove pre-push still runs unscoped unit tests.
            git('commit', '-m', 'test: pure test class edit')
            post_commit = subprocess.run(['bash', str(ROOT / '.github/hooks/post-commit')],
                                         cwd=root, env=env, text=True, capture_output=True)
            self.assertEqual(post_commit.returncode, 0, post_commit.stdout + post_commit.stderr)
            calls.unlink()
            head = git('rev-parse', 'HEAD').stdout.decode().strip()
            push_result = self.push(root, env, head, base)
            self.assertEqual(push_result.returncode, 0, push_result.stdout + push_result.stderr)
            push_test_calls = [line for line in calls.read_text().splitlines() if line.startswith('test ')]
            self.assertTrue(push_test_calls, 'pre-push must still run full unit tests after scoped pre-commit')
            self.assertNotIn('--filter', push_test_calls[0])

    def test_broken_workflow_fails_before_dotnet(self):
        with self.fixture() as (root, env, git, calls, _):
            shutil.copytree(ROOT / '.github', root / '.github', dirs_exist_ok=True)
            shutil.copy(ROOT / 'tests/test-unified-workflow.sh', root / 'tests')
            git('add', '.github', 'tests')
            git('commit', '-m', 'test: workflow baseline')
            workflow = root / '.github/workflows/ci.yml'
            text = workflow.read_text()
            start = text.index('  build-and-test:\n')
            workflow.write_text(text[:start] + text[start:].replace('      matrix:', '      removed_matrix:', 1))
            git('add', '.github/workflows/ci.yml')
            result = subprocess.run(['bash', str(ROOT / '.github/hooks/pre-commit')],
                                    cwd=root, env=env, text=True, capture_output=True)
            self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
            self.assertIn('missing matrix strategy', result.stdout + result.stderr)
            self.assertFalse(calls.exists(), 'native workflow checks must precede SDK work')

    @unittest.skipUnless(shutil.which('dotnet'), 'requires .NET SDK')
    def test_hooks_refresh_stale_native_sdk_assets(self):
        version = subprocess.run(['dotnet', '--version'], capture_output=True, text=True)
        if version.returncode or int(version.stdout.split('.')[0]) < 10:
            self.skipTest('requires .NET 10 SDK')
        project_text = ('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
                        '<TargetFramework>net10.0</TargetFramework>'
                        '<EnableDefaultCompileItems>false</EnableDefaultCompileItems>'
                        '</PropertyGroup></Project>')
        for mode in ('commit', 'push'):
            with self.subTest(mode=mode), self.fixture() as (root, env, git, _, _):
                env = {**env, 'PATH': os.environ['PATH']}
                project = root / 'src/Zipper.Tests/Zipper.Tests.csproj'
                project.write_text(project_text)
                subprocess.run(['dotnet', 'restore', str(project), '--ignore-failed-sources'],
                               cwd=root, env=env, check=True, capture_output=True)
                library = root / 'src/Library'
                library.mkdir()
                (library / 'Library.csproj').write_text(project_text)
                project.write_text(project_text.replace('</Project>',
                    '<ItemGroup><ProjectReference Include="../Library/Library.csproj" /></ItemGroup></Project>'))
                git('add', 'src')
                git('commit', '-m', 'test: updated project with old restore assets')
                base = git('rev-parse', 'HEAD').stdout.decode().strip()
                git('update-ref', 'refs/remotes/origin/main', base)
                (root / 'README.md').write_text('documentation change\n')
                git('add', 'README.md')
                if mode == 'commit':
                    result = subprocess.run(['bash', str(ROOT / '.github/hooks/pre-commit')],
                                            cwd=root, env=env, text=True, capture_output=True)
                else:
                    git('commit', '-m', 'docs: change')
                    head = git('rev-parse', 'HEAD').stdout.decode().strip()
                    result = self.push(root, env, head, base)
                self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
                assets = json.loads((project.parent / 'obj/project.assets.json').read_text())
                self.assertIn('Library/1.0.0', assets['libraries'], 'restore must refresh the changed graph')

    def test_runner_only_commit_and_failure_run_real_runner_suite(self):
        for fail in (False, True):
            with self.subTest(fail=fail), self.fixture() as (root, env, git, calls, _):
                (root / '.zipper-runner/input.txt').write_text('unexpected' if fail else 'expected change')
                # A passing fixture reads the actual committed data file.
                if not fail:
                    (root / '.zipper-runner/input.txt').write_text('expected')
                pref = root / '.zipper-runner/AGENT_PREFERENCES.md'
                pref.write_text('changed')
                git('add', '.zipper-runner')
                result = subprocess.run(['bash', str(ROOT / '.github/hooks/pre-commit')], cwd=root,
                                        env=env, text=True, capture_output=True)
                self.assertEqual(result.returncode, 1 if fail else 0, result.stdout + result.stderr)
                self.assertIn('Ran 1 test', result.stdout)
                self.assertTrue(all('--filter FullyQualifiedName~DocsDriftTests' in line for line in calls.read_text().splitlines()))

    def test_runner_receipt_cannot_depend_on_untracked_helper(self):
        with self.fixture() as (root, env, git, _, _):
            test = root / '.zipper-runner/tests/test_outcome.py'
            test.write_text('import unittest\nclass Outcome(unittest.TestCase):\n    def test_dependency(self):\n        from unstaged_dependency import VALUE\n        self.assertEqual(VALUE, 7)\n')
            helper = root / '.zipper-runner/tests/unstaged_dependency.py'
            helper.write_text('VALUE = 7\n')
            git('add', '.zipper-runner/tests/test_outcome.py')
            result = subprocess.run(['bash', str(ROOT / '.github/hooks/pre-commit')], cwd=root,
                                    env=env, text=True, capture_output=True)
            self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
            self.assertIn('ModuleNotFoundError', result.stdout + result.stderr)
            self.assertTrue(helper.exists(), 'unstaged work must be restored after failed validation')
            self.assertFalse((root / '.git/zipper-hooks/pre-commit.pending').exists())

    def test_precommit_product_to_docs_rename_keeps_product_checks(self):
        with self.fixture() as (root, env, git, calls, _):
            (root / 'docs').mkdir()
            git('mv', 'src/Foo.cs', 'docs/Foo.md')
            result = subprocess.run(['bash', str(ROOT / '.github/hooks/pre-commit')], cwd=root,
                                    env=env, text=True, capture_output=True)
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
            self.assertTrue(any('--filter' not in line for line in calls.read_text().splitlines()))

    def test_prepush_runtime_preferences_and_runner_failure(self):
        for fail in (False, True):
            with self.subTest(fail=fail), self.fixture() as (root, env, git, calls, base):
                (root / '.zipper-runner/AGENT_PREFERENCES.md').write_text('changed')
                shutil.copy(ROOT / '.zipper-runner/run-tests.sh', root / '.zipper-runner/run-tests.sh')
                if fail:
                    (root / '.zipper-runner/input.txt').write_text('unexpected')
                git('add', '.zipper-runner')
                git('commit', '-m', 'test: runner change')
                head = git('rev-parse', 'HEAD').stdout.decode().strip()
                result = self.push(root, env, head, base)
                self.assertEqual(result.returncode, 1 if fail else 0, result.stdout + result.stderr)
                self.assertIn('Ran 1 test', result.stdout)
                self.assertTrue(all('--filter FullyQualifiedName~DocsDriftTests' in line for line in calls.read_text().splitlines()))

    def test_docs_followup_reuses_drift_but_runs_outstanding_runner_checks(self):
        with self.fixture() as (root, env, git, calls, base):
            (root / '.zipper-runner/input.txt').write_text('unexpected')
            git('commit', '-am', 'runner change')
            (root / 'README.md').write_text('follow-up')
            git('add', 'README.md')
            subprocess.run([BASH, str(ROOT / '.github/hooks/pre-commit')], cwd=root, env=env, check=True)
            git('commit', '-m', 'docs follow-up')
            subprocess.run([BASH, str(ROOT / '.github/hooks/post-commit')], cwd=root, env=env, check=True)
            before = calls.read_text()
            result = self.push(root, env, git('rev-parse', 'HEAD').stdout.decode().strip(), base)
            self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
            self.assertIn('test_file', result.stdout)
            self.assertEqual(calls.read_text(), before)

    def test_runner_marker_reused_only_for_complete_runner_scope(self):
        for mixed in (False, True):
            with self.subTest(mixed=mixed), self.fixture() as (root, env, git, calls, base):
                if mixed:
                    (root / 'src/Foo.cs').write_text('class Foo { int Value; }')
                    git('add', 'src/Foo.cs')
                    git('commit', '-m', 'test: product change')
                (root / '.zipper-runner/AGENT_PREFERENCES.md').write_text('changed')
                git('add', '.zipper-runner')
                checked = subprocess.run(['bash', str(ROOT / '.github/hooks/pre-commit')], cwd=root,
                                         env=env, text=True, capture_output=True)
                self.assertEqual(checked.returncode, 0, checked.stdout + checked.stderr)
                git('commit', '-m', 'test: runner change')
                subprocess.run(['bash', str(ROOT / '.github/hooks/post-commit')], cwd=root, env=env, check=True)
                self.assertIn('scope=runner', (root / '.git/zipper-hooks/pre-commit.ok').read_text())
                head = git('rev-parse', 'HEAD').stdout.decode().strip()
                git('branch', 'copy', head)
                before = calls.read_text()
                result = self.push(root, env, head, base, extra=True)
                self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
                if mixed:
                    self.assertTrue(any('--filter' not in line for line in calls.read_text().splitlines()))
                else:
                    self.assertEqual(calls.read_text(), before)
                    self.assertIn('skipping duplicate checks', result.stdout)
                    self.assertNotIn('Ran 1 test', result.stdout)

    def test_failed_base_diff_cannot_enable_partial_runner_scope(self):
        with self.fixture() as (root, env, git, calls, base):
            old_tree = git('rev-parse', base + '^{tree}').stdout.decode().strip()
            (root / 'src/Foo.cs').write_text('class Foo { int Value; }')
            git('add', 'src/Foo.cs')
            git('commit', '-m', 'test: product change')
            head = git('rev-parse', 'HEAD').stdout.decode().strip()
            (root / '.zipper-runner/AGENT_PREFERENCES.md').write_text('working change')
            (root / '.git/objects' / old_tree[:2] / old_tree[2:]).unlink()
            result = self.push(root, env, head, base)
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
            self.assertTrue(any('--filter' not in line for line in calls.read_text().splitlines()))

    def test_dev_keeps_rename_sources_and_fails_on_unrelated_base(self):
        with self.fixture() as (root, env, git, _, base):
            git('mv', 'src/Foo.cs', '.zipper-runner/Foo.cs')
            result = subprocess.run(['bash', 'dev.sh', '--dry-run', '--base', base], cwd=root,
                                    env=env, text=True, capture_output=True)
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
            self.assertIn('Run unit + property tests', result.stdout)
            self.assertIn('Run zipper-runner tests', result.stdout)
            tree = git('rev-parse', 'HEAD^{tree}').stdout.decode().strip()
            unrelated = git('commit-tree', tree, '-m', 'unrelated').stdout.decode().strip()
            result = subprocess.run(['bash', 'dev.sh', '--dry-run', '--base', unrelated], cwd=root,
                                    env=env, text=True, capture_output=True)
            self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)

    def test_dev_mixed_runtime_preferences_still_select_runner_tests(self):
        result = subprocess.run(['bash', str(ROOT / 'dev.sh'), '--dry-run', '--files',
                                 '.zipper-runner/AGENT_PREFERENCES.md,.github/workflows/pr.yml'],
                                cwd=ROOT, text=True, capture_output=True)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertIn('Run zipper-runner tests', result.stdout)
        self.assertIn('Run CI workflow contract tests', result.stdout)


class AgentInstructionsTests(unittest.TestCase):
    def test_entrypoint_stays_small_and_relative_pointers_resolve(self):
        import re
        text = (ROOT / 'AGENTS.md').read_text()
        self.assertLessEqual(len(text.splitlines()), 150)
        for target in re.findall(r'\]\(([^)]+)\)', text):
            if not target.startswith(('http:', 'https:', '#', '/')):
                self.assertTrue((ROOT / target.split('#')[0]).exists(), target)


class RunnerWorkflowGraphTests(unittest.TestCase):
    @unittest.skipIf(os.name == "nt", "runner modules require a POSIX host")
    def test_runner_shards_run_all_modules_and_surface_failures(self):
        with tempfile.TemporaryDirectory() as directory:
            runner = Path(directory) / ".zipper-runner"
            suite = runner / "tests"
            suite.mkdir(parents=True)
            script = runner / "run-tests.sh"
            shutil.copyfile(ROOT / ".zipper-runner/run-tests.sh", script)
            for name in ("bad", "good"):
                (suite / f"test_{name}.py").write_text(
                    "import unittest\nfrom pathlib import Path\n"
                    "class Check(unittest.TestCase):\n"
                    "    def test_run(self):\n"
                    f"        Path('{name}').touch()\n"
                    f"        self.assertEqual('{name}', 'good')\n")
            result = subprocess.run(["bash", str(script)], capture_output=True, text=True, timeout=30)
            self.assertNotEqual(result.returncode, 0)
            self.assertIn("AssertionError", result.stderr)
            for name in ("bad", "good"):
                self.assertTrue((Path(directory) / name).exists())

    def test_runner_only_keeps_static_runner_and_helper_jobs_enabled(self):
        import re
        text = (ROOT / '.github/workflows/ci.yml').read_text()
        def job(name):
            match = re.search(r'(?ms)^  ' + re.escape(name) + r':\n.*?(?=^  [a-z0-9-]+:|\Z)', text)
            self.assertIsNotNone(match, name)
            return match.group(0)
        for name in ('lint', 'runner-tests', 'golden-tests'):
            self.assertNotRegex(job(name), r'(?m)^    if:', name)
        for name in ('version-metadata', 'build-and-test', 'dotnet-format'):
            self.assertIn('if: ${{ !inputs.runner_only && !inputs.scripts_only }}', job(name))
        self.assertIn("""suite: ${{ fromJSON(inputs.include_macos && '["both"]' || '["runner","ci"]') }}""",
                      job('runner-tests'))
        for name, command, suite in [('lint', 'actionlint-action@', None),
                                     ('runner-tests', 'bash .zipper-runner/run-tests.sh 2>&1', 'runner'),
                                     ('runner-tests', 'bash .zipper-runner/run-tests.sh tests/ci', 'ci')]:
            steps = re.split(r'(?m)(?=^      - )', job(name))
            selected = [step for step in steps if command in step]
            self.assertEqual(len(selected), 1)
            conditions = re.findall(r'(?m)^(?:      - |        )if: (.*)$', selected[0])
            expected = [f"matrix.suite == 'both' || matrix.suite == '{suite}'"] if suite else []
            self.assertEqual(conditions, expected)
        for option_name in ('runner_only', 'scripts_only'):
            option = re.search(rf'(?ms)^      {option_name}:\n(.*?)(?=^      [a-z_]+:)', text)
            self.assertIsNotNone(option, option_name)
            self.assertIn('type: boolean', option.group(1))
            self.assertIn('default: false', option.group(1))
        pr = (ROOT / '.github/workflows/pr.yml').read_text()
        self.assertIn("runner_only: ${{ needs.docs-only.outputs.only_runner == 'true' }}", pr)
        self.assertIn("scripts_only: ${{ needs.docs-only.outputs.only_ci_scripts == 'true' }}", pr)


@unittest.skipIf(BASH is None, "requires Git Bash")
class HookInstallationCanaryTests(HookFixture, unittest.TestCase):
    def test_runner_gates_isolate_git_fixture_environment(self):
        for mode in ('commit', 'push'):
            with self.subTest(mode=mode), self.fixture() as (root, env, git, calls, base):
                work = root
                if mode == 'commit':
                    work = root.parent / 'linked'
                    git('worktree', 'add', '-b', 'runner-check', str(work))
                test = work / '.zipper-runner/tests/test_outcome.py'
                test.write_bytes((
                    'import os, pathlib, subprocess, tempfile, unittest\n'
                    'class Outcome(unittest.TestCase):\n'
                    '    def test_git_fixture(self):\n'
                    '        pathlib.Path(".canary-executed").write_text("verified")\n'
                    '        for name in ("GIT_DIR", "GIT_INDEX_FILE", "GIT_WORK_TREE", "GIT_COMMON_DIR"):\n'
                    '            self.assertNotIn(name, os.environ)\n'
                    '        with tempfile.TemporaryDirectory() as directory:\n'
                    '            subprocess.run(["git", "init", "--bare", directory], check=True, capture_output=True)\n'
                    '            result = subprocess.check_output(["git", "--git-dir", directory, "rev-parse", "--is-bare-repository"], text=True)\n'
                    '            self.assertEqual(result.strip(), "true")\n').encode('utf-8'))
                subprocess.run(['git', 'add', '.zipper-runner'], cwd=work, env=env, check=True)
                expected = subprocess.check_output(['git', 'write-tree'], cwd=work, env=env).strip()
                if mode == 'commit':
                    hooks = root / '.git/hooks'
                    for name in ('pre-commit', 'post-commit', 'pre-push'):
                        hook = hooks / name
                        shutil.copy(ROOT / '.github/hooks' / name, hook)
                        hook.chmod(0o755)
                    git('config', 'core.hooksPath', str(hooks))
                    config = (root / '.git/config').read_bytes()
                    result = subprocess.run(['git', 'commit', '-m', 'test: linked runner gate'],
                                            cwd=work, env=env, text=True, encoding='utf-8', capture_output=True)
                else:
                    git('commit', '-m', 'test: runner gate')
                    head = git('rev-parse', 'HEAD').stdout.decode().strip()
                    hook_env = {**env, 'GIT_DIR': str(root / '.git'),
                                'GIT_INDEX_FILE': str(root / '.git/index'),
                                'GIT_COMMON_DIR': str(root / '.git'), 'GIT_WORK_TREE': str(root)}
                    config = (root / '.git/config').read_bytes()
                    result = self.push(root, hook_env, head, base)
                self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
                self.assertEqual((work / '.canary-executed').read_text(), 'verified')
                self.assertTrue(calls.exists(), 'the SDK gate must also run')
                self.assertEqual(git('config', '--get', 'core.bare').stdout.strip(), b'false')
                actual = subprocess.check_output(['git', 'rev-parse', 'HEAD^{tree}'], cwd=work, env=env).strip()
                self.assertEqual(actual, expected, 'fixture Git must preserve the committed snapshot')
                self.assertEqual(subprocess.check_output(['git', 'write-tree'], cwd=work, env=env).strip(), expected)
                self.assertEqual((root / '.git/config').read_bytes(), config)
                if mode == 'commit':
                    marker = subprocess.check_output(['git', 'rev-parse', '--git-path', 'zipper-hooks/pre-commit.ok'], cwd=work, env=env, text=True).strip()
                    receipt = (work / marker).read_text()
                    self.assertIn('scope=runner', receipt)
                    head = subprocess.check_output(['git', 'rev-parse', 'HEAD'], cwd=work, env=env, text=True).strip()
                    self.assertIn('head=' + head, receipt)
