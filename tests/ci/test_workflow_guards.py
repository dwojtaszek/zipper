"""Workflow and action guard regressions for CI hardening (#1519)."""
from __future__ import annotations

import re
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
WORKFLOW_DIR = ROOT / ".github" / "workflows"


def read(path: Path) -> str:
    return path.read_text(encoding="utf-8")


def list_blocks(text: str, marker: str) -> list[str]:
    """Return every YAML list-item block (a step or job entry) containing marker."""
    lines = text.splitlines()
    blocks = []
    seen_starts = set()
    for index, line in enumerate(lines):
        if marker not in line:
            continue
        indent = len(line) - len(line.lstrip())
        start = None
        for back in range(index, -1, -1):
            candidate = lines[back]
            if not candidate.strip():
                continue
            candidate_indent = len(candidate) - len(candidate.lstrip())
            starts_item = candidate.lstrip().startswith("- ")
            if starts_item and (candidate_indent < indent or back == index):
                start = back
                break
        if start is None or start in seen_starts:
            continue
        seen_starts.add(start)
        block_indent = len(lines[start]) - len(lines[start].lstrip())
        block = [lines[start]]
        for following in lines[start + 1:]:
            if not following.strip():
                block.append(following)
                continue
            next_indent = len(following) - len(following.lstrip())
            if next_indent <= block_indent and following.lstrip().startswith("- "):
                break
            if next_indent < block_indent:
                break
            block.append(following)
        blocks.append("\n".join(block))
    return blocks


def single_block(testcase: unittest.TestCase, text: str, marker: str) -> str:
    blocks = list_blocks(text, marker)
    testcase.assertEqual(1, len(blocks), f"expected exactly one block for {marker!r}, got {len(blocks)}")
    return blocks[0]


def top_level_block(text: str, key: str) -> str:
    lines = text.splitlines()
    start = lines.index(f"{key}:")
    block = [lines[start]]
    for line in lines[start + 1:]:
        if line and not line.startswith((" ", "\t")):
            break
        block.append(line)
    return "\n".join(block)


class Zip64NightlyWorkflowTests(unittest.TestCase):
    def setUp(self):
        self.text = read(WORKFLOW_DIR / "zip64-nightly.yml")

    def test_zip64_count_runner_has_one_unconditional_owner(self):
        step = single_block(self, self.text, "name: Run Zip64 count boundary and optional 4GB case once")
        self.assertEqual(self.text.count("./tests/test-zip64-boundary.sh"), 1)
        self.assertNotIn("if:", step)
        self.assertIn("RUN_4GB_CASE: ${{ github.event.inputs.run_4gb == 'true' || github.event_name == 'schedule' }}", step)

    def test_size_verification_runs_for_manual_flag_and_schedule(self):
        step = single_block(self, self.text, "name: Verify exact ZIP64 sizes and local-header offsets")
        self.assertIn(
            "if: ${{ github.event.inputs.run_4gb == 'true' || github.event_name == 'schedule' }}",
            step,
        )
        self.assertNotIn("if: ${{ inputs.run_4gb }}", step)

    def test_top_level_permissions_declare_contents_read(self):
        permissions = top_level_block(self.text, "permissions")
        self.assertRegex(permissions, r"(?m)^\s+contents:\s*read\s*$")


class PerfGuardWorkflowTests(unittest.TestCase):
    def test_pr_comment_lookup_paginates(self):
        step = single_block(self, read(WORKFLOW_DIR / "perf-guard.yml"), "name: Post PR comment")
        # github.paginate returns the accumulated array itself; destructuring
        # `{ data }` from it would make `comments` undefined.
        self.assertIn(
            "const comments = await github.paginate(github.rest.issues.listComments",
            step,
        )
        self.assertRegex(step, r"github\.paginate\(\s*github\.rest\.issues\.listComments")
        self.assertNotRegex(
            step,
            r"const\s*\{\s*data:\s*comments\s*\}\s*=\s*await\s+github\.rest\.issues\.listComments",
        )


class CheckoutCredentialTests(unittest.TestCase):
    def test_workflows_do_not_persist_tokens_into_checkouts(self):
        for name in (
            "perf-baseline-refresh.yml",
            "typesafe-quality-audit.yml",
            "typesafe-issue-triage.yml",
        ):
            with self.subTest(workflow=name):
                blocks = list_blocks(read(WORKFLOW_DIR / name), "actions/checkout@")
                self.assertTrue(blocks, f"{name} has no checkout step")
                for block in blocks:
                    self.assertIn("persist-credentials: false", block, block)


class PerfBaselineRefreshPermissionTests(unittest.TestCase):
    def test_token_permissions_are_read_only(self):
        text = read(WORKFLOW_DIR / "perf-baseline-refresh.yml")
        permissions = top_level_block(text, "permissions")
        self.assertRegex(permissions, r"(?m)^\s+contents:\s*read\s*$")
        self.assertNotIn("write", permissions)
        # Publication uses its own PAT, so checkout credentials must not be
        # the path that pushes the baseline branch.
        self.assertIn("token: ${{ secrets.PERF_BASELINE_TOKEN }}", text)


class CachePinAlignmentTests(unittest.TestCase):
    def test_coverage_gate_and_typesafe_use_the_same_actions_cache_pin(self):
        def pin(path: Path) -> str:
            match = re.search(r"actions/cache@([0-9a-f]{40})", read(path))
            self.assertIsNotNone(match, f"{path} does not pin actions/cache to a SHA")
            return match.group(1)

        coverage_gate = ROOT / ".github" / "actions" / "coverage-gate" / "action.yml"
        self.assertEqual(
            pin(coverage_gate),
            pin(WORKFLOW_DIR / "typesafe-quality-audit.yml"),
            "coverage-gate/action.yml and typesafe-quality-audit.yml pin different actions/cache commits",
        )


class GoldenOwnershipTests(unittest.TestCase):
    def test_linux_ci_keeps_one_dedicated_discovery(self):
        workflow = read(WORKFLOW_DIR / 'ci.yml')
        command = "python3 -m unittest discover -s tests/goldens/lib/_test -p 'test_*.py'"
        self.assertIn(command, single_block(self, workflow, "name: Run golden helper and runner tests"))
        native = single_block(self, workflow, "name: Run full E2E suite (Unix)")
        self.assertIn("GOLDEN_HELPERS_SEPARATE: ${{ runner.os == 'Linux' }}", native)
        runner = read(ROOT / 'tests/run-tests.sh')
        self.assertIn(command, runner)
        self.assertIn('${GOLDEN_HELPERS_SEPARATE:-false}" != true', runner)


if __name__ == "__main__":
    unittest.main()
