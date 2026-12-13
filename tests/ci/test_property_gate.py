"""Exercise the Linux gate with mixed JUnit results from a single property class."""
import os
from pathlib import Path
import subprocess
import tempfile
import textwrap
import unittest

WORKFLOW = Path(__file__).resolve().parents[2] / ".github/workflows/ci.yml"


class PropertyGateTests(unittest.TestCase):
    def test_only_distinct_passing_properties_count(self):
        step = WORKFLOW.read_text(encoding="utf-8").split("- name: Property-based test gate", 1)[1]
        script = textwrap.dedent(step.split("run: |\n", 1)[1].split("\n      - name:", 1)[0])
        suite = "Zipper.Tests.Properties.MixedTests"
        with tempfile.TemporaryDirectory() as tmp:
            methods = Path(tmp, "methods.txt")
            methods.write_text("".join(f"{suite}.P{i}\n" for i in range(41)), encoding="utf-8")
            results = Path(tmp, "TestResults", "test-results.xml")
            results.parent.mkdir()
            for passed, last, duplicate, expected in [
                (39, "<skipped/>", "", 1),
                (40, "<skipped/>", "", 1),
                (41, "", "", 0),
                (40, "<failure/>", "", 1),
                (41, "", "<failure/>", 1),
            ]:
                with self.subTest(passed=passed, last=last):
                    cases = "".join(f'<testcase classname="{suite}" name="P{i}"/>' for i in range(passed))
                    for i in range(passed, 41):
                        cases += f'<testcase classname="{suite}" name="P{i}">{last}</testcase>'
                    cases += f'<testcase classname="{suite}" name="Fact"/><testcase classname="{suite}" name="P0">{duplicate}</testcase>'
                    results.write_text(f"<testsuite>{cases}</testsuite>", encoding="utf-8")
                    result = subprocess.run(
                        ["bash", "-c", script], cwd=tmp, capture_output=True, text=True,
                        env=dict(os.environ, ZIPPER_PROPERTY_METHODS=str(methods), GITHUB_STEP_SUMMARY=""),
                    )
                    self.assertEqual(result.returncode, expected, result.stderr)
                    if last == "<skipped/>":
                        self.assertIn("required property skipped", result.stderr)
                    self.assertIn(f"{passed - bool(duplicate)}/41 passing properties", result.stdout)
