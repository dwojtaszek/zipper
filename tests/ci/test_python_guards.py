#!/usr/bin/env python3
"""Static AST guards for recurring Python automation and runner defects."""

from __future__ import annotations

import ast
import subprocess
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
BROAD_CATCHES = frozenset({"Exception", "BaseException"})
NETWORK_CATCHES = frozenset({"URLError", "OSError", "TimeoutError"})


def _dotted_name(node: ast.AST) -> str | None:
    if isinstance(node, ast.Name):
        return node.id
    if isinstance(node, ast.Attribute):
        parent = _dotted_name(node.value)
        return f"{parent}.{node.attr}" if parent else node.attr
    return None


def _short_name(dotted: str) -> str:
    return dotted.rsplit(".", 1)[-1]


def _caught_exception_names(handlers: list[ast.ExceptHandler]) -> set[str]:
    caught: set[str] = set()
    for handler in handlers:
        if handler.type is None:
            caught.add("BaseException")
            continue
        nodes = handler.type.elts if isinstance(handler.type, ast.Tuple) else [handler.type]
        for node in nodes:
            name = _dotted_name(node)
            if name:
                caught.add(_short_name(name))
    return caught


def _body_calls_any(stmts: list[ast.stmt], target_names: set[str]) -> bool:
    for stmt in stmts:
        for node in ast.walk(stmt):
            if not isinstance(node, ast.Call):
                continue
            callee = _dotted_name(node.func)
            if callee and _short_name(callee) in target_names:
                return True
    return False


def _urlopen_helpers(tree: ast.AST) -> set[str]:
    targets = {"urlopen"}
    changed = True
    while changed:
        changed = False
        for node in ast.walk(tree):
            if isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef)) and node.name not in targets:
                if _body_calls_any(node.body, targets):
                    targets.add(node.name)
                    changed = True
    return targets


def find_urllib_httpexception_violations(source: str, filename: str) -> list[str]:
    """Return violations where urllib/URLError network handlers omit http.client.HTTPException."""
    tree = ast.parse(source, filename=filename)
    urlopen_callers = _urlopen_helpers(tree)
    violations: list[str] = []

    for node in ast.walk(tree):
        if not isinstance(node, ast.Try):
            continue
        caught = _caught_exception_names(node.handlers)
        if caught & BROAD_CATCHES or "HTTPException" in caught:
            continue
        catches_urlerror = "URLError" in caught
        wraps_urlopen_network = bool(caught & NETWORK_CATCHES) and _body_calls_any(node.body, urlopen_callers)
        if catches_urlerror or wraps_urlopen_network:
            violations.append(
                f"{filename}:{node.lineno}: urllib/URLError handler omits http.client.HTTPException. "
                "Catch http.client.HTTPException alongside URLError/OSError — HTTPException does not inherit from OSError."
            )

    return violations


def _tracked_non_test_python_files() -> list[Path]:
    result = subprocess.run(
        ["git", "ls-files", "*.py"],
        cwd=ROOT,
        check=True,
        capture_output=True,
        text=True,
    )
    files: list[Path] = []
    for raw in result.stdout.splitlines():
        rel = raw.strip()
        if not rel:
            continue
        parts = Path(rel).parts
        if "tests" in parts or Path(rel).name.startswith("test_"):
            continue
        files.append(ROOT / rel)
    return files


class PythonGuardsContractTests(unittest.TestCase):
    def test_all_tracked_urllib_handlers_catch_http_exception(self) -> None:
        violations: list[str] = []
        for path in _tracked_non_test_python_files():
            rel = path.relative_to(ROOT).as_posix()
            violations.extend(find_urllib_httpexception_violations(path.read_text(encoding="utf-8"), rel))
        self.assertEqual(violations, [], "\n".join(violations))

    def test_guard_catches_missing_http_exception_on_direct_and_helper_urlopen(self) -> None:
        direct_bad = """
import urllib.error, urllib.request
try:
    urllib.request.urlopen("https://example.com")
except (urllib.error.URLError, TimeoutError, OSError):
    pass
"""
        helper_bad = """
import urllib.request
def fetch(url):
    return urllib.request.urlopen(url)
try:
    fetch("https://example.com")
except (OSError, ValueError):
    pass
"""
        direct_good = """
import http.client, urllib.error, urllib.request
try:
    urllib.request.urlopen("https://example.com")
except (urllib.error.URLError, http.client.HTTPException, TimeoutError, OSError):
    pass
"""
        self.assertEqual(len(find_urllib_httpexception_violations(direct_bad, "direct.py")), 1)
        self.assertEqual(len(find_urllib_httpexception_violations(helper_bad, "helper.py")), 1)
        self.assertEqual(find_urllib_httpexception_violations(direct_good, "good.py"), [])


if __name__ == "__main__":
    unittest.main()
