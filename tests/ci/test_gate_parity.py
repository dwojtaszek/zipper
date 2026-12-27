#!/usr/bin/env python3
"""Gate parity contract: every named CI gate step either runs locally
(dev.sh or the pre-push hook) or carries an explicit ci_only reason.

Local-green/CI-red divergence is what post-push babysit sessions are made of:
a gate added to ci.yml without a local counterpart stays invisible until the
first push reddens CI. tests/ci runs in dev.sh check/all, in the pre-push
hook's CI-only path, and in CI, so this test fails at commit time the moment
the two sides drift: a new step name must be mapped here, and a removed step
must drop its mapping.
"""

from __future__ import annotations

import re
import unittest
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
WORKFLOWS = (".github/workflows/ci.yml", ".github/workflows/pr.yml")
LOCAL_SOURCES = ("dev.sh", ".github/hooks/pre-push")

# Step name -> ("local", command substring that must appear in dev.sh or the
# pre-push hook) or ("ci_only", why it cannot run locally).
GATES = {
    # lint job
    "uses:eifinger/actionlint-action": ("local", "actionlint"),
    "Lint Python scripts and runner": ("local", "ruff check"),
    "Lint shell scripts": ("local", "shellcheck -S warning"),
    "Lint code style": ("local", "dotnet format --verify-no-changes"),
    "Validate requirement traceability": ("local", "tests/validate-req-traceability.sh --strict"),
    "Validate E2E .sh/.bat parity": ("local", "tests/validate-e2e-parity.sh --strict"),
    "Run formal model checks (everystate + spock)": ("local", "specs/formal/run-formal-checks.sh"),
    "Check repo hygiene (oversized files, swallowed output)": ("local", "tests/check-repo-hygiene.sh"),
    # runner-tests job
    "Run zipper-runner unit tests": ("local", ".zipper-runner/run-tests.sh"),
    "Run zipper-runner unit tests (macOS)": ("local", ".zipper-runner/run-tests.sh"),
    "Run release recovery and executable override regressions": ("local", ".zipper-runner/run-tests.sh tests/ci"),
    "Run release recovery and executable override regressions (macOS)": ("local", ".zipper-runner/run-tests.sh tests/ci"),
    # golden-tests job
    "Run golden helper and runner tests": ("local", "tests/goldens/lib/_test"),
    "Build Unix E2E harness": ("ci_only", "independent runner needs the CLI and reference reader"),
    "Analyze Release solution": ("local", "dotnet build zipper.sln"),
    # build-and-test job
    "Build solution (Release, includes tests)": ("local", "dotnet build zipper.sln"),
    "Unit tests + coverage (Linux)": ("local", "src/Zipper.Tests/Zipper.Tests.csproj"),
    "Validate candidate Git hooks in an independent clone": ("local", "validate-hooks.py"),
    "Validate candidate Git hooks in an independent clone (macOS)": ("local", "validate-hooks.py"),
    "Run full E2E suite (Unix)": ("local", "tests/run-tests.sh"),
    "Run full E2E suite (macOS)": ("local", "tests/run-tests.sh"),
    # pr.yml gates
    "Validate knowledge graph and report PR impact": ("local", "tools/knowledge.py --check"),
    "Check immutable requirement IDs against the PR base": ("local", "prechecks.py"),
    "Run DocsDriftTests": ("local", "DocsDriftTests"),

    # Gates that cannot run locally, with the reason.
    "Restore (locked)": ("ci_only", "runner setup; dev.sh's shared Release build covers restore"),
    "Initialize missing Git identity for CI fixtures": (
        "ci_only",
        "CI runners ship without a Git identity; local clones have one",
    ),
    "Initialize missing Git identity for macOS CI fixtures": (
        "ci_only",
        "CI runners ship without a Git identity; local clones have one",
    ),
    "Compiled development and stable version regressions": (
        "ci_only",
        "compiles Zipper.csproj three times; CI parallel job by design (ci.yml comment)",
    ),
    "Check for deprecated/vulnerable NuGet packages (Linux)": (
        "ci_only",
        "needs a NuGet network audit of the restored dependency graph",
    ),
    "Test timing report (Linux)": ("ci_only", "CI telemetry from the Linux junit results"),
    "Property-based test gate & summary (Linux)": (
        "ci_only",
        "gate reads CI-collected property-methods evidence; tests run in dev.sh unit tests",
    ),
    "Coverage report + 80% line / 85% branch gate (Linux)": (
        "local",
        "check-per-file-coverage.py",
    ),
    "Unit tests (non-Linux)": ("ci_only", "OS matrix leg; dev.sh runs the same unit tests"),
    "Analyzer unit tests (non-Linux)": ("ci_only", "OS matrix leg; dev.sh runs analyzer tests"),
    "Verify Conformance Suites (Linux)": (
        "ci_only",
        "conformance execution evidence collected on the CI Linux leg",
    ),
    "Run Conformance Verifier Tests (Linux)": ("ci_only", "CI execution-evidence reconciliation"),
    "Run full E2E suite (Windows)": ("ci_only", "Windows runner"),
    "Run Windows CLI batch smoke (PR)": ("ci_only", "Windows runner"),
    "Publish self-contained binaries": ("ci_only", "release publish_mode only"),
    "Build independent artifact metadata reader": ("ci_only", "release acceptance"),
    "Accept exact self-contained executable (Unix)": ("ci_only", "release acceptance"),
    "Accept exact self-contained executable (Windows)": ("ci_only", "release acceptance"),
    "Golden parity against shipped Linux candidate": (
        "ci_only",
        "needs the staged Linux release candidate from the publish job",
    ),
    "Setup .NET for DocsDriftTests": ("ci_only", "runner setup"),
    "Evaluate required jobs": ("ci_only", "branch protection evaluation"),
    "Upload self-contained binaries": ("ci_only", "artifact plumbing"),
    "Record immutable uploaded artifact identity": ("ci_only", "artifact plumbing"),
    "Upload immutable artifact receipt": ("ci_only", "artifact plumbing"),
    "Upload failure diagnostics (TestResults and E2E)": ("ci_only", "artifact plumbing"),
    "Upload failure diagnostics (E2E)": ("ci_only", "artifact plumbing"),
}

STEP_NAME = re.compile(r"^\s+- name:\s*(.+?)\s*$", re.MULTILINE)
UNNAMED_USES = re.compile(r"^\s+- uses:\s*([^@\s]+)", re.MULTILINE)
PLUMBING_ACTIONS = frozenset({"actions/checkout", "actions/setup-dotnet"})


def workflow_step_names() -> set[str]:
    names: set[str] = set()
    for workflow in WORKFLOWS:
        text = (REPO_ROOT / workflow).read_text(encoding="utf-8")
        names.update(STEP_NAME.findall(text))
        for action in UNNAMED_USES.findall(text):
            if action not in PLUMBING_ACTIONS:
                names.add(f"uses:{action}")
    return names


def local_source_text() -> str:
    return "\n".join((REPO_ROOT / path).read_text(encoding="utf-8") for path in LOCAL_SOURCES)


class GateParityTests(unittest.TestCase):
    def test_every_ci_step_is_mapped(self):
        unmapped = sorted(workflow_step_names() - set(GATES))
        self.assertEqual(
            [],
            unmapped,
            "New CI step(s) without a gate-parity mapping. Add them to GATES in "
            "tests/ci/test_gate_parity.py as ('local', '<command substring in dev.sh or "
            "the pre-push hook>') or ('ci_only', '<reason>'), and wire the local gate "
            "if it can run before a push.",
        )

    def test_manifest_has_no_stale_entries(self):
        stale = sorted(set(GATES) - workflow_step_names())
        self.assertEqual(
            [],
            stale,
            "GATES entries that no longer match any CI step name; delete or rename them",
        )

    def test_local_mappings_exist_in_dev_or_pre_push(self):
        local_text = local_source_text()
        missing = [
            (name, command)
            for name, (kind, command) in sorted(GATES.items())
            if kind == "local" and command not in local_text
        ]
        self.assertEqual(
            [],
            missing,
            "GATES entries claim local coverage that dev.sh and the pre-push hook "
            "do not provide; either wire the command locally or mark the gate ci_only "
            "with a reason",
        )


if __name__ == "__main__":
    unittest.main()
