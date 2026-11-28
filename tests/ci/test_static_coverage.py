#!/usr/bin/env python3
"""Contract tests ensuring every tracked C# project and Python file is covered by static gates."""

from pathlib import Path, PurePosixPath
import subprocess
import tomllib
import unittest

ROOT = Path(__file__).resolve().parents[2]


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
    def test_all_tracked_python_files_are_covered_by_ruff(self) -> None:
        ruff_config = tomllib.loads((ROOT / "ruff.toml").read_text(encoding="utf-8"))
        include_patterns: list[str] = ruff_config.get("include", [])
        self.assertTrue(include_patterns, "ruff.toml must declare non-empty include patterns")

        uncovered = [
            rel_path
            for rel_path in _git_ls_files("*.py")
            if not any(PurePosixPath(rel_path).full_match(pattern) for pattern in include_patterns)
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


if __name__ == "__main__":
    unittest.main()
