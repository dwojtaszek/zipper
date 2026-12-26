"""Contract and behavioral tests for local developer workflow improvements:
1. dev.sh / dev.bat smart diff-aware CLI wrapper
2. Parallel standalone suite runner in tests/run-tests.sh
3. Content-hash mutant result caching in tests/run-mutation-smoke.sh
4. Auto-sync Git hooks via Directory.Build.props and setup-hook.{sh,bat}
5. Temp-dir cleanup, RETURN trap, and errexit guards in E2E/mutation scripts
"""
from __future__ import annotations

import os
import re
import shutil
import subprocess
import tempfile
import unittest
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]


def _has_dotnet_sdk() -> bool:
    if shutil.which("dotnet") is None:
        return False
    res = subprocess.run(
        ["dotnet", "--version"],
        cwd=ROOT,
        capture_output=True,
        text=True,
        check=False,
    )
    return res.returncode == 0


def _has_compatible_dotnet_sdk() -> bool:
    return (ROOT / "src/obj/project.assets.json").is_file() and _has_dotnet_sdk()


@unittest.skipIf(os.name == "nt" or shutil.which("bash") is None, "POSIX bash execution boundary")
class DevCliAndLocalWorkflowTests(unittest.TestCase):
    def _run_dev(self, *args: str) -> subprocess.CompletedProcess[str]:
        return subprocess.run(
            ["bash", str(ROOT / "dev.sh"), *args],
            cwd=ROOT,
            capture_output=True,
            text=True,
            check=False,
        )

    def test_ephyra_rust_changes_select_local_complexity_gate(self):
        result = self._run_dev("check", "--dry-run", "--files", "tools/ephyra-harness/src/lib.rs")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("Check diff complexity", result.stdout)
        self.assertIn("Run CI workflow contract tests", result.stdout)
        self.assertIn("Run workflow artifact handling check", result.stdout)
        self.assertIn("Run DocsDriftTests", result.stdout)
        self.assertNotIn("Run unit + property tests", result.stdout)

    def test_dev_cli_docs_only_runs_only_docs_drift_tests(self):
        res = self._run_dev("check", "--dry-run", "--files", "README.md,docs/cicd.md")
        self.assertEqual(res.returncode, 0, res.stderr)
        self.assertIn("Build solution (Release)", res.stdout)
        self.assertIn("Run DocsDriftTests", res.stdout)
        self.assertNotIn("Run unit + property tests", res.stdout)
        self.assertNotIn("Run incremental mutation smoke", res.stdout)
        self.assertNotIn("Run basic E2E smoke", res.stdout)

    def test_all_runs_cheap_contract_checks_before_build(self):
        result = self._run_dev('all', '--dry-run')
        self.assertEqual(result.returncode, 0, result.stderr)
        for label in ('Validate E2E .sh/.bat parity', 'Run CI workflow contract tests'):
            self.assertLess(result.stdout.index(label), result.stdout.index('Build solution (Release)'))

    def test_dev_cli_rejects_unknown_command(self):
        res = self._run_dev("tset")
        self.assertNotEqual(res.returncode, 0)
        self.assertIn("Unknown command", res.stderr)

    def test_dev_cli_rejects_unresolved_base_ref(self):
        res = self._run_dev("check", "--dry-run", "--base", "nonexistent-ref-xyz-12345")
        self.assertNotEqual(res.returncode, 0)
        self.assertIn("Cannot resolve base ref", res.stderr)

    def test_dev_cli_sonar_honours_dry_run(self):
        with tempfile.TemporaryDirectory() as tmpdir:
            root = Path(tmpdir)
            (root / ".github/scripts").mkdir(parents=True)
            shutil.copy(ROOT / "dev.sh", root / "dev.sh")
            marker = root / "sonar_called"
            (root / ".github/scripts/check-sonar.py").write_text(
                f'from pathlib import Path\nPath({str(marker)!r}).write_text("called", encoding="utf-8")\n',
                encoding="utf-8",
            )
            res = subprocess.run(
                ["bash", str(root / "dev.sh"), "sonar", "--dry-run"],
                cwd=root,
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(res.returncode, 0, res.stderr)
            self.assertIn("[dry-run] Query SonarCloud quality gate", res.stdout)
            self.assertFalse(marker.exists(), "check-sonar.py must not be invoked during --dry-run")

    def test_dev_cli_analyzer_changes_run_analyzer_tests_without_mutation(self):
        res = self._run_dev(
            "check",
            "--dry-run",
            "--files",
            "src/Zipper.Analyzers/SampleAnalyzer.cs",
        )
        self.assertEqual(res.returncode, 0, res.stderr)
        self.assertIn("Build solution (Release)", res.stdout)
        self.assertIn("Verify code formatting", res.stdout)
        self.assertIn("dotnet format --verify-no-changes zipper.sln --no-restore", res.stdout)
        self.assertIn("Run Roslyn analyzer tests", res.stdout)
        self.assertIn("Check diff complexity", res.stdout)
        self.assertNotIn("Run incremental mutation smoke", res.stdout)
        self.assertNotIn("Run basic E2E smoke", res.stdout)

    def test_dev_cli_editorconfig_and_python_test_routing(self):
        editorconfig_res = self._run_dev("check", "--dry-run", "--files", ".editorconfig")
        self.assertEqual(editorconfig_res.returncode, 0, editorconfig_res.stderr)
        self.assertIn("Build solution (Release)", editorconfig_res.stdout)
        self.assertIn("Verify code formatting", editorconfig_res.stdout)
        self.assertIn("Run Roslyn analyzer tests", editorconfig_res.stdout)

        with tempfile.TemporaryDirectory() as fake_bin:
            ruff_stub = Path(fake_bin) / "ruff"
            ruff_stub.write_text("#!/bin/sh\nexit 0\n", encoding="utf-8")
            ruff_stub.chmod(0o755)
            env = os.environ.copy()
            env["PATH"] = f"{fake_bin}{os.pathsep}{env.get('PATH', '')}"
            py_res = subprocess.run(
                ["bash", str(ROOT / "dev.sh"), "check", "--dry-run", "--files", "tests/test_validate_load_file_format.py"],
                cwd=ROOT,
                env=env,
                capture_output=True,
                text=True,
                check=False,
            )
        self.assertEqual(py_res.returncode, 0, py_res.stderr)
        self.assertIn("Run Python lint (ruff)", py_res.stdout)

    def test_dev_cli_production_cs_changes_build_once_and_run_all_code_gates(self):
        res = self._run_dev("check", "--dry-run", "--files", "src/Program.cs")
        self.assertEqual(res.returncode, 0, res.stderr)
        self.assertEqual(
            res.stdout.count("Build solution (Release)"),
            1,
            "dev.sh must build Release only once across all gates",
        )
        self.assertIn("Verify code formatting", res.stdout)
        self.assertIn("Run unit + property tests", res.stdout)
        self.assertIn("Run incremental mutation smoke", res.stdout)
        self.assertIn("Run basic E2E smoke", res.stdout)
        self.assertNotIn("Run DocsDriftTests", res.stdout)

    def test_dev_cli_modified_e2e_script_runs_parity_and_specific_script(self):
        res = self._run_dev(
            "check",
            "--dry-run",
            "--files",
            "tests/test-bates-numbering.sh",
        )
        self.assertEqual(res.returncode, 0, res.stderr)
        self.assertIn("Validate E2E .sh/.bat parity", res.stdout)
        self.assertIn("bash tests/validate-e2e-parity.sh --strict", res.stdout)
        self.assertIn("Run DocsDriftTests", res.stdout)
        self.assertIn("Run modified E2E script (tests/test-bates-numbering.sh)", res.stdout)

    def test_dev_cli_explicit_subcommands_dry_run(self):
        res_all = self._run_dev("all", "--dry-run")
        self.assertEqual(res_all.returncode, 0, res_all.stderr)
        self.assertEqual(res_all.stdout.count("Build solution (Release)"), 1)
        self.assertEqual(res_all.stdout.count("Run zipper-runner tests"), 1)
        self.assertIn("Run Roslyn analyzer tests", res_all.stdout)
        self.assertIn("Run incremental mutation smoke", res_all.stdout)
        self.assertIn("Run basic E2E smoke", res_all.stdout)

        res_e2e_full = self._run_dev("e2e", "--full", "--dry-run")
        self.assertEqual(res_e2e_full.returncode, 0, res_e2e_full.stderr)
        self.assertIn("Run full E2E suite", res_e2e_full.stdout)

    def test_run_tests_sh_supports_parallel_and_serial_flags(self):
        run_tests_text = (ROOT / "tests/run-tests.sh").read_text(encoding="utf-8")
        self.assertIn("RUN_TESTS_JOBS", run_tests_text)
        self.assertIn("run_standalone_suite", run_tests_text)
        self.assertIn("flush_parallel_suites", run_tests_text)
        self.assertIn("--serial", run_tests_text)

    def test_mutation_smoke_supports_content_hash_cache(self):
        mutation_text = (ROOT / "tests/run-mutation-smoke.sh").read_text(encoding="utf-8")
        self.assertIn("MUTATION_SMOKE_CACHE", mutation_text)
        self.assertIn("MUTATION_CACHE_DIR", mutation_text)
        self.assertIn("--no-cache", mutation_text)
        self.assertIn(r"'s/\|\|/\&\&/'", mutation_text)
        self.assertIn("compile_${compile_key}", mutation_text)
        self.assertIn("killed_targeted_${targeted_key}", mutation_text)
        self.assertIn("killed_full_${full_key}", mutation_text)
        self.assertIn("-p:RunAnalyzers=false", mutation_text)
        self.assertIn("-p:RunAnalyzersDuringBuild=false", mutation_text)

    def test_directory_build_props_auto_syncs_git_hooks_locally_only(self):
        props_text = (ROOT / "Directory.Build.props").read_text(encoding="utf-8")
        xml_root = ET.fromstring(props_text)
        targets = {t.attrib.get("Name"): t for t in xml_root.findall("Target")}
        self.assertIn("SyncGitHooks", targets)
        self.assertIn("SyncGitHooksWorktree", targets)
        allowed_exec_attrs = {"Command", "Condition", "IgnoreExitCode", "IgnoreStandardErrorWarningFormat"}
        for target_name in ("SyncGitHooks", "SyncGitHooksWorktree"):
            exec_nodes = targets[target_name].findall("Exec")
            self.assertEqual(len(exec_nodes), 2)
            for node in exec_nodes:
                self.assertTrue(set(node.attrib).issubset(allowed_exec_attrs), node.attrib)
                self.assertEqual(node.attrib.get("IgnoreExitCode"), "true")
                self.assertEqual(node.attrib.get("IgnoreStandardErrorWarningFormat"), "true")

        self.assertIn("'$(ContinuousIntegrationBuild)' != 'true'", props_text)
        self.assertIn("'$(MSBuildProjectName)' == 'Zipper'", props_text)
        self.assertIn("setup-hook.sh", props_text)
        self.assertIn("setup-hook.bat", props_text)
        self.assertNotIn("IgnoreExitError", props_text)

        res = subprocess.run(
            ["bash", str(ROOT / "setup-hook.sh"), "--quiet"],
            cwd=ROOT,
            capture_output=True,
            text=True,
            check=False,
        )
        self.assertEqual(res.returncode, 0, res.stderr)
        self.assertEqual(res.stdout.strip(), "")

    @unittest.skipUnless(_has_compatible_dotnet_sdk(), "Compatible .NET SDK and restored project required")
    def test_directory_build_props_msbuild_sync_git_hooks_targets_succeed(self):
        for target in ("SyncGitHooks", "SyncGitHooksWorktree"):
            msbuild_res = subprocess.run(
                ["dotnet", "build", str(ROOT / "src/Zipper.csproj"), f"-t:{target}", "--nologo", "--no-restore"],
                cwd=ROOT,
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(msbuild_res.returncode, 0, msbuild_res.stdout + msbuild_res.stderr)

    def test_dev_cli_falls_back_gracefully_when_default_main_ref_missing(self):
        with tempfile.TemporaryDirectory() as tmpdir:
            tmp_path = Path(tmpdir)
            for rel in ("dev.sh", "setup-hook.sh"):
                dst = tmp_path / rel
                dst.write_text((ROOT / rel).read_text(encoding="utf-8"), encoding="utf-8")
                dst.chmod(0o755)
            (tmp_path / ".github/scripts").mkdir(parents=True)
            for helper in ("change-scope.py", "run-check.py"):
                shutil.copy(ROOT / ".github/scripts" / helper, tmp_path / ".github/scripts" / helper)
            subprocess.run(["git", "init", "-b", "feature-only"], cwd=tmp_path, check=True, capture_output=True)
            subprocess.run(["git", "config", "user.email", "test@example.com"], cwd=tmp_path, check=True)
            subprocess.run(["git", "config", "user.name", "Test"], cwd=tmp_path, check=True)
            (tmp_path / "README.md").write_text("# test\n", encoding="utf-8")
            subprocess.run(["git", "add", "README.md"], cwd=tmp_path, check=True)
            subprocess.run(["git", "commit", "-m", "initial"], cwd=tmp_path, check=True, capture_output=True)
            (tmp_path / "README.md").write_text("# updated\n", encoding="utf-8")

            res = subprocess.run(
                ["bash", str(tmp_path / "dev.sh"), "check", "--dry-run"],
                cwd=tmp_path,
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(res.returncode, 0, res.stderr)
            self.assertIn("falling back to 'HEAD'", res.stderr)
            self.assertIn("DocsDriftTests", res.stdout)

    def test_check_zipper_runner_only_runs_runner_tests_and_docs_drift(self):
        res = self._run_dev(
            "check",
            "--dry-run",
            "--files",
            ".zipper-runner/runner.py,.zipper-runner/plugins/opencode.py",
        )
        self.assertEqual(res.returncode, 0, res.stderr)
        self.assertIn("Run zipper-runner tests", res.stdout)
        self.assertIn("Run DocsDriftTests", res.stdout)
        self.assertIn("Check diff complexity", res.stdout)
        self.assertNotIn("Run unit + property tests", res.stdout)

    def test_dev_cli_wait_for_reviews_triggers_ci_tests_and_shell_lint(self):
        res = self._run_dev("check", "--dry-run", "--files", "tests/wait-for-reviews.sh")
        self.assertEqual(res.returncode, 0, res.stderr)
        self.assertIn("Run CI workflow contract tests", res.stdout)
        self.assertIn("Validate E2E .sh/.bat parity", res.stdout)
        if shutil.which("shellcheck"):
            self.assertIn("Run shell lint (shellcheck)", res.stdout)

    def test_dev_cli_test_unified_workflow_retains_script_and_ci_tests(self):
        res = self._run_dev("check", "--dry-run", "--files", "tests/test-unified-workflow.sh")
        self.assertEqual(res.returncode, 0, res.stderr)
        self.assertIn("Run CI workflow contract tests", res.stdout)
        self.assertIn("Run modified E2E script (tests/test-unified-workflow.sh)", res.stdout)

    def test_dev_cli_pi_lens_config_does_not_force_dotnet_build(self):
        res = self._run_dev("check", "--dry-run", "--files", ".pi-lens.json")
        self.assertEqual(res.returncode, 0, res.stderr)
        self.assertNotIn("Build solution (Release)", res.stdout)

    def test_dev_cli_ruff_toml_triggers_python_lint(self):
        res = self._run_dev("check", "--dry-run", "--files", "ruff.toml")
        self.assertEqual(res.returncode, 0, res.stderr)
        self.assertNotIn("Build solution (Release)", res.stdout)
        if shutil.which("ruff"):
            self.assertIn("Run Python lint (ruff)", res.stdout)

    def test_dev_cli_typesafe_tools_trigger_typesafe_audit_and_python_lint(self):
        for changed in (
            "tools/typesafe-audit/triage/apply_labels.py",
            ".github/workflows/typesafe-issue-triage.yml",
        ):
            with self.subTest(changed=changed):
                res = self._run_dev("check", "--dry-run", "--files", changed)
                self.assertEqual(res.returncode, 0, res.stderr)
                self.assertIn("Run CI workflow contract tests", res.stdout)
                self.assertIn("Run TypeSafe audit E2E check", res.stdout)
                if changed.endswith(".py") and shutil.which("ruff"):
                    self.assertIn("Run Python lint (ruff)", res.stdout)

    def test_run_tests_sh_return_trap_handles_spaces_and_clears_return_trap(self):
        import zipfile

        run_tests_lines = (ROOT / "tests/run-tests.sh").read_text(encoding="utf-8").splitlines()
        self.assertIn("# --- Helper Functions ---", run_tests_lines)
        self.assertIn("# --- Test Cases ---", run_tests_lines)
        start_idx = run_tests_lines.index("# --- Helper Functions ---")
        end_idx = run_tests_lines.index("# --- Test Cases ---")
        helpers_src = "\n".join(run_tests_lines[start_idx:end_idx])

        with tempfile.TemporaryDirectory() as tmpdir:
            root = Path(tmpdir)
            spaced_tmp = root / "sp ace tmp"
            spaced_tmp.mkdir()
            test_dir = root / "case"
            test_dir.mkdir()
            zip_path = test_dir / "archive.zip"
            dat_bytes = b"\xef\xbb\xbfControl Number\x14File Path\nDOC1\x14a.pdf\n"
            with zipfile.ZipFile(zip_path, "w") as zf:
                zf.writestr("loadfile.dat", dat_bytes)
                zf.writestr("a.pdf", b"%PDF")

            script = root / "run_helper.sh"
            script.write_text(
                "#!/usr/bin/env bash\n"
                "set -euo pipefail\n"
                "TOTAL_FAILURES=0\n"
                "AGGREGATE_FAILURE=0\n"
                f"{helpers_src}\n"
                f'verify_load_file_included "{test_dir}" 1 "Control Number,File Path" "pdf" "UTF-8"\n'
                'echo "TRAP_AFTER=$(trap -p RETURN)"\n'
                'echo "AGG=$AGGREGATE_FAILURE FAIL=$TOTAL_FAILURES"\n',
                encoding="utf-8",
            )
            env = os.environ.copy()
            env["TMPDIR"] = str(spaced_tmp)
            res = subprocess.run(
                ["bash", str(script)],
                cwd=ROOT,
                env=env,
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(res.returncode, 0, res.stdout + res.stderr)
            self.assertIn("TRAP_AFTER=\n", res.stdout)
            self.assertIn("AGG=0 FAIL=0", res.stdout)
            self.assertEqual(list(spaced_tmp.iterdir()), [], f"Leaked temp dir: {list(spaced_tmp.iterdir())}")

    def test_stress_large_loadfile_return_trap_handles_spaces_and_clears_return_trap(self):
        import zipfile

        with tempfile.TemporaryDirectory() as tmpdir:
            root = Path(tmpdir)
            spaced_tmp = root / "sp ace tmp"
            spaced_tmp.mkdir()
            out_dir = root / "out"
            out_dir.mkdir()
            fake_bin = root / "bin"
            fake_bin.mkdir()

            sample_zip = root / "sample.zip"
            with zipfile.ZipFile(sample_zip, "w") as zf:
                zf.writestr("loadfile.dat", b"Control Number\nDOC1\n")

            dotnet_stub = fake_bin / "dotnet"
            dotnet_stub.write_text(
                "#!/usr/bin/env bash\n"
                'out=""\n'
                'while [[ $# -gt 0 ]]; do\n'
                '  if [[ "$1" == "--output-path" ]]; then out="$2"; shift 2; else shift; fi\n'
                "done\n"
                f'cp "{sample_zip}" "$out/archive.zip"\n',
                encoding="utf-8",
            )
            dotnet_stub.chmod(0o755)

            env = os.environ.copy()
            env["TMPDIR"] = str(spaced_tmp)
            env["PATH"] = f"{fake_bin}{os.pathsep}{env.get('PATH', '')}"
            env["OUTPUT_DIR"] = str(out_dir)
            env["FILE_COUNT"] = "1"
            res = subprocess.run(
                [
                    "bash",
                    "-c",
                    f'source "{ROOT / "tests/stress/stress-large-loadfile.sh"}"; '
                    'run_scenario_2_embedded_utf8 && '
                    'echo "TRAP_AFTER=$(trap -p RETURN)"',
                ],
                cwd=ROOT,
                env=env,
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(res.returncode, 0, res.stdout + res.stderr)
            self.assertIn("TRAP_AFTER=\n", res.stdout)
            self.assertEqual(list(spaced_tmp.iterdir()), [], f"Leaked temp dir: {list(spaced_tmp.iterdir())}")

    def _setup_mutation_smoke_sandbox(self, work: Path) -> tuple[Path, Path, str]:
        subprocess.run(["git", "init", "-q"], cwd=work, check=True)
        subprocess.run(["git", "config", "user.email", "test@example.com"], cwd=work, check=True)
        subprocess.run(["git", "config", "user.name", "Test"], cwd=work, check=True)
        (work / "tests").mkdir()
        (work / "src/Zipper.Tests/obj").mkdir(parents=True)
        shutil.copy(ROOT / "tests/run-mutation-smoke.sh", work / "tests/run-mutation-smoke.sh")
        (work / "Directory.Build.props").write_text("<Project />\n", encoding="utf-8")
        (work / "global.json").write_text("{}\n", encoding="utf-8")
        (work / "BannedSymbols.txt").write_text("", encoding="utf-8")
        (work / "src/Zipper.Tests/Zipper.Tests.csproj").write_text("<Project />\n", encoding="utf-8")
        (work / "src/Zipper.Tests/obj/project.assets.json").write_text("{}\n", encoding="utf-8")
        prog = work / "src/Program.cs"
        prog.write_text("class P { static bool Same(int a, int b) => false; }\n", encoding="utf-8")
        subprocess.run(["git", "add", "."], cwd=work, check=True)
        subprocess.run(["git", "commit", "--no-gpg-sign", "-qm", "init"], cwd=work, check=True)
        modified_source = "class P { static bool Same(int a, int b) => a == b; }\n"
        prog.write_text(modified_source, encoding="utf-8")
        fake_bin = work / "bin"
        fake_bin.mkdir()
        return prog, fake_bin, modified_source

    def test_mutation_smoke_never_enables_errexit_mid_script(self):
        with tempfile.TemporaryDirectory() as tmpdir:
            work = Path(tmpdir)
            _, fake_bin, _ = self._setup_mutation_smoke_sandbox(work)
            dotnet_stub = fake_bin / "dotnet"
            dotnet_stub.write_text(
                "#!/usr/bin/env bash\n"
                'if [[ "$1" == "build" ]] && ! grep -q "a == b" src/Program.cs; then exit 1; fi\n'
                "exit 0\n",
                encoding="utf-8",
            )
            dotnet_stub.chmod(0o755)

            env = os.environ.copy()
            env["PATH"] = f"{fake_bin}{os.pathsep}{env.get('PATH', '')}"
            res = subprocess.run(
                [
                    "bash",
                    "-c",
                    "PS4='|OPTS=$- '; set -x; . tests/run-mutation-smoke.sh --no-cache --base HEAD",
                ],
                cwd=work,
                env=env,
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(res.returncode, 0, res.stdout + res.stderr)
            # Bash repeats the first PS4 character for nested traces (`||OPTS=`),
            # so strip the marker before filtering or those lines are dropped.
            opts_lines = [
                line.lstrip("|")
                for line in res.stderr.splitlines()
                if line.lstrip("|").startswith("OPTS=")
            ]
            self.assertTrue(opts_lines, "Expected PS4 OPTS trace lines")
            errexit_lines = [line for line in opts_lines if "e" in line.split()[0].split("=", 1)[1]]
            self.assertEqual(errexit_lines, [], f"errexit unexpectedly enabled: {errexit_lines[:5]}")

    def test_run_goldens_cleans_actual_fixture_on_early_exit(self):
        with tempfile.TemporaryDirectory() as tmpdir:
            root = Path(tmpdir)
            goldens = root / "goldens"
            (goldens / "lib").mkdir(parents=True)
            (goldens / "fixtures/s1").mkdir(parents=True)
            shutil.copy(ROOT / "tests/goldens/run-goldens.sh", goldens / "run-goldens.sh")
            (goldens / "scenarios.tsv").write_text(
                "scenario_name | cli_args | seed | description\ns1 | --type pdf | 42 | test\n",
                encoding="utf-8",
            )
            marker = root / "manifest_reached"
            (goldens / "lib/sha-manifest.sh").write_text(
                f'#!/usr/bin/env bash\n: > "{marker}"\nexit 1\n',
                encoding="utf-8",
            )
            (goldens / "lib/sha-manifest.sh").chmod(0o755)

            zipper_stub = root / "zipper"
            zipper_stub.write_text("#!/usr/bin/env bash\necho ok > out.dat\n", encoding="utf-8")
            zipper_stub.chmod(0o755)

            tmp_sandbox = root / "sandbox_tmp"
            tmp_sandbox.mkdir()
            env = os.environ.copy()
            env["TMPDIR"] = str(tmp_sandbox)
            env["ZIPPER_CLI"] = str(zipper_stub)

            res = subprocess.run(
                ["bash", str(goldens / "run-goldens.sh")],
                cwd=root,
                env=env,
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertNotEqual(res.returncode, 0)
            self.assertIn("==> scenario: s1", res.stdout, res.stdout + res.stderr)
            self.assertTrue(marker.exists(), "Expected run-goldens.sh to reach sha-manifest.sh failure")
            self.assertEqual(list(tmp_sandbox.iterdir()), [], f"Leaked temp dir: {list(tmp_sandbox.iterdir())}")

    def test_source_driven_cleans_scratch_dir_on_early_exit(self):
        import zipfile

        with tempfile.TemporaryDirectory() as tmpdir:
            root = Path(tmpdir)
            tests_dir = root / "tests"
            tests_dir.mkdir()
            shutil.copy(ROOT / "tests/test-source-driven.sh", tests_dir / "test-source-driven.sh")
            shutil.copy(ROOT / "tests/_zipper-cli.sh", tests_dir / "_zipper-cli.sh")

            sample_zip = root / "sample.zip"
            with zipfile.ZipFile(sample_zip, "w") as zf:
                zf.writestr("docs/a.pdf", b"%PDF")

            zipper_stub = root / "zipper"
            zipper_stub.write_text(
                "#!/usr/bin/env bash\n"
                'out=""\n'
                'while [[ $# -gt 0 ]]; do\n'
                '  if [[ "$1" == "--output-path" ]]; then out="$2"; shift 2; else shift; fi\n'
                "done\n"
                'mkdir -p "$out"\n'
                f'cp "{sample_zip}" "$out/archive.zip"\n'
                'printf "þControl Numberþ\\x14þFile Pathþ\\x14þFile Typeþ\\n'
                'þCTRL-001þ\\x14þdocs/a.pdfþ\\x14þPDFþ\\n'
                'þCTRL-002þ\\x14þb.emlþ\\x14þEMLþ\\n'
                'þCTRL-003þ\\x14þdeep/nested/c.tiffþ\\x14þTIFFþ\\n" > "$out/loadfile.dat"\n'
                'touch "$out/loadfile.opt"\n',
                encoding="utf-8",
            )
            zipper_stub.chmod(0o755)

            fake_bin = root / "bin"
            fake_bin.mkdir()
            extract_marker = root / "extract_dir.txt"
            unzip_stub = fake_bin / "unzip"
            unzip_stub.write_text(
                "#!/usr/bin/env bash\n"
                'if [[ "${1:-}" == "-l" ]]; then\n'
                '  if [[ "${2:-}" == *"csv_archive"* ]]; then\n'
                '    printf "docs/a.pdf\\nb.eml\\ndeep/nested/c.tiff\\n"\n'
                '  else\n'
                '    printf "root.pdf\\nfolder_a/inner.eml\\nfolder_a/deep/x.tiff\\n"\n'
                '  fi\n'
                "  exit 0\n"
                "fi\n"
                'if [[ "${1:-}" == "-q" ]]; then\n'
                '  dest=""\n'
                '  while [[ $# -gt 0 ]]; do\n'
                '    if [[ "$1" == "-d" ]]; then dest="$2"; shift 2; else shift; fi\n'
                "  done\n"
                f'  printf "%s\\n" "$dest" > "{extract_marker}"\n'
                "  exit 1\n"
                "fi\n"
                "exit 1\n",
                encoding="utf-8",
            )
            unzip_stub.chmod(0o755)

            tmp_sandbox = root / "sandbox_tmp"
            tmp_sandbox.mkdir()
            env = os.environ.copy()
            env["TMPDIR"] = str(tmp_sandbox)
            env["ZIPPER_EXECUTABLE"] = str(zipper_stub)
            env["PATH"] = f"{fake_bin}{os.pathsep}{env.get('PATH', '')}"

            res = subprocess.run(
                ["bash", str(tests_dir / "test-source-driven.sh")],
                cwd=root,
                env=env,
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertNotEqual(res.returncode, 0)
            self.assertIn("Test Case 1: Source CSV archive passed", res.stdout, res.stdout + res.stderr)
            self.assertTrue(extract_marker.exists(), "Expected Case 2 unzip -q extraction failure to be reached")
            recorded_scratch = Path(extract_marker.read_text(encoding="utf-8").strip())
            self.assertEqual(recorded_scratch.parent, tmp_sandbox)
            self.assertFalse(recorded_scratch.exists(), f"Leaked recorded scratch dir: {recorded_scratch}")
            self.assertEqual(list(tmp_sandbox.iterdir()), [], f"Leaked temp dir: {list(tmp_sandbox.iterdir())}")

    def test_dev_sh_reuses_single_log_dir_per_invocation(self):
        with tempfile.TemporaryDirectory() as tmpdir:
            root = Path(tmpdir)
            fake_bin = root / "bin"
            fake_bin.mkdir()
            for tool in ("dotnet", "ruff", "shellcheck", "actionlint"):
                stub = fake_bin / tool
                stub.write_text("#!/usr/bin/env bash\nexit 0\n", encoding="utf-8")
                stub.chmod(0o755)

            tmp_sandbox = root / "sandbox_tmp"
            tmp_sandbox.mkdir()
            env = os.environ.copy()
            env.pop("DEV_CHECK_LOG_DIR", None)
            env["TMPDIR"] = str(tmp_sandbox)
            env["PATH"] = f"{fake_bin}{os.pathsep}{env.get('PATH', '')}"

            res = subprocess.run(
                ["bash", str(ROOT / "dev.sh"), "lint"],
                cwd=ROOT,
                env=env,
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(res.returncode, 0, res.stdout + res.stderr)
            log_dirs = list(tmp_sandbox.glob("zipper-dev.*"))
            self.assertEqual(len(log_dirs), 1, f"Expected 1 reused log dir, got: {log_dirs}")
            self.assertGreaterEqual(len(list(log_dirs[0].glob("check.*"))), 2)

    @unittest.skipUnless(_has_dotnet_sdk(), "Compatible .NET SDK required")
    def test_artifact_metadata_guards_missing_args_missing_file_and_non_managed_pe(self):
        build = subprocess.run(
            ["dotnet", "build", str(ROOT / "tools/artifact-metadata/artifact-metadata.csproj"), "-c", "Release", "--nologo"],
            cwd=ROOT,
            capture_output=True,
            text=True,
            check=False,
        )
        self.assertEqual(build.returncode, 0, build.stdout + build.stderr)
        tool_dll = ROOT / "tools/artifact-metadata/bin/Release/net10.0/artifact-metadata.dll"

        def run_tool(*args: str) -> subprocess.CompletedProcess[str]:
            return subprocess.run(
                ["dotnet", str(tool_dll), *args],
                cwd=ROOT,
                capture_output=True,
                text=True,
                check=False,
            )

        no_args = run_tool()
        self.assertNotEqual(no_args.returncode, 0)
        self.assertIn("Usage: artifact-metadata", no_args.stderr)

        with tempfile.TemporaryDirectory() as tmpdir:
            tmp = Path(tmpdir)
            missing = run_tool(str(tmp / "missing.dll"))
            self.assertNotEqual(missing.returncode, 0)
            self.assertIn("Assembly file not found", missing.stderr)

            # Minimal valid PE32 header with 0 data directories (HasMetadata == false).
            pe_bytes = bytearray(0x200)
            pe_bytes[0:2] = b"MZ"
            pe_bytes[0x3C:0x40] = (0x80).to_bytes(4, "little")
            pe_bytes[0x80:0x84] = b"PE\x00\x00"
            pe_bytes[0x84:0x86] = (0x014C).to_bytes(2, "little")  # x86
            pe_bytes[0x94:0x96] = (0x00E0).to_bytes(2, "little")  # SizeOfOptionalHeader
            pe_bytes[0x96:0x98] = (0x0102).to_bytes(2, "little")  # Characteristics
            pe_bytes[0x98:0x9A] = (0x010B).to_bytes(2, "little")  # PE32 magic
            native_pe = tmp / "native.dll"
            native_pe.write_bytes(bytes(pe_bytes))

            non_managed = run_tool(str(native_pe))
            self.assertNotEqual(non_managed.returncode, 0)
            self.assertIn("PE file does not contain .NET metadata", non_managed.stderr)
            self.assertNotIn("Invalid PE or metadata image", non_managed.stderr)

    def test_dev_bat_options_and_test_arg_forwarding_parity(self):
        dev_bat = (ROOT / "dev.bat").read_text(encoding="utf-8")
        for flag in ("--base", "--files", "--dry-run", "--full", "--all", "--help"):
            self.assertIn(flag, dev_bat, f"dev.bat missing option {flag}")
        self.assertIn("EXTRA_ARGS", dev_bat)
        self.assertIn("!EXTRA_ARGS!", dev_bat)
        self.assertIn("[dry-run]", dev_bat)
        self.assertIn("dotnet test src\\Zipper.Tests\\Zipper.Tests.csproj", dev_bat)
        run_step = dev_bat.split("\n:run_step", 1)[1]
        exec_line = "\n%* %_STEP_INVOKE_EXTRA%\n"
        self.assertIn(exec_line, run_step)
        self.assertLess(
            run_step.index("DisableDelayedExpansion"),
            run_step.index(exec_line),
            "run_step must disable delayed expansion before expanding %*",
        )
        labels = set(re.findall(r"^:(\w+)", dev_bat, re.MULTILINE))
        targets = set(re.findall(r"\b(?:goto|call)\s+:(\w+)", dev_bat, re.IGNORECASE))
        self.assertEqual(sorted(targets - labels), [], "dev.bat has unresolved goto/call labels")
        parse_section = dev_bat.split("\n:parse_args", 1)[1].split("\n:args_done", 1)[0]
        parse_code_lines = [
            line for line in parse_section.splitlines() if not line.lstrip().upper().startswith("REM ")
        ]
        self.assertNotIn(
            "setlocal",
            "\n".join(parse_code_lines).lower(),
            "parse_args loop must not nest setlocal per argument",
        )
        self.assertIn('set "_COMMIT_SUFFIX=^{commit}"', dev_bat)
        self.assertIn("!_COMMIT_SUFFIX!", dev_bat)
        self.assertIn("eol=?", dev_bat)
        self.assertIn("_STEP_EXTRA", dev_bat)
        self.assertIn(r"System32\bash.exe", dev_bat)
        self.assertIn("call :probe_bash", dev_bat)
        self.assertIn("if %ERRORLEVEL% equ 0 set \"_BASH_BIN=%~1\"", dev_bat)
        self.assertIn(":strip_dot_slash", dev_bat)
        self.assertIn(":resolve_dotdot", dev_bat)
        self.assertIn("delims=*", dev_bat)
        self.assertIn('set "_ABS_F="', dev_bat)
        self.assertIn("tools/ephyra-harness/", dev_bat)
        self.assertIn('if exist "%REPO_ROOT%.git"', dev_bat)
        self.assertIn("_NORMALIZED_FILES", dev_bat)
        self.assertIn('if "!_HAS_RUNNER_FILE!"=="1"', dev_bat)
        self.assertIn('for /f "eol=? tokens=* delims= "', dev_bat)
        self.assertIn("call :run_ci_tests", dev_bat)
        all_native_section = dev_bat.split("\n:run_all_native", 1)[1].split("\n:classify_file", 1)[0]
        self.assertIn("call :run_ci_tests", all_native_section)
        self.assertIn("call :run_runner_tests", all_native_section)
        self.assertIn("call :run_python_lint", all_native_section)
        self.assertIn("check-complexity.py", all_native_section)
        self.assertIn("call :validate_delegated_args", dev_bat)
        validate_section = dev_bat.split("\n:validate_delegated_args", 1)[1].split("\n:classify_file", 1)[0]
        self.assertIn("goto :validate_delegated_files", validate_section)
        self.assertNotIn("if \"%~1\"==\"--files\" (", validate_section)
        self.assertIn('--files "!_NORMALIZED_FILES!"', dev_bat)
        self.assertNotIn('--base "!BASE_REF!" --files "!_NORMALIZED_FILES!"', dev_bat)
        self.assertIn('if /i "!_F!"=="CHANGELOG" set "_IS_DOC=1"', dev_bat)
        self.assertIn("tests/test-unified-workflow.bat", dev_bat)
        self.assertIn('set "_RAW_F=%%~F"', dev_bat)
        self.assertIn("if defined FILES_OVERRIDE (\n    if defined _NORMALIZED_FILES", dev_bat)
        self.assertIn("_NORMALIZED_FILES_ESC:!=^^!", dev_bat)
        self.assertIn(":run_step_exec_call", dev_bat)
        self.assertIn("call %* %_STEP_INVOKE_EXTRA%", dev_bat)
        self.assertIn('where "%_STEP_TARGET%"', dev_bat)

        mutation_script = (ROOT / "tests/run-mutation-smoke.sh").read_text(encoding="utf-8")
        self.assertIn("changed during mutation; leaving", mutation_script)
        self.assertIn("cannot verify mutant hash", mutation_script)
        self.assertIn("mutation-stale-build", mutation_script)
        self.assertIn("mark_stale_build", mutation_script)
        self.assertIn("mutation-displaced", mutation_script)
        self.assertIn('mv -n "$bak" "$orig"', mutation_script)
        self.assertIn("src/obj/Release", mutation_script)
        self.assertIn("exec 9>\"$MUTATION_LOCK_DIR\"", mutation_script)
        self.assertNotIn("rm -rf \"$MUTATION_LOCK_DIR\"\n            if mkdir", mutation_script)

        stress_script = (ROOT / "tests/stress/stress-large-loadfile.sh").read_text(encoding="utf-8")
        self.assertIn("run_scenario_1_external_utf8 || return $?", stress_script)
        self.assertIn("run_scenario_2_embedded_utf8 || return $?", stress_script)
        self.assertIn("--with-text || return $?", stress_script)

    def test_mutation_smoke_restores_source_if_touch_fails_during_apply(self):
        with tempfile.TemporaryDirectory() as tmpdir:
            work = Path(tmpdir)
            prog, fake_bin, original_source = self._setup_mutation_smoke_sandbox(work)
            dotnet_stub = fake_bin / "dotnet"
            dotnet_stub.write_text("#!/usr/bin/env bash\nexit 0\n", encoding="utf-8")
            dotnet_stub.chmod(0o755)
            real_touch = shutil.which("touch")
            self.assertIsNotNone(real_touch)
            touch_stub = fake_bin / "touch"
            touch_stub.write_text(
                "#!/usr/bin/env bash\n"
                'for arg in "$@"; do\n'
                '  if [[ "$arg" == *"Program.cs" ]]; then exit 1; fi\n'
                "done\n"
                f'exec "{real_touch}" "$@"\n',
                encoding="utf-8",
            )
            touch_stub.chmod(0o755)

            env = os.environ.copy()
            env["PATH"] = f"{fake_bin}{os.pathsep}{env.get('PATH', '')}"
            res = subprocess.run(
                ["bash", "tests/run-mutation-smoke.sh", "--no-cache", "--base", "HEAD"],
                cwd=work,
                env=env,
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertNotEqual(res.returncode, 0)
            self.assertIn("mutation apply failed", res.stderr)
            self.assertEqual(prog.read_text(encoding="utf-8"), original_source)
            self.assertFalse((work / "src/Program.cs.mutation-bak").exists())

    def test_dev_sh_test_aborts_before_build_if_log_dir_is_regular_file(self):
        with tempfile.TemporaryDirectory() as tmpdir:
            root = Path(tmpdir)
            bad_log_dir = root / "not-a-dir"
            bad_log_dir.write_text("file\n", encoding="utf-8")
            fake_bin = root / "bin"
            fake_bin.mkdir()
            dotnet_marker = root / "dotnet_ran"
            dotnet_stub = fake_bin / "dotnet"
            dotnet_stub.write_text(
                "#!/usr/bin/env bash\n"
                'if [[ "${1:-}" == "--list-sdks" ]]; then\n'
                '  sdk=$(python3 -c \'import json; print(json.load(open("global.json", encoding="utf-8"))["sdk"]["version"])\')\n'
                '  echo "${sdk} [/tmp/sdk]"\n'
                "  exit 0\n"
                "fi\n"
                f': > "{dotnet_marker}"\n'
                "exit 0\n",
                encoding="utf-8",
            )
            dotnet_stub.chmod(0o755)

            env = os.environ.copy()
            env["DEV_CHECK_LOG_DIR"] = str(bad_log_dir)
            env["PATH"] = f"{fake_bin}{os.pathsep}{env.get('PATH', '')}"
            res = subprocess.run(
                ["bash", str(ROOT / "dev.sh"), "test"],
                cwd=ROOT,
                env=env,
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertNotEqual(res.returncode, 0)
            self.assertIn("==> [dev] Build solution (Release)", res.stdout)
            self.assertIn("mkdir:", res.stderr)
            self.assertFalse(dotnet_marker.exists(), "dotnet should not run when DEV_CHECK_LOG_DIR creation fails")

    def _install_failing_mv_stub(self, fake_bin: Path) -> Path:
        real_mv = shutil.which("mv")
        self.assertIsNotNone(real_mv)
        mv_stub = fake_bin / "mv"
        mv_stub.write_text(
            "#!/usr/bin/env bash\n"
            'for arg in "$@"; do\n'
            '  if [[ "$arg" == *.mutation-bak ]]; then exit 1; fi\n'
            "done\n"
            f'exec "{real_mv}" "$@"\n',
            encoding="utf-8",
        )
        mv_stub.chmod(0o755)
        return mv_stub

    def test_mutation_smoke_stops_and_preserves_backup_if_mid_loop_restore_fails(self):
        with tempfile.TemporaryDirectory() as tmpdir:
            work = Path(tmpdir)
            prog, fake_bin, _ = self._setup_mutation_smoke_sandbox(work)
            original_source = "class P { static bool Same(int a, int b) => a == b && b != 0; }\n"
            prog.write_text(original_source, encoding="utf-8")

            dotnet_log = work / "dotnet_calls.log"
            dotnet_stub = fake_bin / "dotnet"
            dotnet_stub.write_text(
                "#!/usr/bin/env bash\n"
                f'printf "%s\\n" "$*" >> "{dotnet_log}"\n'
                "exit 0\n",
                encoding="utf-8",
            )
            dotnet_stub.chmod(0o755)
            mv_stub = self._install_failing_mv_stub(fake_bin)

            env = os.environ.copy()
            env["PATH"] = f"{fake_bin}{os.pathsep}{env.get('PATH', '')}"
            res = subprocess.run(
                ["bash", "tests/run-mutation-smoke.sh", "--no-cache", "--base", "HEAD"],
                cwd=work,
                env=env,
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertNotEqual(res.returncode, 0)
            self.assertIn("failed to restore", res.stderr)
            self.assertIn("[1/", res.stdout)
            self.assertNotIn("[2/", res.stdout)
            dotnet_calls = dotnet_log.read_text(encoding="utf-8").splitlines()
            clean_calls = [c for c in dotnet_calls if c.startswith("clean src/Zipper.Tests/Zipper.Tests.csproj")]
            self.assertTrue(clean_calls, f"Expected dotnet clean on restore failure: {dotnet_calls}")
            self.assertNotIn("--no-restore", clean_calls[0])
            self.assertFalse(dotnet_calls[-1].startswith("build "), f"Must not rebuild from mutated source: {dotnet_calls}")
            backup = work / "src/Program.cs.mutation-bak"
            self.assertTrue(backup.exists(), "Backup should be preserved when restore mv fails")
            self.assertEqual(backup.read_text(encoding="utf-8"), original_source)

            # A retry while restore mv still fails must abort during stale-backup
            # recovery without removing or overwriting the backup.
            retry_failed = subprocess.run(
                ["bash", "tests/run-mutation-smoke.sh", "--no-cache", "--base", "HEAD"],
                cwd=work,
                env=env,
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertNotEqual(retry_failed.returncode, 0)
            self.assertIn("failed to restore stale backup", retry_failed.stderr)
            self.assertTrue(backup.exists())
            self.assertEqual(backup.read_text(encoding="utf-8"), original_source)

            # Removing the failing mv stub and retrying recovers the original source
            # from the backup before running candidates again.
            mv_stub.unlink()
            retry_ok = subprocess.run(
                ["bash", "tests/run-mutation-smoke.sh", "--no-cache", "--base", "HEAD"],
                cwd=work,
                env=env,
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertIn("[1/", retry_ok.stdout, retry_ok.stdout + retry_ok.stderr)
            self.assertEqual(prog.read_text(encoding="utf-8"), original_source)
            self.assertFalse(backup.exists())

    def test_run_goldens_cleanup_scenario_attempts_both_dirs_if_first_rm_fails(self):
        golden_lines = (ROOT / "tests/goldens/run-goldens.sh").read_text(encoding="utf-8").splitlines()
        start = golden_lines.index('work_dir=""')
        end = golden_lines.index("ran=0")
        cleanup_src = "\n".join(golden_lines[start:end])

        with tempfile.TemporaryDirectory() as tmpdir:
            root = Path(tmpdir)
            work_dir = root / "work"
            actual_fixture = root / "actual"
            work_dir.mkdir()
            actual_fixture.mkdir()
            real_rm = shutil.which("rm")
            self.assertIsNotNone(real_rm)
            script = root / "test_cleanup.sh"
            script.write_text(
                "#!/usr/bin/env bash\n"
                "set -euo pipefail\n"
                f"{cleanup_src}\n"
                f'rm() {{ for arg in "$@"; do if [[ "$arg" == "{work_dir}" ]]; then return 1; fi; done; '
                f'"{real_rm}" "$@"; }}\n'
                f'work_dir="{work_dir}"\n'
                f'actual_fixture="{actual_fixture}"\n'
                "rc=0\n"
                "cleanup_scenario || rc=$?\n"
                'echo "RC=$rc WORK=${work_dir:-EMPTY} ACTUAL=${actual_fixture:-EMPTY}"\n',
                encoding="utf-8",
            )
            res = subprocess.run(["bash", str(script)], capture_output=True, text=True, check=False)
            self.assertEqual(res.returncode, 0, res.stdout + res.stderr)
            self.assertNotIn("RC=0 ", res.stdout)
            self.assertIn(f"WORK={work_dir} ACTUAL=EMPTY", res.stdout)
            self.assertTrue(work_dir.exists())
            self.assertFalse(actual_fixture.exists(), "actual_fixture should still be deleted if work_dir rm fails")

    def test_source_driven_cleanup_attempts_both_dirs_and_preserves_exit_code(self):
        lines = (ROOT / "tests/test-source-driven.sh").read_text(encoding="utf-8").splitlines()
        start = lines.index("cleanup() {")
        end = lines.index("trap cleanup EXIT")
        cleanup_src = "\n".join(lines[start:end])

        with tempfile.TemporaryDirectory() as tmpdir:
            root = Path(tmpdir)
            val_dir = root / "val_err"
            scratch = root / "scratch"
            val_dir.mkdir()
            scratch.mkdir()
            real_rm = shutil.which("rm")
            self.assertIsNotNone(real_rm)
            script = root / "test_sd_cleanup.sh"
            script.write_text(
                "#!/usr/bin/env bash\n"
                "set -euo pipefail\n"
                f"{cleanup_src}\n"
                f'rm() {{ for arg in "$@"; do if [[ "$arg" == "{val_dir}" ]]; then return 1; fi; done; '
                f'"{real_rm}" "$@"; }}\n'
                f'val_err_dir="{val_dir}"\n'
                f'scratch_dir="{scratch}"\n'
                "trap cleanup EXIT\n"
                'exit "${1:-0}"\n',
                encoding="utf-8",
            )
            res_fail = subprocess.run(["bash", str(script), "7"], capture_output=True, text=True, check=False)
            self.assertEqual(res_fail.returncode, 7)
            self.assertFalse(scratch.exists(), "scratch_dir should still be removed if val_err_dir rm fails")

            scratch.mkdir()
            res_cleanup_err = subprocess.run(["bash", str(script), "0"], capture_output=True, text=True, check=False)
            self.assertNotEqual(res_cleanup_err.returncode, 0)
            self.assertFalse(scratch.exists())

    def test_mutation_smoke_refuses_replay_over_newer_edits_and_incomplete_find_scan(self):
        with tempfile.TemporaryDirectory() as tmpdir:
            work = Path(tmpdir)
            prog, fake_bin, original_source = self._setup_mutation_smoke_sandbox(work)
            dotnet_stub = fake_bin / "dotnet"
            dotnet_stub.write_text("#!/usr/bin/env bash\nexit 0\n", encoding="utf-8")
            dotnet_stub.chmod(0o755)
            mv_stub = self._install_failing_mv_stub(fake_bin)

            env = os.environ.copy()
            env["PATH"] = f"{fake_bin}{os.pathsep}{env.get('PATH', '')}"
            res = subprocess.run(
                ["bash", "tests/run-mutation-smoke.sh", "--no-cache", "--base", "HEAD"],
                cwd=work,
                env=env,
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertNotEqual(res.returncode, 0)
            backup = work / "src/Program.cs.mutation-bak"
            self.assertTrue(backup.exists())

            # Remove failing mv stub, make a newer edit in Program.cs, and confirm
            # startup recovery refuses to overwrite newer edits with stale backup.
            mv_stub.unlink()
            newer_edit = "class P { static bool NewerEdit() => true; }\n"
            prog.write_text(newer_edit, encoding="utf-8")
            retry_newer = subprocess.run(
                ["bash", "tests/run-mutation-smoke.sh", "--no-cache", "--base", "HEAD"],
                cwd=work,
                env=env,
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertNotEqual(retry_newer.returncode, 0)
            self.assertIn("differ from recorded mutant", retry_newer.stderr)
            self.assertEqual(prog.read_text(encoding="utf-8"), newer_edit)
            self.assertEqual(backup.read_text(encoding="utf-8"), original_source)

            # Failing find scan must abort startup recovery before candidate discovery.
            find_stub = fake_bin / "find"
            find_stub.write_text("#!/usr/bin/env bash\necho 'find error' >&2\nexit 1\n", encoding="utf-8")
            find_stub.chmod(0o755)
            scan_fail = subprocess.run(
                ["bash", "tests/run-mutation-smoke.sh", "--no-cache", "--base", "HEAD"],
                cwd=work,
                env=env,
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertNotEqual(scan_fail.returncode, 0)
            self.assertIn("startup backup scan failed", scan_fail.stderr)
            find_stub.unlink()

            # Active lockfile must reject a second concurrent run in the same worktree.
            lock_dir = work / ".git/zipper-hooks/mutation-smoke.lock"
            lock_dir.unlink(missing_ok=True)
            lock_dir.mkdir(parents=True, exist_ok=True)
            (lock_dir / "pid").write_text(f"{os.getpid()}\n", encoding="utf-8")
            locked_run = subprocess.run(
                ["bash", "tests/run-mutation-smoke.sh", "--no-cache", "--base", "HEAD"],
                cwd=work,
                env=env,
                capture_output=True,
                text=True,
                check=False,
            )
            shutil.rmtree(lock_dir)
            self.assertNotEqual(locked_run.returncode, 0)
            self.assertIn("another mutation smoke run is active", locked_run.stderr)

            # A dead PID must not authorize deleting a possible replacement lock.
            lock_dir.mkdir(parents=True, exist_ok=True)
            (lock_dir / "pid").write_text("999999\n", encoding="utf-8")
            stale_run = subprocess.run(
                ["bash", "tests/run-mutation-smoke.sh", "--no-cache", "--base", "HEAD"],
                cwd=work,
                env=env,
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertNotEqual(stale_run.returncode, 0)
            self.assertIn("another mutation smoke run is active", stale_run.stderr)
            self.assertTrue(lock_dir.exists())
            shutil.rmtree(lock_dir)

            # The OS-held lock path must also reject a concurrent run.
            if shutil.which("flock"):
                import fcntl

                lock_file = lock_dir
                handle = lock_file.open("w", encoding="utf-8")
                try:
                    fcntl.flock(handle, fcntl.LOCK_EX | fcntl.LOCK_NB)
                    flock_run = subprocess.run(
                        ["bash", "tests/run-mutation-smoke.sh", "--no-cache", "--base", "HEAD"],
                        cwd=work,
                        env=env,
                        capture_output=True,
                        text=True,
                        check=False,
                    )
                finally:
                    handle.close()
                    lock_file.unlink(missing_ok=True)
                self.assertNotEqual(flock_run.returncode, 0)
                self.assertIn("another mutation smoke run is active", flock_run.stderr)

            # Missing source alongside backup + hash must stop without deleting sidecar.
            prog.unlink()
            missing_src = subprocess.run(
                ["bash", "tests/run-mutation-smoke.sh", "--no-cache", "--base", "HEAD"],
                cwd=work,
                env=env,
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertNotEqual(missing_src.returncode, 0)
            self.assertIn("exists without source", missing_src.stderr)
            self.assertTrue(backup.exists())
            self.assertTrue((work / "src/Program.cs.mutation-hash").exists())

    def test_run_tests_case15_gates_pass_banner_on_case_failures(self):
        run_tests = (ROOT / "tests/run-tests.sh").read_text(encoding="utf-8")
        self.assertIn('case15_failures_before="$TOTAL_FAILURES"', run_tests)
        self.assertIn('if [[ "$TOTAL_FAILURES" -eq "$case15_failures_before" ]]; then\n  print_success "Test Case 15 passed."\nfi', run_tests)


if __name__ == "__main__":
    unittest.main()
