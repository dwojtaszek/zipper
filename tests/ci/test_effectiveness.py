"""Offline tests for advisory CI test effectiveness aggregation (#1643)."""
from pathlib import Path
import sys
import unittest

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / ".github" / "scripts"))

import effectiveness  # noqa: E402


def _step(name, conclusion="success", started="2026-12-16T00:00:00Z", completed="2026-12-16T00:00:10Z"):
    step = {"name": name, "conclusion": conclusion}
    if started is not None:
        step["started_at"] = started
    if completed is not None:
        step["completed_at"] = completed
    return step


def _run(run_id, sha, conclusion="success"):
    return {
        "id": run_id,
        "head_sha": sha,
        "conclusion": conclusion,
        "html_url": f"https://github.com/dwojtaszek/zipper/actions/runs/{run_id}",
    }


def _build_job(platform, steps, attempt=1, conclusion="success"):
    os_name = {"linux-x64": "ubuntu-latest", "win-x64": "windows-latest", "osx-arm64": "macos-latest"}[platform]
    cov = "true" if platform == "linux-x64" else "false"
    return {
        "name": f"ci / build-and-test ({os_name}, {platform}, {cov})",
        "conclusion": conclusion,
        "run_attempt": attempt,
        "steps": steps,
    }


class EffectivenessAggregationTests(unittest.TestCase):
    def test_duplicate_attempts_are_deduplicated_and_prefer_failure(self):
        sha = "a" * 40
        step_fail = _step("Unit tests + coverage (Linux)", "failure")
        step_pass = _step("Unit tests + coverage (Linux)", "success", completed="2026-12-16T00:00:12Z")
        records = [
            ("PR", _run(100, sha, "success"), [_build_job("linux-x64", [step_pass], attempt=1)], 1),
            ("PR", _run(100, sha, "failure"), [_build_job("linux-x64", [step_fail], attempt=1)], 1),
        ]
        groups, excluded, _ = effectiveness.aggregate(records)
        key = ("PR", sha, "linux-x64", "unit", "Unit tests + coverage (Linux)")
        summary = effectiveness.summarize_attempts(groups[key])
        self.assertEqual(summary["sample_size"], 1)
        self.assertEqual(summary["counts"], {"failure": 1})
        self.assertEqual(summary["fail_then_pass"], "unavailable")
        self.assertGreater(excluded["duplicate_attempts"], 0)

    def test_missing_data_and_incomplete_job_history_are_reported_not_fabricated(self):
        sha = "b" * 40
        records = [
            ("PR", _run(200, sha), [_build_job("linux-x64", [_step("Unit tests + coverage (Linux)", "success", started=None, completed=None)])], 1),
            ("PR", _run(201, sha), [_build_job("linux-x64", [])], 10),
        ]
        groups, excluded, evidence_runs = effectiveness.aggregate(records)
        self.assertEqual(excluded["incomplete_jobs"], 1)
        self.assertEqual(len(evidence_runs), 1)
        unit_summary = effectiveness.summarize_attempts(groups[("PR", sha, "linux-x64", "unit", "Unit tests + coverage (Linux)")])
        self.assertEqual(unit_summary["timed_passes"], 0)
        self.assertEqual(unit_summary["duration"], "unavailable")
        prop_summary = effectiveness.summarize_attempts(groups[("PR", sha, "linux-x64", "property", "Property-based test gate & summary (Linux)")])
        self.assertEqual(prop_summary["missing"], 1)
        self.assertEqual(prop_summary["counts"], {"missing": 1})

    def test_zero_denominators_render_unavailable_without_division_error(self):
        groups, excluded, evidence_runs = effectiveness.aggregate([])
        self.assertEqual(groups, {})
        self.assertEqual(excluded, {})
        md = effectiveness.render_markdown(groups, excluded, evidence_runs)
        self.assertIn("No comparable evidence", md)
        self.assertIn("unavailable", md)

    def test_mixed_platforms_preserve_completed_steps_on_job_timeout_and_classify_skips(self):
        sha = "c" * 40
        jobs = [
            _build_job("linux-x64", [
                _step("Unit tests + coverage (Linux)", "success", completed="2026-12-16T00:00:20Z"),
                _step("Run full E2E suite (Unix)", "skipped"),
                _step("Run Conformance Verifier Tests (Linux)", "timed_out"),
            ], conclusion="timed_out"),
            _build_job("osx-arm64", [
                _step("Unit tests (non-Linux)", "success", completed="2026-12-16T00:00:30Z"),
                _step("Run full E2E suite (Unix)", "skipped"),
            ]),
            _build_job("win-x64", [], conclusion="startup_failure"),
        ]
        groups, _, _ = effectiveness.aggregate([("PR", _run(300, sha), jobs, len(jobs))])

        # Completed step before later job timeout must stay recorded as success.
        linux_unit = effectiveness.summarize_attempts(groups[("PR", sha, "linux-x64", "unit", "Unit tests + coverage (Linux)")])
        self.assertEqual(linux_unit["counts"], {"success": 1})
        self.assertEqual(linux_unit["timed_passes"], 1)

        # Unfinished/skipped step after job timeout is infrastructure, not test failure.
        linux_e2e = effectiveness.summarize_attempts(groups[("PR", sha, "linux-x64", "e2e", "Run full E2E suite (Unix)")])
        self.assertEqual(linux_e2e["infrastructure"], 1)

        mac_e2e = effectiveness.summarize_attempts(groups[("PR", sha, "osx-arm64", "e2e", "Run full E2E suite (Unix)")])
        self.assertEqual(mac_e2e["required_skips"], 0)
        self.assertEqual(mac_e2e["permitted_skips"], 1)

        linux_art_mut = effectiveness.summarize_attempts(
            groups[("PR", sha, "linux-x64", "artifact-mutation", "Run Conformance Verifier Tests (Linux)")]
        )
        self.assertEqual(linux_art_mut["infrastructure"], 1)
        self.assertEqual(linux_art_mut["fail_then_pass"], "unavailable")

        win_unit = effectiveness.summarize_attempts(groups[("PR", sha, "win-x64", "unit", "Unit tests (non-Linux)")])
        self.assertEqual(win_unit["infrastructure"], 1)

    def test_retry_ratio_counts_only_same_run_retries_not_changed_sha_or_independent_runs(self):
        sha_a = "1" * 40
        sha_b = "2" * 40
        records = [
            ("PR", _run(400, sha_a, "failure"), [_build_job("linux-x64", [_step("Run full E2E suite (Unix)", "failure")], attempt=1)], 1),
            ("PR", _run(400, sha_a, "success"), [_build_job("linux-x64", [_step("Run full E2E suite (Unix)", "success", completed="2026-12-16T00:01:00Z")], attempt=2)], 1),
            # Separate run ID on same PR head SHA (can test a different merge commit) must not pair with run 400.
            ("PR", _run(402, sha_a, "failure"), [_build_job("linux-x64", [_step("Run full E2E suite (Unix)", "failure")], attempt=1)], 1),
            ("PR", _run(403, sha_a, "success"), [_build_job("linux-x64", [_step("Run full E2E suite (Unix)", "success", completed="2026-12-16T00:00:40Z")], attempt=1)], 1),
            ("PR", _run(401, sha_b, "success"), [_build_job("linux-x64", [_step("Run full E2E suite (Unix)", "success", completed="2026-12-16T00:00:50Z")], attempt=1)], 1),
        ]
        groups, _, _ = effectiveness.aggregate(records)
        same_sha = effectiveness.summarize_attempts(groups[("PR", sha_a, "linux-x64", "e2e", "Run full E2E suite (Unix)")])
        changed_sha = effectiveness.summarize_attempts(groups[("PR", sha_b, "linux-x64", "e2e", "Run full E2E suite (Unix)")])
        self.assertEqual(same_sha["fail_then_pass"], "1/1")
        self.assertEqual(same_sha["duration"], "50 [40-60]")
        self.assertEqual(changed_sha["fail_then_pass"], "unavailable")

    def test_exclusions_neutral_audit_skip_required_golden_skip_and_mutation_separation(self):
        sha = "d" * 40
        docs_only_jobs = [
            {"name": "docs-only", "conclusion": "success", "run_attempt": 1, "steps": [
                _step("Validate requirement traceability", "success"),
                _step("Run DocsDriftTests", "success"),
            ]},
            {"name": "ci-gate", "conclusion": "success", "run_attempt": 1, "steps": []},
        ]
        failed_prepare_jobs = [
            {"name": "prepare", "conclusion": "failure", "run_attempt": 1, "steps": []},
        ]
        full_pr_jobs = [
            _build_job("linux-x64", [
                _step("Unit tests + coverage (Linux)", "failure"),
                _step("Run Conformance Verifier Tests (Linux)", "skipped"),
            ], attempt=1, conclusion="failure"),
            {"name": "goldens", "conclusion": "skipped", "run_attempt": 1, "steps": []},
            _build_job("linux-x64", [
                _step("Unit tests + coverage (Linux)", "success", completed="2026-12-16T00:00:40Z"),
                _step("Run Conformance Verifier Tests (Linux)", "success", completed="2026-12-16T00:00:08Z"),
            ], attempt=2, conclusion="success"),
            {"name": "goldens", "conclusion": "success", "run_attempt": 2, "steps": [
                _step("Run golden scenarios", "success", completed="2026-12-16T00:00:15Z"),
            ]},
        ]
        audit_jobs = [
            {"name": "quality-audit (shard 1)", "conclusion": "success", "run_attempt": 1, "steps": [
                _step("Neutral skip summary", "success"),
                _step("Mutation testing shard (Phase 2)", "skipped"),
            ]},
            {"name": "quality-audit (shard 2)", "conclusion": "success", "run_attempt": 1, "steps": [
                _step("Neutral skip summary", "skipped"),
                _step("Mutation testing shard (Phase 2)", "success", completed="2026-12-16T00:10:00Z"),
            ]},
        ]
        records = [
            ("PR", _run(500, sha, "cancelled"), [], 0),
            ("PR", _run(501, sha, "success"), docs_only_jobs, 2),
            ("main", _run(504, sha, "failure"), failed_prepare_jobs, 1),
            ("PR", _run(502, sha, "success"), full_pr_jobs, 4),
            ("quality-audit", _run(503, sha, "success"), audit_jobs, 2),
        ]
        groups, excluded, evidence_runs = effectiveness.aggregate(records)
        self.assertEqual(excluded["cancelled"], 1)
        self.assertEqual(excluded["docs_only_or_fast_path"], 1)
        self.assertEqual(excluded["blocked_or_missing_builds"], 1)
        self.assertEqual(len(evidence_runs), 2)

        golden_summary = effectiveness.summarize_attempts(groups[("PR", sha, "linux-x64", "golden", "Run golden scenarios")])
        self.assertEqual(golden_summary["sample_size"], 2)
        self.assertEqual(golden_summary["required_skips"], 1)

        shard1 = effectiveness.summarize_attempts(
            groups[("quality-audit", sha, "linux-x64", "implementation-mutation", "shard 1: Mutation testing shard (Phase 2)")]
        )
        self.assertEqual(shard1["permitted_skips"], 1)
        self.assertEqual(shard1["required_skips"], 0)

        snapshot = effectiveness.parse_backlog_snapshot(
            "- **Commit:** `94346c41dfad`\n- **Workflow run:** https://example/run/1\n- **Showing:** top 15 of 1199 unique candidates\n",
            "https://example/issues/1456",
        )
        md = effectiveness.render_markdown(
            groups,
            excluded,
            evidence_runs,
            elapsed_s=0.42,
            api_calls=4,
            verifier_controls=42,
            backlog_snapshot=snapshot,
        )
        self.assertIn("Registered conformance verifier controls in checkout: 42", md)
        self.assertIn("1199 unique ranked candidates", md)
        self.assertIn("blocked_or_missing_builds=1, cancelled=1, docs_only_or_fast_path=1", md)


if __name__ == "__main__":
    unittest.main()
