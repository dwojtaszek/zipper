"""Regressions for PR workflow requirement traceability gating (#1215)."""
from __future__ import annotations

import json
import os
import re
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]


class PrWorkflowTraceabilityTests(unittest.TestCase):
    def setUp(self):
        self.pr_workflow_path = ROOT / ".github/workflows/pr.yml"
        self.workflow_text = self.pr_workflow_path.read_text(encoding="utf-8")

    def test_pr_coverage_has_required_release_analysis_on_same_revision(self):
        workflow = (ROOT / ".github/workflows/ci.yml").read_text(encoding="utf-8")
        analysis, tests = workflow.split("\n  solution-analysis:\n", 1)[1].split("\n  build-and-test:\n", 1)
        self.assertIn("inputs.publish_mode == 'goldens' && !inputs.runner_only && !inputs.scripts_only", analysis)
        self.assertIn("ANALYZED_SEPARATELY: ${{ inputs.publish_mode == 'goldens' }}", tests)
        self.assertNotIn("RunAnalyzers=false", analysis)
        self.assertNotIn("continue-on-error", analysis)
        for job in (analysis, tests):
            self.assertIn("ref: ${{ inputs.source_sha || github.sha }}", job)
            self.assertIn("dotnet build zipper.sln -c Release --no-restore", job)

    @unittest.skipIf(shutil.which('bash') is None, 'requires Bash')
    def test_unified_matrix_check_uses_job_boundaries_instead_of_line_count(self):
        for missing_matrix in (False, True):
            with self.subTest(missing_matrix=missing_matrix), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                shutil.copytree(ROOT / '.github', root / '.github')
                workflow = root / '.github/workflows/ci.yml'
                text = workflow.read_text()
                text = text.replace('  build-and-test:\n',
                                    '  build-and-test:\n' + '    # Additional job documentation\n' * 30, 1)
                if missing_matrix:
                    start = text.index('  build-and-test:\n')
                    text = text[:start] + text[start:].replace('      matrix:\n', '      removed_matrix:\n', 1)
                workflow.write_text(text)
                result = subprocess.run(['bash', str(ROOT / 'tests/test-unified-workflow.sh')],
                                        cwd=root, text=True, capture_output=True)
                self.assertEqual(result.returncode, 1 if missing_matrix else 0,
                                 result.stdout + result.stderr)
                if missing_matrix:
                    self.assertIn('Build-and-test job missing matrix strategy', result.stdout)

    def test_requirement_id_check_compares_every_pr_with_its_base(self):
        command = 'python3 tools/typesafe-audit/checks/requirements/prechecks.py "${{ github.event.pull_request.base.sha }}"'
        try:
            import yaml
        except ImportError:
            self.assertIn(f"      - name: Check immutable requirement IDs against the PR base\n        run: {command}", self.workflow_text)
            return
        steps = yaml.safe_load(self.workflow_text)["jobs"]["docs-only"]["steps"]
        checks = [step for step in steps if step.get("run") == command]
        self.assertEqual(1, len(checks))
        self.assertNotIn("if", checks[0])
        self.assertNotIn("continue-on-error", checks[0])

    def test_docs_only_job_runs_deterministic_traceability_gate(self):
        """Docs-only PRs must run validate-req-traceability.sh --strict so REQ immutability is enforced."""
        try:
            import yaml
            parsed = yaml.safe_load(self.workflow_text)
        except ImportError:
            parsed = None

        if parsed:
            docs_only_job = parsed.get("jobs", {}).get("docs-only", {})
            steps = docs_only_job.get("steps", [])
            traceability_steps = [
                s for s in steps
                if "validate-req-traceability.sh --strict" in s.get("run", "")
            ]
            self.assertEqual(
                len(traceability_steps),
                1,
                "docs-only job must have exactly one step running validate-req-traceability.sh --strict",
            )
            step = traceability_steps[0]
            condition = step.get("if", "")
            self.assertIn(
                "steps.check.outputs.only_docs == 'true'",
                condition,
                "Traceability step in docs-only job must be conditioned on only_docs == 'true'",
            )
        else:
            self.assertIn("validate-req-traceability.sh --strict", self.workflow_text)
            self.assertIn("steps.check.outputs.only_docs == 'true'", self.workflow_text)

    def test_docs_only_job_runs_docs_drift_tests(self):
        """Docs-only PRs must run DocsDriftTests so terminology/README/flag drift is caught before merge."""
        try:
            import yaml
            parsed = yaml.safe_load(self.workflow_text)
        except ImportError:
            parsed = None

        if parsed:
            docs_only_job = parsed.get("jobs", {}).get("docs-only", {})
            steps = docs_only_job.get("steps", [])
            drift_steps = [
                s for s in steps
                if "DocsDriftTests" in s.get("run", "")
            ]
            self.assertEqual(
                len(drift_steps),
                1,
                "docs-only job must have a step running DocsDriftTests",
            )
            step = drift_steps[0]
            condition = step.get("if", "")
            self.assertIn(
                "steps.check.outputs.only_docs == 'true'",
                condition,
                "DocsDriftTests step in docs-only job must be conditioned on only_docs == 'true'",
            )
        else:
            self.assertIn("DocsDriftTests", self.workflow_text)

    def test_pr_ci_skips_macos_so_queue_starvation_cannot_abandon_the_gate(self):
        """PRs must not wait on macos-latest. GitHub-hosted macOS often never
        assigns a runner; the reusable ci workflow is then abandoned and
        required ci-gate fails even when Linux and Windows passed."""
        self.assertRegex(
            self.workflow_text,
            r"(?m)^      include_macos: false$",
            "pr.yml must pass include_macos: false into the reusable ci workflow",
        )
        ci_text = (ROOT / ".github/workflows/ci.yml").read_text(encoding="utf-8")
        self.assertIn("include_macos:", ci_text)
        self.assertIn("fromJSON(inputs.include_macos", ci_text)
        self.assertIn('"osx-arm64"', ci_text)

        def job(name):
            match = re.search(
                r"(?ms)^  " + re.escape(name) + r":\n.*?(?=^  [a-z0-9-]+:|\Z)",
                ci_text,
            )
            self.assertIsNotNone(match, name)
            return match.group(0)

        self.assertIn("os: [ubuntu-latest]", job("runner-tests"))
        hook_job = job("hook-canary")
        self.assertIn("os: [ubuntu-latest, windows-latest]", hook_job)
        self.assertNotIn("macos-latest", hook_job)

        macos_job = job("build-and-test")
        self.assertIn('"os":"macos-latest","platform":"osx-arm64"', macos_job)
        self.assertLess(
            macos_job.index("Upload immutable artifact receipt"),
            macos_job.index("Run zipper-runner unit tests (macOS)"),
        )
        for command in (
            'bash .zipper-runner/run-tests.sh 2>&1 | tee "$RUNNER_TEMP/zipper-runner-tests.log"',
            "bash .zipper-runner/run-tests.sh tests/ci",
            "python3 .github/scripts/validate-hooks.py",
        ):
            self.assertIn(command, macos_job)
        macos_steps = re.findall(
            r"(?ms)^      - name: .*?\n(?=^      - |\Z)", macos_job
        )
        for command in (
            'bash .zipper-runner/run-tests.sh 2>&1 | tee "$RUNNER_TEMP/zipper-runner-tests.log"',
            "bash .zipper-runner/run-tests.sh tests/ci",
            "python3 .github/scripts/validate-hooks.py",
        ):
            matching_steps = [step for step in macos_steps if command in step]
            self.assertEqual(len(matching_steps), 1)
            self.assertIn("if: runner.os == 'macOS'", matching_steps[0])

    def test_ci_gate_depends_on_docs_only_job(self):
        """ci-gate must depend on docs-only job so a failure in docs-only blocks merge."""
        try:
            import yaml
            parsed = yaml.safe_load(self.workflow_text)
        except ImportError:
            parsed = None

        if parsed:
            ci_gate = parsed.get("jobs", {}).get("ci-gate", {})
            needs = ci_gate.get("needs", [])
            self.assertIn("docs-only", needs, "ci-gate must list docs-only in its needs dependencies")
        else:
            self.assertTrue(
                re.search(r"ci-gate:.*?needs:\s*\[[^\]]*docs-only", self.workflow_text, re.DOTALL),
                "ci-gate must list docs-only in its needs dependencies",
            )

    def test_traceability_and_goldens_have_one_owner_per_pr_path(self):
        ci_text = (ROOT / ".github/workflows/ci.yml").read_text()

        def condition_for(text, command):
            steps = re.findall(r"(?m)^      - name:.*(?:\n(?!      - name:).*)*", text)
            step = next(step for step in steps if command in step)
            condition = re.search(r"(?m)^        if: (.*)$", step)
            return condition.group(1) if condition else "True"

        trace = condition_for(self.workflow_text, "run: bash tests/validate-req-traceability.sh --strict")
        self.assertEqual("True", condition_for(ci_text, "run: bash tests/validate-req-traceability.sh --strict"))
        for docs, runner, scripts in ((True, False, False), (False, True, False), (False, False, True), (False, False, False)):
            with self.subTest(docs=docs, runner=runner, scripts=scripts):
                condition = trace.replace("steps.check.outputs.only_docs", repr(str(docs).lower()))
                condition = condition.replace("steps.check.outputs.only_runner", repr(str(runner).lower()))
                condition = condition.replace("steps.check.outputs.only_ci_scripts", repr(str(scripts).lower()))
                classifier_runs = eval(condition.replace("||", " or ").replace("&&", " and "), {"__builtins__": {}})
                self.assertEqual(1, int(classifier_runs) + int(not docs))

        embedded = condition_for(ci_text, "tests/goldens/run-goldens.sh")
        pr_mode = re.search(r"(?m)^      publish_mode: (.*)$", self.workflow_text).group(1)
        self.assertEqual("goldens", pr_mode)
        self.assertEqual(1, ci_text.count("tests/goldens/run-goldens.sh"))
        self.assertIn('ZIPPER_CLI="$PWD/publish/linux-x64/zipper-linux-x64" bash tests/goldens/run-goldens.sh', ci_text)
        self.assertLess(ci_text.index("Accept exact self-contained executable (Unix)"),
                        ci_text.index("tests/goldens/run-goldens.sh"))
        candidate = ci_text.split("  linux-candidate:\n")[1].split("  e2e-unix:")[0]
        self.assertIn("!inputs.runner_only && !inputs.scripts_only && inputs.publish_mode == 'goldens'", candidate)
        self.assertLess(candidate.index("Accept exact self-contained executable (Unix)"), candidate.index("run: *linux-goldens"))
        for mode in (pr_mode, "self-contained", "none"):
            for linux in (True, False):
                with self.subTest(mode=mode, linux=linux):
                    condition = embedded.replace("inputs.publish_mode", repr(mode)).replace("matrix.coverage", repr(linux))
                    condition = condition.replace("&&", " and ").replace("||", " or ").replace("true", "True")
                    self.assertEqual(eval(condition, {"__builtins__": {}}), linux and mode == "self-contained")

    @unittest.skipIf(os.name == "nt" or shutil.which("bash") is None, "POSIX bash execution boundary")
    def test_traceability_script_detects_stale_tsv_row_on_deleted_req(self):
        """If a REQ is deleted/renumbered in Requirements.md but remains in TSV, gate must fail strict."""
        with tempfile.TemporaryDirectory() as tmp:
            tmp_root = Path(tmp)
            reqs = tmp_root / "Requirements.md"
            reqs.write_text("- **REQ-001**: Active requirement.\n", encoding="utf-8")

            tsv = tmp_root / "req-traceability.tsv"
            tsv.write_text(
                "req_id\tcoverage\treference\tnotes\n"
                "REQ-001\texemption\t-\tValid rationale\n"
                "REQ-999\texemption\t-\tStale deleted requirement\n",
                encoding="utf-8",
            )

            tests_dir = tmp_root / "tests"
            tests_dir.mkdir()

            script_path = ROOT / "tests/validate-req-traceability.sh"
            result = subprocess.run(
                [
                    "bash",
                    str(script_path),
                    "--strict",
                    "--requirements",
                    str(reqs),
                    "--tsv",
                    str(tsv),
                    "--repo-root",
                    str(tmp_root),
                    "--tests-root",
                    str(tmp_root),
                ],
                capture_output=True,
                text=True,
                check=False,
            )

            self.assertEqual(1, result.returncode, f"Expected exit code 1, got {result.returncode}. Output:\n{result.stdout}\n{result.stderr}")
            self.assertIn("unknown manifest requirement references found", result.stderr)
            self.assertIn("REQ-999", result.stdout)


class CiGateContractTests(unittest.TestCase):
    """The required `ci-gate` check must fail closed on anything it cannot prove.

    PR #1377 exposed the hole. The gate blocklisted the literal strings "failure"
    and "cancelled", so when the caller's reusable `ci` workflow was torn down
    mid-run and reported `abandoned` -- a value outside the documented
    success/failure/cancelled/skipped set -- the grep matched nothing and the gate
    went green. The run's own conclusion was `failure` and its macOS leg never
    executed a single step, yet the required check reported success. `ci-gate` is
    the only status context branch protection requires, so a green gate is what
    lets `gh pr merge` land a PR whose CI never ran. (The runner's own
    `_ci_status_from_rollup` reads the whole rollup as an allowlist and did see the
    cancelled leg, so it would have refused this merge -- the required check, and
    anything trusting it, is what was wrong.)

    These tests execute the gate step's real script, extracted from pr.yml, under
    the env contract that same step declares, so the behavior under test is the
    behavior CI runs.
    """

    STEP_NAME = "- name: Evaluate required jobs"

    def setUp(self):
        self.workflow_text = (ROOT / ".github/workflows/pr.yml").read_text(encoding="utf-8")

    def _step_lines(self):
        """The step's own lines, bounded by the next step at the same indentation."""
        lines = self.workflow_text.splitlines()
        start = next((i for i, line in enumerate(lines) if line.strip() == self.STEP_NAME), None)
        self.assertIsNotNone(start, "pr.yml must define the 'Evaluate required jobs' step")
        step_indent = len(lines[start]) - len(lines[start].lstrip())
        end = len(lines)
        for i in range(start + 1, len(lines)):
            if lines[i].strip() and (len(lines[i]) - len(lines[i].lstrip())) <= step_indent:
                end = i
                break
        return lines[start:end]

    def _gate_step(self):
        """The `run` block of the ci-gate evaluation step, dedented as YAML leaves it."""
        lines = self._step_lines()
        run_at = next((i for i, line in enumerate(lines) if line.strip() == "run: |"), None)
        self.assertIsNotNone(run_at, "the gate step must have a literal 'run: |' block")

        body, indent = [], None
        for line in lines[run_at + 1:]:
            if line.strip() and indent is None:
                indent = len(line) - len(line.lstrip())
            if line.strip() and (len(line) - len(line.lstrip())) < indent:
                break
            body.append(line[indent:] if line.strip() else "")
        script = "\n".join(body).rstrip("\n")
        self.assertTrue(script.strip(), "the gate step's run block must not be empty")
        return script

    def _payload_env_key(self):
        """The env var the step actually passes the payload in.

        Read from the YAML rather than hardcoded, so a rename in pr.yml makes the
        gate fail under test instead of silently blocking every merge in the repo.
        """
        lines = self._step_lines()
        for line in lines:
            match = re.match(r"\s*([A-Z_][A-Z0-9_]*):\s*(\$\{\{\s*toJSON\(needs\)\s*\}\})\s*$", line)
            if match:
                return match.group(1)
        self.fail("the gate step must pass toJSON(needs) through an env var")

    def _run_gate(self, payload, *, raw=None, drop_payload=False):
        env = dict(os.environ)
        key = self._payload_env_key()
        env.pop(key, None)
        if not drop_payload:
            env[key] = raw if raw is not None else json.dumps(payload)
        return subprocess.run(["bash", "-c", self._gate_step()],
                              capture_output=True, text=True, check=False, env=env)

    def _assert_blocks(self, payload, *, names=(), raw=None):
        result = self._run_gate(payload, raw=raw)
        self.assertEqual(1, result.returncode,
                         f"gate must block {payload!r}; stdout={result.stdout!r} stderr={result.stderr!r}")
        self.assertIn("merge blocked", result.stdout + result.stderr)
        for name in names:
            self.assertIn(name, result.stdout + result.stderr,
                          f"the failure must name the offending job {name!r}")

    def _assert_passes(self, payload):
        result = self._run_gate(payload)
        self.assertEqual(0, result.returncode,
                         f"gate must pass {payload!r}; stdout={result.stdout!r} stderr={result.stderr!r}")

    @staticmethod
    def _needs(results, *, only_docs=None):
        """A `toJSON(needs)`-shaped payload: each result nested under its job."""
        payload = {name: {"result": result, "outputs": {}} for name, result in results.items()}
        payload["windows"] = {"result": "success", "outputs": {"unit": "success"}}
        if only_docs is not None:
            payload["docs-only"]["outputs"]["only_docs"] = only_docs
        return payload

    def test_windows_starts_independently_and_cannot_skip_product_tests(self):
        job = self.workflow_text.split("\n  windows:\n")[1].split("\n  ci:\n")[0]
        self.assertNotIn("    needs:", job)
        self.assertIn("fetch-depth: 2", job)
        self.assertIn("steps.unit.outcome", job)
        self.assertIn("Run Windows CLI batch smoke (PR)", job)
        payload = self._needs({"docs-only": "success", "ci": "success"})
        for result in ("skipped", "abandoned", "failure", "cancelled"):
            payload["windows"]["result"] = result
            self._assert_blocks(payload, names=("windows",))
        payload["windows"] = {"result": "success", "outputs": {"unit": "skipped"}}
        self._assert_blocks(payload, names=("windows",))
        for key in ("only_docs", "only_runner", "only_ci_scripts"):
            payload["docs-only"]["outputs"] = {key: "true"}
            self._assert_passes(payload)

    def test_runner_only_still_requires_ci(self):
        payload = self._needs({"docs-only": "success", "ci": "success"}, only_docs="false")
        payload["docs-only"]["outputs"]["only_runner"] = "true"
        self._assert_passes(payload)
        payload["ci"]["result"] = "skipped"
        self._assert_blocks(payload, names=("ci",))

    def test_ci_scripts_only_still_requires_ci(self):
        payload = self._needs({"docs-only": "success", "ci": "success"}, only_docs="false")
        payload["docs-only"]["outputs"]["only_ci_scripts"] = "true"
        self._assert_passes(payload)
        payload["ci"]["result"] = "skipped"
        self._assert_blocks(payload, names=("ci",))

    def test_runner_only_does_not_excuse_failed_checks(self):
        for job in ("docs-only", "ci"):
            payload = self._needs({"docs-only": "success", "ci": "success"}, only_docs="false")
            payload["docs-only"]["outputs"]["only_runner"] = "true"
            payload[job]["result"] = "failure"
            self._assert_blocks(payload, names=(job,))

    # --- the regression itself -------------------------------------------------

    def test_abandoned_ci_job_should_block_the_merge(self):
        """The exact #1377 shape: the caller's reusable workflow was abandoned."""
        self._assert_blocks(self._needs(
            {"docs-only": "success", "ci": "abandoned"}, only_docs="false"),
            names=("ci",))

    # --- allowlist totality ----------------------------------------------------

    def test_cancelled_job_should_block_the_merge(self):
        self._assert_blocks(self._needs(
            {"docs-only": "success", "ci": "cancelled"}), names=("ci",))

    def test_failed_job_should_block_the_merge(self):
        self._assert_blocks(self._needs(
            {"docs-only": "success", "ci": "failure"}), names=("ci",))

    def test_unrecognised_result_should_block_the_merge(self):
        """Allowlist by construction: a result nobody anticipated still blocks."""
        for result in ("timed_out", "startup_failure", "stale", "some_future_state"):
            with self.subTest(result=result):
                self._assert_blocks(self._needs(
                    {"docs-only": "success", "ci": result}), names=("ci",))

    def test_null_result_should_block_the_merge(self):
        """A job that never reported a result proves nothing."""
        self._assert_blocks(self._needs(
            {"docs-only": "success", "ci": None}), names=("ci",))

    def test_missing_job_should_block_the_merge(self):
        """A payload that omits a needed job must not pass by omission."""
        self._assert_blocks({"docs-only": {"result": "success", "outputs": {"only_docs": "true"}}},
                            names=("ci",))

    def test_unknown_job_should_block_the_merge(self):
        """A new entry in `needs` must be judged explicitly, not ignored."""
        payload = self._needs({"docs-only": "success", "ci": "success"})
        payload["security"] = {"result": "success", "outputs": {}}
        self._assert_blocks(payload, names=("security",))

    # --- skips must be justified ----------------------------------------------

    def test_skipped_docs_only_should_block_the_merge(self):
        """`docs-only` has no `if:`, so a skip means the run never executed."""
        self._assert_blocks(self._needs(
            {"docs-only": "skipped", "ci": "skipped"}), names=("docs-only",))

    def test_skipped_heavy_jobs_without_the_fast_path_should_block_the_merge(self):
        self._assert_blocks(self._needs(
            {"docs-only": "success", "ci": "skipped"}, only_docs="false"),
            names=("ci",))

    def test_skipped_heavy_jobs_without_any_only_docs_output_should_block_the_merge(self):
        self._assert_blocks(self._needs(
            {"docs-only": "success", "ci": "skipped"}), names=("ci",))

    # --- legitimate passes ----------------------------------------------------

    def test_all_success_should_pass(self):
        self._assert_passes(self._needs(
            {"docs-only": "success", "ci": "success"}, only_docs="false"))

    def test_docs_only_fast_path_should_pass(self):
        """On a docs-only PR the heavy jobs are deliberately skipped, not failed."""
        self._assert_passes(self._needs(
            {"docs-only": "success", "ci": "skipped"}, only_docs="true"))

    def test_bare_string_results_should_be_understood(self):
        """`needs.*.result` can arrive without the nesting; both shapes must work."""
        self._assert_passes({"docs-only": "success", "ci": "success", "windows": {"result": "success", "outputs": {"unit": "success"}}})
        self._assert_blocks({"docs-only": "success", "ci": "abandoned"},
                            names=("ci",))

    # --- fail closed ----------------------------------------------------------

    def test_empty_results_should_block_the_merge(self):
        result = self._run_gate({})
        self.assertEqual(1, result.returncode)
        self.assertIn("No required job results", result.stdout)
        self.assertNotIn("Traceback", result.stdout + result.stderr)

    def test_absent_results_should_be_reported_cleanly_not_crash(self):
        """A payload that is valid JSON but not an object must block with a
        message, not a traceback: the gate log is the incident record."""
        for payload in ([], "success", 0):
            with self.subTest(payload=payload):
                result = self._run_gate(payload)
                self.assertEqual(1, result.returncode,
                                 f"gate must block {payload!r}; stdout={result.stdout!r}")
                self.assertIn("No required job results", result.stdout)
                self.assertNotIn("Traceback", result.stdout + result.stderr)

    def test_malformed_json_should_block_the_merge(self):
        """Fail closed: an unreadable payload must never read as a pass."""
        self._assert_blocks(None, raw="not json at all")

    def test_absent_payload_should_block_the_merge(self):
        result = self._run_gate(None, drop_payload=True)
        self.assertEqual(1, result.returncode,
                         f"an absent payload must block; stdout={result.stdout!r}")

    # --- the wiring and the guard-the-guard -----------------------------------

    def test_the_step_should_pass_the_whole_needs_object(self):
        """The gate needs per-job names and `docs-only`'s output, not just results."""
        self.assertEqual("REQUIRED_JOBS_JSON", self._payload_env_key())

    def test_the_gate_should_report_what_it_saw(self):
        """The payload echo is what made #1377 diagnosable at all."""
        result = self._run_gate(self._needs(
            {"docs-only": "success", "ci": "success"}, only_docs="false"))
        self.assertIn("Required job results:", result.stdout)
        self.assertIn('"ci"', result.stdout)

    def test_the_gate_should_decide_by_allowlist_not_by_name(self):
        """Guard the guard: the pre-#1377 gate grepped for result names.

        The behavioural tests above already prove the allowlist is total, but a
        future edit that reintroduced a name blocklist *and* adjusted the tests
        would be invisible here without pinning the shape.
        """
        script = self._gate_step()
        # The comments explain the old blocklist by name; only the code decides,
        # so a mention in prose must not trip the check.
        code = "\n".join(line for line in script.splitlines()
                         if not line.lstrip().startswith("#"))
        self.assertNotIn("grep", code,
                         "the gate must decide by allowlist, not by matching result names")
        self.assertIn('"docs-only": {"success"}', code,
                      "docs-only must be allowed only as `success`")

    def test_the_gate_should_receive_every_declared_needed_job(self):
        """The payload must carry every `needs` entry, or one could go unevaluated."""
        self.assertIn("toJSON(needs)", self.workflow_text)
        ci_gate = self.workflow_text.split("ci-gate:", 1)[1]
        needs_line = re.search(r"needs:\s*\[([^\]]*)\]", ci_gate)
        self.assertIsNotNone(needs_line, "ci-gate must declare its needs")
        declared = {part.strip() for part in needs_line.group(1).split(",") if part.strip()}
        self.assertEqual({"docs-only", "ci", "windows"}, declared)
        for job in declared:
            self.assertIn(f'"{job}":', self._gate_step(),
                          f"{job} is in `needs` but the gate has no rule for it")


class FormatTests(unittest.TestCase):
    def test_format_workers_check_complementary_rules(self):
        workflow = (ROOT / ".github/workflows/ci.yml").read_text(encoding="utf-8")
        job = workflow.split("\n  dotnet-format:\n", 1)[1].split("\n  runner-tests:", 1)[0]
        self.assertIn("filter: [--diagnostics, --exclude-diagnostics]", job)
        self.assertIn("FILTER: ${{ matrix.filter }}", job)
        self.assertIn('dotnet format --verify-no-changes --no-restore "$FILTER" CA5403 CA5390', job)


if __name__ == "__main__":
    unittest.main()
