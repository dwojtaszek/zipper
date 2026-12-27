"""Offline tests for advisory CI test effectiveness aggregation (#1643)."""
from pathlib import Path
import re
import sys
import unittest

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / ".github" / "scripts"))

import effectiveness  # noqa: E402

WORKFLOW_STEP_NAME_RE = re.compile(r"^\s*-\s+name:\s*(.+?)\s*$")


def _workflow_step_names(workflow_filename):
    text = (ROOT / ".github" / "workflows" / workflow_filename).read_text(encoding="utf-8")
    names = set()
    for line in text.splitlines():
        match = WORKFLOW_STEP_NAME_RE.match(line)
        if match:
            names.add(match.group(1).strip().strip("\"'"))
    return names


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
                _step("Run full E2E suite (macOS)", "skipped"),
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

        mac_e2e = effectiveness.summarize_attempts(groups[("PR", sha, "osx-arm64", "e2e", "Run full E2E suite (macOS)")])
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

    def test_records_golden_parity_only_on_linux_build(self):
        step = "Golden parity against shipped Linux candidate"
        job = _build_job("linux-x64", [_step(step, "success")], attempt=1, conclusion="success")
        unix = dict(job, name="ci / e2e-unix (ubuntu-latest, linux-x64)", steps=[])
        for scope in ("PR", "main"):
            with self.subTest(scope=scope):
                groups, _, _ = effectiveness.aggregate([(scope, _run(505, "abc"), [job, unix], 2)])
                attempts = groups[(scope, "abc", "linux-x64", "golden", step)]
                self.assertEqual(attempts[(505, 1)][0], "success")

    def test_candidate_owns_golden_parity_when_linux_build_skips_it(self):
        step = effectiveness.GOLDEN_BUILD_STEP
        build = _build_job("linux-x64", [_step(step, "skipped")])
        candidate = dict(build, name="ci / linux-candidate", steps=[_step(step)])
        groups, _, _ = effectiveness.aggregate([("PR", _run(506, "abc"), [build, candidate], 2)])
        self.assertEqual(groups[("PR", "abc", "linux-x64", "golden", step)][(506, 1)][0], "success")

    def test_windows_scope_probe_is_not_a_completed_product_build(self):
        jobs = [{"name": "docs-only", "conclusion": "success", "steps": [_step("Run DocsDriftTests")]},
                _build_job("win-x64", [_step("Unit tests (non-Linux)", "skipped")])]
        expected = effectiveness._run_exclusion_reason("PR", {}, jobs[:1], 1)
        self.assertIsNotNone(expected)
        self.assertEqual(expected, effectiveness._run_exclusion_reason("PR", {}, jobs, 2))

    def test_workflow_step_names_match_ci_workflows(self):
        ci_steps = _workflow_step_names("ci.yml")
        pr_steps = _workflow_step_names("pr.yml")
        audit_steps = _workflow_step_names("typesafe-quality-audit.yml")

        for scope in ("PR", "main"):
            for platform in ("linux-x64", "win-x64", "osx-arm64"):
                for _, step_name, _ in effectiveness.suites(scope, platform):
                    self.assertIn(
                        step_name,
                        pr_steps | ci_steps if scope == "PR" else ci_steps,
                        f"Step '{step_name}' ({scope}/{platform}) missing from .github/workflows/ci.yml",
                    )

        self.assertIn(effectiveness.GOLDEN_BUILD_STEP, ci_steps)
        for pr_step in effectiveness.PR_FAST_PATH_STEPS:
            self.assertIn(pr_step, pr_steps, f"Step '{pr_step}' missing from .github/workflows/pr.yml")

        for audit_step in (effectiveness.AUDIT_NEUTRAL_SKIP_STEP, effectiveness.AUDIT_MUTATION_STEP):
            self.assertIn(
                audit_step,
                audit_steps,
                f"Step '{audit_step}' missing from .github/workflows/typesafe-quality-audit.yml",
            )

    def test_null_run_attempt_and_missing_run_id_do_not_crash_aggregation(self):
        sha = "e" * 40
        job_null_attempt = _build_job(
            "linux-x64",
            [_step("Unit tests + coverage (Linux)", "success")],
            attempt=None,
        )
        run_missing_id = {"id": None, "head_sha": sha, "conclusion": "success"}
        records = [
            ("PR", _run(600, sha), [job_null_attempt], 1),
            ("PR", run_missing_id, [_build_job("linux-x64", [_step("Unit tests + coverage (Linux)", "success")])], 1),
        ]
        groups, excluded, evidence_runs = effectiveness.aggregate(records)
        self.assertEqual(len(evidence_runs), 1)
        self.assertEqual(excluded["invalid_run"], 1)
        unit = effectiveness.summarize_attempts(groups[("PR", sha, "linux-x64", "unit", "Unit tests + coverage (Linux)")])
        self.assertEqual(unit["counts"], {"success": 1})

    def test_quality_audit_run_without_active_shards_is_excluded(self):
        sha = "f" * 40
        empty_audit_jobs = [
            {"name": "quality-audit (shard 1)", "conclusion": "skipped", "run_attempt": 1, "steps": []},
        ]
        groups, excluded, evidence_runs = effectiveness.aggregate([
            ("quality-audit", _run(700, sha, "failure"), empty_audit_jobs, 1),
        ])
        self.assertEqual(groups, {})
        self.assertEqual(evidence_runs, [])
        self.assertEqual(excluded["blocked_or_missing_builds"], 1)

    def test_sample_skips_cancelled_job_fetches_and_handles_null_total_count(self):
        calls = []

        def fake_fetcher(path, counter):
            counter["api_calls"] += 1
            calls.append(path)
            if path.startswith("workflows/pr.yml/runs"):
                return {
                    "workflow_runs": [
                        _run(800, "1" * 40, "cancelled"),
                        _run(801, "2" * 40, "success"),
                    ]
                }
            if path.startswith("runs/801/jobs"):
                return {"total_count": None, "jobs": [_build_job("linux-x64", [])]}
            return {"workflow_runs": []}

        records, stats = effectiveness.sample(limit=2, fetcher=fake_fetcher)
        self.assertEqual(stats["api_calls"], 4)
        self.assertNotIn("runs/800/jobs?filter=all&per_page=100", calls)
        self.assertEqual(len(records), 2)
        self.assertEqual(records[1][3], 1)

    def test_parse_backlog_snapshot_and_count_verifier_controls(self):
        self.assertIsNone(effectiveness.parse_backlog_snapshot(""))
        self.assertIsNone(effectiveness.parse_backlog_snapshot("partial **Commit:** `abc123` only"))
        self.assertIsNone(effectiveness.count_verifier_controls(ROOT / "tests" / "does-not-exist"))
        count = effectiveness.count_verifier_controls()
        self.assertIsNotNone(count)
        self.assertGreater(count, 0)

    def test_split_build_and_e2e_jobs_combine_evidence_without_false_missing(self):
        sha = "9" * 40
        build_job = _build_job(
            "linux-x64",
            [
                _step("Unit tests + coverage (Linux)", "success"),
                _step("Property-based test gate & summary (Linux)", "success"),
                _step("Test timing report (Linux)", "success"),
                _step("Run full E2E suite (Unix)", "skipped"),
                _step("Accept exact self-contained executable (Unix)", "success"),
            ],
        )
        e2e_job = {
            "name": "ci / e2e-unix (ubuntu-latest, linux-x64)",
            "conclusion": "success",
            "run_attempt": 1,
            "steps": [
                _step("Run full E2E suite (Unix)", "success"),
                _step("Verify Conformance Suites (Linux)", "success"),
                # Intentionally omit "Run Conformance Verifier Tests (Linux)" to prove missing-step detection remains intact.
            ],
        }
        groups, excluded, _ = effectiveness.aggregate([("PR", _run(900, sha), [build_job, e2e_job], 2)])
        self.assertEqual(excluded, {})
        unit = effectiveness.summarize_attempts(groups[("PR", sha, "linux-x64", "unit", "Unit tests + coverage (Linux)")])
        e2e = effectiveness.summarize_attempts(groups[("PR", sha, "linux-x64", "e2e", "Run full E2E suite (Unix)")])
        verifier = effectiveness.summarize_attempts(
            groups[("PR", sha, "linux-x64", "artifact-mutation", "Run Conformance Verifier Tests (Linux)")]
        )
        self.assertEqual(unit["counts"], {"success": 1})
        self.assertEqual(e2e["counts"], {"success": 1})
        self.assertEqual(verifier["counts"], {"missing": 1})


if __name__ == "__main__":
    unittest.main()
