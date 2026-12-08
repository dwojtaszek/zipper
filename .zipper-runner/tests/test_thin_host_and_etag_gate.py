"""Unit tests for etag-gate.py, thin-host offload mode, gh read dedup, and lazy deploy logs."""

from __future__ import annotations

import http.client
import importlib.util
import json
import os
import shutil
import subprocess
import sys
import tempfile
import time
import unittest
from pathlib import Path
from unittest.mock import patch

_RUNNER_DIR = Path(__file__).resolve().parents[1]
if str(_RUNNER_DIR) not in sys.path:
    sys.path.insert(0, str(_RUNNER_DIR))
_TESTS_DIR = str(Path(__file__).resolve().parent)
if _TESTS_DIR not in sys.path:
    sys.path.insert(0, _TESTS_DIR)

import gitenv  # noqa: E402, F401
import runner  # noqa: E402


def _load_etag_gate():
    spec = importlib.util.spec_from_file_location("etag_gate", _RUNNER_DIR / "etag-gate.py")
    mod = importlib.util.module_from_spec(spec)
    assert spec.loader is not None
    spec.loader.exec_module(mod)
    return mod


etag_gate = _load_etag_gate()


class EtagGateTests(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp(prefix="zipper-etag-gate-"))
        self.addCleanup(shutil.rmtree, self.tmp, ignore_errors=True)
        self.repo = self.tmp / "repo"
        self.state = self.tmp / "state"
        (self.repo / ".git" / "refs" / "heads").mkdir(parents=True)
        self.sha = "a" * 40
        (self.repo / ".git" / "HEAD").write_text("ref: refs/heads/main\n")
        (self.repo / ".git" / "refs" / "heads" / "main").write_text(self.sha + "\n")

    def test_read_local_head_sha_reads_ref_and_packed_refs(self):
        self.assertEqual(etag_gate.read_local_head_sha(self.repo), self.sha)
        (self.repo / ".git" / "refs" / "heads" / "main").unlink()
        sha2 = "b" * 40
        (self.repo / ".git" / "packed-refs").write_text(f"# pack-refs\n{sha2} refs/heads/main\n")
        self.assertEqual(etag_gate.read_local_head_sha(self.repo), sha2)

    def test_deploy_gate_skips_on_304_when_local_head_matches(self):
        main_url = f"{etag_gate.API_BASE}/repos/o/r/commits/main"
        self.state.mkdir(parents=True, exist_ok=True)
        (self.state / "etag-gate-deploy.json").write_text(
            json.dumps({"etags": {main_url: '"e1"'}, "main_sha": self.sha, "last_run": 100.0})
        )
        should_run, reason, _ = etag_gate.evaluate_gate(
            "deploy",
            repo="o/r",
            repo_path=self.repo,
            state_dir=self.state,
            fallback_seconds=0,
            fetcher=lambda url, etag, tok: (304, '"e1"', None),
            now=200.0,
        )
        self.assertFalse(should_run)
        self.assertIn("304", reason)

    def test_deploy_gate_runs_on_new_sha_and_fails_open_on_error(self):
        new_sha = "c" * 40
        should_run, _, st = etag_gate.evaluate_gate(
            "deploy",
            repo="o/r",
            repo_path=self.repo,
            state_dir=self.state,
            fallback_seconds=0,
            fetcher=lambda url, etag, tok: (200, '"e2"', {"sha": new_sha}),
            now=200.0,
        )
        self.assertTrue(should_run)
        self.assertEqual(st["main_sha"], new_sha)

        should_run_err, reason_err, _ = etag_gate.evaluate_gate(
            "deploy",
            repo="o/r",
            repo_path=self.repo,
            state_dir=self.state,
            fallback_seconds=0,
            fetcher=lambda url, etag, tok: (0, etag, None),
            now=200.0,
        )
        self.assertTrue(should_run_err)
        self.assertIn("fail-open", reason_err)

    def test_conditional_get_catches_http_client_exceptions_and_fails_open(self):
        for exc in (http.client.RemoteDisconnected("peer closed"), http.client.IncompleteRead(b"partial")):
            with self.subTest(exc=type(exc).__name__):
                with patch.object(etag_gate.urllib.request, "urlopen", side_effect=exc):
                    status, returned_etag, body = etag_gate._conditional_get(
                        "https://api.github.com/repos/o/r/commits/main", '"e1"', None
                    )
                self.assertEqual((status, returned_etag, body), (0, '"e1"', None))

    def test_babysit_gate_skips_when_all_304_and_runs_when_check_runs_changes(self):
        wt = self.repo / ".worktrees" / "issue-42"
        (wt / ".git").mkdir(parents=True)
        pr_sha = "d" * 40
        (wt / ".git" / "HEAD").write_text(pr_sha + "\n")
        self.state.mkdir(parents=True, exist_ok=True)
        (self.state / "issue-42.json").write_text(json.dumps({"pr_number": "99", "authorized_head": pr_sha}))
        (self.state / "etag-gate-babysit.json").write_text(json.dumps({"etags": {}, "last_run": 1000.0}))

        should_run, _, _ = etag_gate.evaluate_gate(
            "babysit",
            repo="o/r",
            repo_path=self.repo,
            state_dir=self.state,
            fallback_seconds=3600,
            fetcher=lambda url, etag, tok: (304, etag or '"e"', None),
            now=1200.0,
        )
        self.assertFalse(should_run)

        def check_run_changed(url, etag, tok):
            if "/check-runs" in url:
                return (200, '"cr2"', {"total_count": 1})
            return (304, '"e"', None)

        should_run2, reason2, _ = etag_gate.evaluate_gate(
            "babysit",
            repo="o/r",
            repo_path=self.repo,
            state_dir=self.state,
            fallback_seconds=3600,
            fetcher=check_run_changed,
            now=1200.0,
        )
        self.assertTrue(should_run2)
        self.assertIn("check-runs", reason2)

    def test_main_dry_run_skip_does_not_create_or_mutate_state_file(self):
        new_state = {"etags": {"https://api.github.com/repos/o/r/commits/main": '"e2"'}, "main_sha": self.sha}
        argv = [
            "--deploy",
            "--dry-run",
            "--repo", "o/r",
            "--repo-path", str(self.repo),
            "--state-dir", str(self.state),
        ]
        with patch.object(etag_gate, "_read_gh_token", return_value=None), \
             patch.object(etag_gate, "evaluate_gate", return_value=(False, "all endpoints 304 Not Modified", new_state)), \
             patch.object(etag_gate.subprocess, "run") as mock_run:
            rc = etag_gate.main(argv)

        self.assertEqual(rc, 0)
        mock_run.assert_not_called()
        self.assertFalse(self.state.exists(), "--dry-run SKIP must not create state_dir or write state files")

        self.state.mkdir(parents=True, exist_ok=True)
        state_file = self.state / "etag-gate-deploy.json"
        original_content = json.dumps({"etags": {"old": '"e1"'}, "main_sha": "0" * 40})
        state_file.write_text(original_content)

        with patch.object(etag_gate, "_read_gh_token", return_value=None), \
             patch.object(etag_gate, "evaluate_gate", return_value=(False, "all endpoints 304 Not Modified", new_state)), \
             patch.object(etag_gate.subprocess, "run") as mock_run:
            rc = etag_gate.main(argv)

        self.assertEqual(rc, 0)
        mock_run.assert_not_called()
        self.assertEqual(state_file.read_text(), original_content, "--dry-run SKIP must not mutate existing state file")

    def test_main_dry_run_run_does_not_create_state_or_spawn_target(self):
        new_state = {"etags": {"https://api.github.com/repos/o/r/commits/main": '"e3"'}, "main_sha": "c" * 40}
        argv = [
            "--deploy",
            "--dry-run",
            "--repo", "o/r",
            "--repo-path", str(self.repo),
            "--state-dir", str(self.state),
            "--target", "true",
        ]
        with patch.object(etag_gate, "_read_gh_token", return_value=None), \
             patch.object(etag_gate, "evaluate_gate", return_value=(True, "remote main sha changed", new_state)), \
             patch.object(etag_gate.subprocess, "run") as mock_run:
            rc = etag_gate.main(argv)

        self.assertEqual(rc, 0)
        mock_run.assert_not_called()
        self.assertFalse(self.state.exists(), "--dry-run RUN must not create state_dir or write state files")


class LazyDeployLogTests(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp(prefix="zipper-lazy-deploy-"))
        self.addCleanup(shutil.rmtree, self.tmp, ignore_errors=True)
        self.origin = self.tmp / "origin.git"
        self.checkout = self.tmp / "checkout"
        self.logs = self.tmp / "logs"
        subprocess.run(["git", "init", "--quiet", "--bare", "--initial-branch=main", str(self.origin)], check=True)
        subprocess.run(["git", "clone", "--quiet", str(self.origin), str(self.checkout)], check=True)
        subprocess.run(["git", "config", "user.email", "t@example.invalid"], cwd=self.checkout, check=True)
        subprocess.run(["git", "config", "user.name", "Test"], cwd=self.checkout, check=True)
        (self.checkout / "a.txt").write_text("1\n")
        subprocess.run(["git", "add", "-A"], cwd=self.checkout, check=True)
        subprocess.run(["git", "commit", "--quiet", "-m", "c1"], cwd=self.checkout, check=True)
        subprocess.run(["git", "branch", "-M", "main"], cwd=self.checkout, check=True)
        subprocess.run(["git", "push", "--quiet", "-u", "origin", "main"], cwd=self.checkout, check=True)

    def test_already_current_creates_zero_deploy_log_files(self):
        env = dict(os.environ)
        env["REPO_PATH"] = str(self.checkout)
        env["DEPLOY_LOGS_DIR"] = str(self.logs)
        env["REPO_MUTATION_LOCK_PATH"] = str(self.tmp / "repo.lock")
        res = subprocess.run([str(_RUNNER_DIR / "deploy-main.sh")], env=env, capture_output=True, text=True, check=False)
        self.assertEqual(res.returncode, 0, res.stderr)
        log_files = list(self.logs.glob("*.log")) if self.logs.exists() else []
        self.assertEqual(log_files, [], "quiet deploy tick must not create empty deploy_*.log files")


class RunnerPerfAndThinHostTests(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp(prefix="zipper-runner-perf-"))
        self.addCleanup(shutil.rmtree, self.tmp, ignore_errors=True)

    def test_cleanup_git_state_skips_aborts_when_repo_clean(self):
        (self.tmp / ".git").mkdir()
        with patch.object(runner, "REPO_PATH", str(self.tmp)), \
             patch.object(runner, "run_cmd") as mock_cmd:
            runner._cleanup_git_state_locked()
            mock_cmd.assert_not_called()

        (self.tmp / ".git" / "rebase-merge").mkdir()
        with patch.object(runner, "REPO_PATH", str(self.tmp)), \
             patch.object(runner, "run_cmd") as mock_cmd:
            runner._cleanup_git_state_locked()
            cmds = [call.args[0] for call in mock_cmd.call_args_list]
            self.assertEqual(cmds, [["git", "rebase", "--abort"], ["git", "reset", "--merge"]])

    def test_gh_read_cache_deduplicates_only_within_scope(self):
        with patch.object(runner, "run_cmd", return_value=(0, '[{"number":1}]', "")) as mock_cmd:
            with runner._gh_read_cache_scope():
                a = runner._list_open_prs_cached()
                b = runner._list_open_prs_cached()
                self.assertEqual(a, b)
                self.assertEqual(mock_cmd.call_count, 1)
                runner._invalidate_gh_read_cache()
                runner._list_open_prs_cached()
                self.assertEqual(mock_cmd.call_count, 2)
            # Outside scope: cache inactive
            runner._list_open_prs_cached()
            self.assertEqual(mock_cmd.call_count, 3)

    def test_thin_host_skips_local_coderabbit_and_adjusts_prompts(self):
        with patch.dict(os.environ, {"ZIPPER_RUNNER_THIN_HOST": "1"}):
            gate = runner._run_coderabbit_pre_pr_check(str(self.tmp))
            self.assertTrue(gate.ok)
            self.assertTrue(gate.skipped)
            self.assertIn("thin-host", gate.detail.lower())

            intake_prompt = runner._build_intake_prompt(1548, "Title", "Body", "feat/ISSUE-1548-x", lease_pr_num="1552")
            self.assertIn("THIN-HOST MODE", intake_prompt)
            self.assertIn("Draft PR #1552", intake_prompt)
            self.assertNotIn("coderabbit review --committed", intake_prompt)

            babysit_prompt = runner._build_babysit_prompt("1548", "Title", "Body", "feat/ISSUE-1548-x")
            self.assertIn("THIN-HOST MODE", babysit_prompt)
            self.assertNotIn("run-mutation-smoke.sh", babysit_prompt)

    def test_close_audit_interval_throttles_when_configured(self):
        state_dir = self.tmp / "state"
        state_dir.mkdir()
        (state_dir / "close-audit-last.ts").write_text(str(time.time()))
        with patch.object(runner, "STATE_DIR", str(state_dir)), \
             patch.dict(os.environ, {"CLOSE_AUDIT_INTERVAL_SECONDS": "3600"}), \
             patch.object(runner, "_audit_silently_closed_issues_locked") as mock_sweep:
            self.assertEqual(runner.audit_silently_closed_issues(), 0)
            mock_sweep.assert_not_called()

    def test_close_audit_dry_run_does_not_touch_state_or_throttle_stamp(self):
        state_dir = self.tmp / "dry-state"
        with patch.object(runner, "STATE_DIR", str(state_dir)), \
             patch.object(runner, "DRY_RUN", True), \
             patch.dict(os.environ, {"CLOSE_AUDIT_INTERVAL_SECONDS": "3600"}):
            self.assertEqual(runner.audit_silently_closed_issues(), 0)
        self.assertFalse(state_dir.exists(), "DRY_RUN must not create STATE_DIR, lock, or close-audit-last.ts")

    def test_close_audit_only_writes_throttle_stamp_on_completed_sweep(self):
        cases = [
            ("failed_lookup", None, True),
            ("incomplete_read", runner._ClosedIssueSweep(flagged=[], complete=False), True),
            (
                "mailer_failed",
                runner._ClosedIssueSweep(
                    flagged=[{"number": 77, "title": "Silent", "url": "https://example/77", "closedAt": "2026-01-01T00:00:00Z"}],
                    complete=True,
                ),
                False,
            ),
        ]
        for label, sweep_result, send_result in cases:
            with self.subTest(case=label):
                state_dir = self.tmp / f"state-{label}"
                with patch.object(runner, "STATE_DIR", str(state_dir)), \
                     patch.object(runner, "DRY_RUN", False), \
                     patch.dict(os.environ, {"CLOSE_AUDIT_INTERVAL_SECONDS": "3600"}), \
                     patch.object(runner, "_silently_closed_issues", return_value=sweep_result), \
                     patch.object(runner, "_should_send_rate_limited", return_value=True), \
                     patch.object(runner, "send_email", return_value=send_result):
                    runner.audit_silently_closed_issues()
                self.assertFalse(
                    (state_dir / "close-audit-last.ts").exists(),
                    f"{label} must leave close-audit-last.ts unwritten so next cycle retries",
                )

        # Clean completed sweep DOES write the throttle stamp and skips the immediate next call.
        ok_state = self.tmp / "state-ok"
        with patch.object(runner, "STATE_DIR", str(ok_state)), \
             patch.object(runner, "DRY_RUN", False), \
             patch.dict(os.environ, {"CLOSE_AUDIT_INTERVAL_SECONDS": "3600"}), \
             patch.object(runner, "_silently_closed_issues", return_value=runner._ClosedIssueSweep(flagged=[], complete=True)) as mock_fetch:
            self.assertEqual(runner.audit_silently_closed_issues(), 0)
            self.assertTrue((ok_state / "close-audit-last.ts").is_file())
            self.assertEqual(runner.audit_silently_closed_issues(), 0)
            self.assertEqual(mock_fetch.call_count, 1)

    def test_claim_issue_with_draft_pr_fails_cleanly_when_branch_claimed(self):
        with patch.object(runner, "DRY_RUN", False), \
             patch.object(runner, "run_cmd", side_effect=[(0, "", ""), (1, "", "rejected non-fast-forward")]):
            pr_num, pr_url, err = runner._claim_issue_with_draft_pr("feat/ISSUE-1-x", "1", "Title", str(self.tmp))
            self.assertEqual(pr_num, "")
            self.assertEqual(pr_url, "")
            self.assertIn("already be claimed", err)

    def test_deploy_gate_main_preserves_remote_sha_when_deploy_defers(self):
        repo = self.tmp / "repo"
        state_dir = self.tmp / "state"
        (repo / ".git" / "refs" / "heads").mkdir(parents=True)
        local_sha = "a" * 40
        remote_sha = "b" * 40
        (repo / ".git" / "HEAD").write_text("ref: refs/heads/main\n")
        (repo / ".git" / "refs" / "heads" / "main").write_text(local_sha + "\n")

        # First call gets 200 with remote_sha, target exits 0 without advancing HEAD (deferred deploy).
        with patch.object(etag_gate, "_read_gh_token", return_value="tok"), \
             patch.object(etag_gate, "_conditional_get", return_value=(200, '"e-remote"', {"sha": remote_sha})), \
             patch.object(etag_gate.subprocess, "run") as mock_run:
            mock_run.return_value.returncode = 0
            rc = etag_gate.main([
                "--deploy", "--repo", "o/r", "--repo-path", str(repo),
                "--state-dir", str(state_dir), "--target", "true",
            ])
            self.assertEqual(rc, 0)

        saved = json.loads((state_dir / "etag-gate-deploy.json").read_text())
        self.assertEqual(saved["main_sha"], remote_sha)

        # Next tick gets 304 Not Modified: must still retry deploy because local HEAD != remote_sha.
        should_run, reason, _ = etag_gate.evaluate_gate(
            "deploy",
            repo="o/r",
            repo_path=repo,
            state_dir=state_dir,
            fallback_seconds=0,
            fetcher=lambda url, etag, tok: (304, etag, None),
            now=500.0,
        )
        self.assertTrue(should_run)
        self.assertIn("local HEAD differs", reason)

    def test_thin_host_draft_lease_authorizes_resume_without_weakening_authorized_pr(self):
        state_dir = self.tmp / "state"
        state_dir.mkdir()
        sha = "c" * 40
        (state_dir / "issue-42.json").write_text(json.dumps({
            "pr_number": "99",
            "branch": "feat/ISSUE-42-x",
            "authorized_head": sha,
        }))
        draft_pr = {
            "state": "open",
            "draft": True,
            "base": {"ref": "main", "repo": {"full_name": runner.GITHUB_REPOSITORY}},
            "head": {"ref": "feat/ISSUE-42-x", "sha": sha, "repo": {"full_name": runner.GITHUB_REPOSITORY}},
            "user": {"login": next(iter(runner.TRUSTED_AUTHORS))},
        }
        with patch.object(runner, "STATE_DIR", str(state_dir)), \
             patch.object(runner, "run_cmd", return_value=(0, json.dumps(draft_pr), "")), \
             patch.dict(os.environ, {"ZIPPER_RUNNER_THIN_HOST": "1"}):
            # Merge/general authorization still strictly rejects drafts.
            self.assertIsNone(runner._authorized_pr(99, 42))
            # Narrow thin-host lease helper authorizes resuming the recorded draft.
            resumed = runner._authorized_thin_host_draft_lease(99, 42, "feat/ISSUE-42-x")
            self.assertIsNotNone(resumed)
            # Wrong branch is rejected.
            self.assertIsNone(runner._authorized_thin_host_draft_lease(99, 42, "feat/ISSUE-42-other"))

    def test_promote_draft_pr_requires_pushed_head_and_ready_success(self):
        local_sha = "1" * 40
        remote_lease_sha = "0" * 40
        branch = "feat/ISSUE-42-x"

        # Case 1: unpushed local commits -> must not call `gh pr ready` and must return None.
        with patch.object(runner, "DRY_RUN", False), \
             patch.object(
                 runner,
                 "run_cmd",
                 side_effect=[
                     (0, local_sha + "\n", ""),
                     (0, f"{remote_lease_sha}\trefs/heads/{branch}\n", ""),
                 ],
             ) as mock_cmd:
            result = runner._promote_draft_pr_if_ready("99", branch, str(self.tmp))
            self.assertIsNone(result)
            cmds = [c.args[0] for c in mock_cmd.call_args_list]
            self.assertFalse(any(cmd[:3] == ["gh", "pr", "ready"] for cmd in cmds))

        # Case 2: pushed head, but `gh pr ready` fails -> must return None.
        with patch.object(runner, "DRY_RUN", False), \
             patch.object(
                 runner,
                 "run_cmd",
                 side_effect=[
                     (0, local_sha + "\n", ""),
                     (0, f"{local_sha}\trefs/heads/{branch}\n", ""),
                     (1, "", "GraphQL: pull request cannot be marked ready"),
                 ],
             ):
            self.assertIsNone(runner._promote_draft_pr_if_ready("99", branch, str(self.tmp)))

        # Case 3: pushed head and `gh pr ready` succeeds -> returns verified pushed SHA.
        with patch.object(runner, "DRY_RUN", False), \
             patch.object(
                 runner,
                 "run_cmd",
                 side_effect=[
                     (0, local_sha + "\n", ""),
                     (0, f"{local_sha}\trefs/heads/{branch}\n", ""),
                     (0, "", ""),
                 ],
             ):
            self.assertEqual(runner._promote_draft_pr_if_ready("99", branch, str(self.tmp)), local_sha)


if __name__ == "__main__":
    unittest.main()
