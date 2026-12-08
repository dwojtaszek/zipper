"""Regression tests ensuring runner test repos are isolated from host Git config."""

from __future__ import annotations

import ast
import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

_TESTS_DIR = Path(__file__).resolve().parent
if str(_TESTS_DIR) not in sys.path:
    sys.path.insert(0, str(_TESTS_DIR))

import gitenv  # noqa: E402, F401


def _invokes_git_subprocess(tree: ast.AST) -> bool:
    for node in ast.walk(tree):
        if not isinstance(node, ast.Call):
            continue
        func = node.func
        if not (
            isinstance(func, ast.Attribute)
            and isinstance(func.value, ast.Name)
            and func.value.id == "subprocess"
            and func.attr in {"run", "Popen", "check_call", "check_output", "call"}
        ):
            continue
        if not node.args:
            continue
        first_arg = node.args[0]
        if isinstance(first_arg, (ast.List, ast.Tuple)) and first_arg.elts:
            head = first_arg.elts[0]
            if isinstance(head, ast.Constant) and head.value == "git":
                return True
    return False


def _imports_gitenv(tree: ast.AST) -> bool:
    for node in ast.walk(tree):
        if isinstance(node, ast.Import):
            if any(alias.name == "gitenv" for alias in node.names):
                return True
        elif isinstance(node, ast.ImportFrom):
            if node.module == "gitenv":
                return True
    return False


class GitEnvIsolationTests(unittest.TestCase):
    def test_gitenv_isolates_fixture_commits_from_host_gpgsign_config(self):
        with tempfile.TemporaryDirectory(prefix="zipper-gitenv-iso-") as tmp:
            tmp_path = Path(tmp)
            host_gitconfig = tmp_path / "host.gitconfig"
            host_gitconfig.write_text(
                "[commit]\n\tgpgsign = true\n[gpg]\n\tprogram = /nonexistent-zipper-test-signer\n",
                encoding="utf-8",
            )
            repo = tmp_path / "repo"
            env = dict(os.environ)
            env["GIT_CONFIG_GLOBAL"] = str(host_gitconfig)
            env.pop("GIT_CONFIG_NOSYSTEM", None)
            script = (
                f"import subprocess, sys; "
                f"sys.path.insert(0, {str(_TESTS_DIR)!r}); "
                f"import gitenv; "
                f"subprocess.run(['git', 'init', '-q', '-b', 'main', {str(repo)!r}], check=True); "
                f"subprocess.run(['git', '-C', {str(repo)!r}, 'commit', '-q', '--allow-empty', '-m', 'test'], check=True)"
            )
            res = subprocess.run([sys.executable, "-c", script], env=env, capture_output=True, text=True, check=False)
            self.assertEqual(
                res.returncode,
                0,
                f"Importing gitenv must isolate fixture git commits from host GIT_CONFIG_GLOBAL (commit.gpgsign):\n"
                f"stdout={res.stdout}\nstderr={res.stderr}",
            )

    def test_every_git_invoking_runner_test_imports_gitenv(self):
        missing = []
        for path in sorted(_TESTS_DIR.glob("test_*.py")):
            tree = ast.parse(path.read_text(encoding="utf-8"), filename=str(path))
            if _invokes_git_subprocess(tree) and not _imports_gitenv(tree):
                missing.append(path.name)
        self.assertEqual(
            missing,
            [],
            "Runner tests that invoke git subprocesses must `import gitenv` so fixture commits are isolated "
            f"from host identity and ~/.gitconfig (commit.gpgsign): {missing}",
        )
