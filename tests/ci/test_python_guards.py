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


def find_raw_control_char_violations(source: str, filename: str) -> list[str]:
    """Return violations where a Python source file contains literal ASCII control bytes."""
    violations: list[str] = []
    # Split only on LF so Python's str.splitlines() does not strip vertical-tab/form-feed/
    # file-separator control bytes (\x0b, \x0c, \x1c-\x1e) before scanning.
    for lineno, line in enumerate(source.split("\n"), start=1):
        bad = sorted({f"0x{ord(ch):02x}" for ch in line if ord(ch) < 0x20 and ch not in ("\t", "\n", "\r")})
        if bad:
            violations.append(
                f"{filename}:{lineno}: contains literal ASCII control byte(s) {', '.join(bad)}. "
                "Use an explicit escape (e.g. '\\x14') or shared parser helper instead of raw control characters in source."
            )
    return violations


def find_handrolled_dat_parser_violations(source: str, filename: str) -> list[str]:
    """Return violations where conformance claim verifiers hand-roll Concordance DAT splitting."""
    tree = ast.parse(source, filename=filename)
    violations: list[str] = []
    for node in ast.walk(tree):
        if not isinstance(node, ast.Call):
            continue
        if not isinstance(node.func, ast.Attribute) or node.func.attr != "split":
            continue
        if node.args and isinstance(node.args[0], ast.Constant) and node.args[0].value == "\x14":
            violations.append(
                f"{filename}:{node.lineno}: hand-rolls Concordance DAT parsing with .split('\\x14'). "
                "Import dat() from suite_claims so quoting and ragged-row validation stay unified."
            )
    return violations


def _tracked_python_files() -> list[Path]:
    result = subprocess.run(
        ["git", "ls-files", "*.py"],
        cwd=ROOT,
        check=True,
        capture_output=True,
        text=True,
    )
    return [ROOT / raw.strip() for raw in result.stdout.splitlines() if raw.strip()]


def _tracked_non_test_python_files() -> list[Path]:
    files: list[Path] = []
    for path in _tracked_python_files():
        rel = path.relative_to(ROOT)
        if "tests" in rel.parts or path.name.startswith("test_"):
            continue
        files.append(path)
    return files


class PythonGuardsContractTests(unittest.TestCase):
    def test_all_tracked_urllib_handlers_catch_http_exception(self) -> None:
        violations: list[str] = []
        for path in _tracked_non_test_python_files():
            rel = path.relative_to(ROOT).as_posix()
            violations.extend(find_urllib_httpexception_violations(path.read_text(encoding="utf-8"), rel))
        self.assertEqual(violations, [], "\n".join(violations))

    def test_all_tracked_python_files_avoid_raw_control_bytes(self) -> None:
        violations: list[str] = []
        for path in _tracked_python_files():
            rel = path.relative_to(ROOT).as_posix()
            violations.extend(find_raw_control_char_violations(path.read_text(encoding="utf-8"), rel))
        self.assertEqual(violations, [], "\n".join(violations))

    def test_conformance_claim_modules_use_shared_dat_parser(self) -> None:
        violations: list[str] = []
        for path in sorted((ROOT / "tests" / "conformance").glob("*_claims.py")):
            if path.name.startswith("test_") or path.name == "suite_claims.py":
                continue
            rel = path.relative_to(ROOT).as_posix()
            violations.extend(find_handrolled_dat_parser_violations(path.read_text(encoding="utf-8"), rel))
        self.assertEqual(violations, [], "\n".join(violations))

    def test_guard_catches_raw_control_bytes_and_handrolled_dat_split(self) -> None:
        bad_control = "cols = line.split('\x14')\n"
        bad_line_sep_controls = "x = '\x0b\x0c\x1c\x1d\x1e'\n"
        good_escaped = "cols = line.split('\\x14')\n"
        good_shared = "from suite_claims import dat\nrows = dat(payload)\n"
        self.assertEqual(len(find_raw_control_char_violations(bad_control, "bad.py")), 1)
        line_sep_findings = find_raw_control_char_violations(bad_line_sep_controls, "bad_sep.py")
        self.assertEqual(len(line_sep_findings), 1)
        for code in ("0x0b", "0x0c", "0x1c", "0x1d", "0x1e"):
            self.assertIn(code, line_sep_findings[0])
        self.assertEqual(find_raw_control_char_violations(good_escaped, "good.py"), [])
        self.assertEqual(len(find_handrolled_dat_parser_violations(bad_control, "bad_claims.py")), 1)
        self.assertEqual(len(find_handrolled_dat_parser_violations(good_escaped, "bad_claims.py")), 1)
        self.assertEqual(find_handrolled_dat_parser_violations(good_shared, "good_claims.py"), [])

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
