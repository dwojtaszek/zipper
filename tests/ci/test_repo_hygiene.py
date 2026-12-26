import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path


class RepoHygieneTests(unittest.TestCase):
    def test_tracked_working_tree_sizes(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            for name in ("tests", "tools", ".github", "src"):
                (root / name).mkdir()
            script = root / "tests/check-repo-hygiene.sh"
            shutil.copy(Path(__file__).parents[1] / script.name, script)
            subprocess.run(["git", "init", "-q"], cwd=root, check=True)
            source = root / "src/file with spaces.cs"
            source.write_bytes(b"x" * 512000)
            (root / "src/data.json").write_bytes(b"x" * 512001)
            subprocess.run(["git", "add", "src"], cwd=root, check=True)
            (root / "src/untracked.cs").write_bytes(b"x" * 512001)
            subprocess.run(["bash", script], cwd=root, check=True)
            source.write_bytes(b"x" * 512001)
            result = subprocess.run(["bash", script], cwd=root, capture_output=True, text=True)
            self.assertEqual(result.returncode, 1)
            self.assertIn("src/file with spaces.cs", result.stderr)
