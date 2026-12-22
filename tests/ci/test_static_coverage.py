#!/usr/bin/env python3
"""Contract tests ensuring every tracked C# project and Python file is covered by static gates."""

from pathlib import Path
import re
import subprocess
import tomllib
import unittest
import uuid

ROOT = Path(__file__).resolve().parents[2]


def _glob_full_match(path: str, pattern: str) -> bool:
    """Match a relative POSIX path against a ruff include glob.

    ``PurePosixPath.full_match`` needs Python 3.13. This helper keeps the
    contract test runnable on 3.12 (``**`` is recursive, including zero
    extra directories, matching ruff's include globs).
    """
    parts: list[str] = ["^"]
    i = 0
    while i < len(pattern):
        if pattern.startswith("**/", i):
            parts.append("(?:.*/)?")
            i += 3
        elif pattern.startswith("**", i):
            parts.append(".*")
            i += 2
        elif pattern[i] == "*":
            parts.append("[^/]*")
            i += 1
        elif pattern[i] == "?":
            parts.append("[^/]")
            i += 1
        else:
            parts.append(re.escape(pattern[i]))
            i += 1
    parts.append("$")
    return re.match("".join(parts), path) is not None


def _git_ls_files(*patterns: str) -> list[str]:
    result = subprocess.run(
        ["git", "ls-files", *patterns],
        cwd=ROOT,
        check=True,
        capture_output=True,
        text=True,
    )
    return [line.strip() for line in result.stdout.splitlines() if line.strip()]


class StaticCoverageContractTests(unittest.TestCase):
    def test_glob_full_match_treats_doublestar_as_zero_or_more_directories(self) -> None:
        self.assertTrue(_glob_full_match(".github/scripts/release.py", ".github/scripts/**/*.py"))
        self.assertTrue(_glob_full_match(".github/scripts/nested/a.py", ".github/scripts/**/*.py"))
        self.assertFalse(_glob_full_match("src/foo.py", "tools/**/*.py"))

    def test_all_tracked_python_files_are_covered_by_ruff(self) -> None:
        ruff_config = tomllib.loads((ROOT / "ruff.toml").read_text(encoding="utf-8"))
        include_patterns: list[str] = ruff_config.get("include", [])
        self.assertTrue(include_patterns, "ruff.toml must declare non-empty include patterns")

        uncovered = [
            rel_path
            for rel_path in _git_ls_files("*.py")
            if not any(_glob_full_match(rel_path, pattern) for pattern in include_patterns)
        ]
        self.assertEqual(
            uncovered,
            [],
            f"Tracked Python files are outside ruff.toml include scope: {uncovered}",
        )

    def test_all_tracked_csproj_files_are_in_solution(self) -> None:
        sln_text = (ROOT / "zipper.sln").read_text(encoding="utf-8").replace("\\", "/")
        missing = [
            rel_path
            for rel_path in _git_ls_files("*.csproj")
            if f'"{rel_path}"' not in sln_text
        ]
        self.assertEqual(
            missing,
            [],
            f"Tracked .csproj files are not in zipper.sln (missed by build/format gates): {missing}",
        )

    def test_solution_project_guids_are_valid_and_mapped(self) -> None:
        sln_text = (ROOT / "zipper.sln").read_text(encoding="utf-8")
        project_entries = re.findall(
            r'^Project\("[^"]+"\)\s*=\s*"([^"]+)",\s*"[^"]+\.csproj",\s*"\{([^}]+)\}"',
            sln_text,
            flags=re.MULTILINE,
        )
        self.assertTrue(project_entries, "No .csproj entries found in zipper.sln")

        for name, raw_guid in project_entries:
            try:
                uuid.UUID(raw_guid)
            except ValueError as exc:
                self.fail(f"Project {name} in zipper.sln has invalid GUID {{{raw_guid}}}: {exc}")
            for config in ("Debug|Any CPU", "Release|Any CPU"):
                expected_line = f"{{{raw_guid}}}.{config}.Build.0 = {config}"
                self.assertIn(
                    expected_line,
                    sln_text,
                    f"Project {name} missing {config} build mapping in zipper.sln",
                )


if __name__ == "__main__":
    unittest.main()
