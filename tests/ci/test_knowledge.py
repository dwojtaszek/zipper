"""Check the public knowledge interface against the current checkout."""

import json
import os
from unittest.mock import patch
import tempfile
from importlib.util import module_from_spec, spec_from_file_location
import subprocess
import sys
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]


spec = spec_from_file_location("knowledge_checks", ROOT / "tools/knowledge_checks.py")
checks = module_from_spec(spec)
spec.loader.exec_module(checks)


def query(*args):
    result = subprocess.check_output(
        [sys.executable, "-S", str(ROOT / "tools/knowledge.py"), "--json", *args],
        cwd=ROOT / "tests",
    )
    return json.loads(result)


class KnowledgeTests(unittest.TestCase):
    def test_graph_sources_and_references(self):
        edges = query()
        records = [
            (e["subject"], e["relation"], e["object"], e["source"]) for e in edges
        ]
        checks.validate(ROOT, records)
        for relation, error in (
            ("has_level", "missing has_level"),
            ("models", "missing models"),
            ("example", "missing example"),
        ):
            with (
                self.subTest(relation=relation),
                self.assertRaisesRegex(ValueError, error),
            ):
                checks.validate(ROOT, [edge for edge in records if edge[1] != relation])
        with self.assertRaisesRegex(ValueError, "missing file"):
            checks.validate(
                ROOT,
                records
                + [("component:Orphan", "name_match", "file:missing.cs", "dev.sh")],
            )
        with self.assertRaisesRegex(ValueError, "missing definition"):
            checks.validate(
                ROOT,
                records
                + [
                    (
                        "model:ArchiveDeadline",
                        "checks",
                        "invariant:ArchiveDeadline/Absent",
                        "dev.sh",
                    )
                ],
            )
        with self.assertRaisesRegex(ValueError, "missing definition"):
            checks.validate(
                ROOT,
                records
                + [
                    (
                        "model:ReleaseIntent",
                        "checks",
                        "property:ReleaseIntent/Absent",
                        "dev.sh",
                    )
                ],
            )
        self.assertIn(
            (
                "test:LoadFileOrchestratorTests.EmitAllAsync_MultipleFormats_WritesLoadFileAndAuditPerFormat",
                "in_file",
                "file:src/Zipper.Tests/LoadFiles/LoadFileOrchestratorTests.cs",
                "src/Zipper.Tests/LoadFiles/LoadFileOrchestratorTests.cs",
            ),
            records,
        )
        self.assert_test_inventory(edges)

    def assert_test_inventory(self, edges):
        sources = {e["source"] for e in edges}
        files = {
            n[5:]
            for e in edges
            for n in (e["subject"], e["object"])
            if n.startswith("file:")
        }
        self.assertFalse({p for p in sources | files if not (ROOT / p).is_file()})
        tests = {e["object"] for e in edges if e["relation"] == "unit"}
        resolved = {e["subject"] for e in edges if e["relation"] == "in_file"}
        self.assertTrue(tests)
        self.assertFalse(tests - resolved)
        layers = {
            e["subject"]
            for e in edges
            if e["subject"].startswith("layer:") and e["relation"] == "checks"
        }
        self.assertGreaterEqual(len(layers), 13)
        self.assertLessEqual(
            {"layer:Mutation", "layer:Property-based", "layer:Interoperability"}, layers
        )

    def test_file_context(self):
        edges = query(r"src\LoadFiles\LoadFileEmitter.cs")
        nodes = {n for e in edges for n in (e["subject"], e["object"])}
        self.assertIn("component:Serializer", nodes)
        self.assertIn("file:src/Zipper.Tests/LoadFiles/LoadFileEmitterTests.cs", nodes)
        self.assertIn("invariant:LoadFileBackgroundWriter/QueueBounds", nodes)
        self.assertIn("command:./dev.sh formal", nodes)
        self.assertIn("job:ci.yml/lint", nodes)
        self.assertNotIn("model:ZipperPipeline", nodes)

    def test_impact_from_git(self):
        env = {k: v for k, v in os.environ.items() if not k.startswith("GIT_")}
        with (
            patch.dict(os.environ, env, clear=True),
            tempfile.TemporaryDirectory() as repo,
        ):
            root = Path(repo)

            def git(*args):
                return checks.git(root, *args)

            git("init", "-q")
            git("config", "user.email", "fixture@example.org")
            git("config", "user.name", "Fixture")
            (root / "input").write_text("initial")
            git("add", "input")
            git("-c", "core.hooksPath=.unused", "commit", "-qm", "fixture")
            (root / "input").write_text("changed")
            git("add", "input")
            (root / "extra").write_text("new")
            args = type(
                "Args", (), dict(paths=False, staged=True, committed=False, base="HEAD")
            )
            self.assertEqual({"input"}, checks.changed(root, args))
            args.staged = False
            self.assertEqual({"input", "extra"}, checks.changed(root, args))
            args.committed = True
            self.assertEqual(set(), checks.changed(root, args))
            tools = root / "tools"
            tools.mkdir()
            (tools / "knowledge_checks.py").write_bytes(
                (ROOT / "tools/knowledge_checks.py").read_bytes()
            )
            cli = tools / "knowledge.py"
            cli.write_text("print('snapshot')")
            git("add", "tools")
            git("-c", "core.hooksPath=.unused", "commit", "-qm", "add tool")
            cli.write_text("print('staged')")
            git("add", "tools")
            cli.write_text("raise RuntimeError('unstaged')")
            (tools / "knowledge_checks.py").unlink()
            for ref, mode, expected in (
                (":", "--staged", "staged"),
                ("HEAD:", "--committed", "snapshot"),
            ):
                script = git("show", ref + "tools/knowledge_checks.py")
                result = subprocess.check_output(
                    [sys.executable, "-I", "-", mode], cwd=root, input=script
                )
                self.assertEqual(expected, result.decode().strip())
            if os.name == "posix":
                unrelated = (
                    git("commit-tree", "HEAD^{tree}", "-m", "unrelated")
                    .decode()
                    .strip()
                )
                git("update-ref", "refs/remotes/origin/main", unrelated)
                head = git("rev-parse", "HEAD").decode().strip()
                output = subprocess.check_output(
                    ["bash", str(ROOT / ".github/hooks/pre-push")],
                    cwd=root,
                    env=dict(os.environ, ZIPPER_RUNNER_THIN_HOST="1"),
                    input=f"refs/heads/topic {head} refs/heads/topic {'0' * 40}\n",
                    text=True,
                )
                self.assertIn("snapshot", output)

    def test_impact_summary(self):
        result = subprocess.run(
            [
                sys.executable,
                "-S",
                str(ROOT / "tools/knowledge.py"),
                "--check",
                "--paths",
                "--json",
            ],
            input="src/LoadFiles/LoadFileEmitter.cs\n",
            text=True,
            capture_output=True,
            check=True,
        )
        impact = json.loads(result.stdout)["impact"]
        self.assertIn("LoadFileBackgroundWriter", impact["model"])
        self.assertIn("ci.yml/lint", impact["job"])
        self.assertIn("./dev.sh formal", impact["command"])
        self.assertTrue(impact["requirement"])

    def test_development_gates(self):
        for path, invocation in (
            ("dev.sh", "tools/knowledge.py --check --paths"),
            ("dev.bat", r'tools\knowledge.py" --check --paths'),
            (".github/hooks/pre-commit", "git show :tools/knowledge_checks.py"),
            (".github/hooks/pre-push", "knowledge_args=(--committed)"),
            (
                ".github/workflows/pr.yml",
                'tools/knowledge.py --check --base "$BASE_SHA"',
            ),
            (".github/workflows/build-and-test.yml", "tools/knowledge.py --check"),
        ):
            with self.subTest(path=path):
                self.assertIn(invocation, (ROOT / path).read_text(encoding="utf-8"))

    def test_quality_queries(self):
        for topic, expected in (
            ("REQ-170", "file:tests/test-production-sets.sh"),
            ("no-skipped-tests", "level:enforce"),
            ("ruff", "command:./dev.sh lint"),
            ("ZIP001", "command:dotnet build"),
            ("pr.yml", "job:pr.yml/ci"),
        ):
            with self.subTest(topic=topic):
                self.assertIn(expected, {e["object"] for e in query(topic)})
