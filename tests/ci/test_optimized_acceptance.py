"""Optimized Python must not certify a candidate while assertions are disabled."""
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest


class OptimizedAcceptanceTests(unittest.TestCase):
    def test_optimized_python_stops_before_reading_candidate(self):
        with tempfile.TemporaryDirectory() as work:
            binary = Path(work, 'invalid-candidate')
            binary.write_bytes(b'not a shipped executable')
            result = subprocess.run(
                [sys.executable, '-O', str(Path(__file__).resolve().parents[1] / 'published_artifact.py')],
                env=dict(os.environ, ZIPPER_EXECUTABLE=str(binary), EXPECTED_VERSION='wrong', EXPECTED_SHA='wrong'),
                text=True, capture_output=True, check=False,
            )
            self.assertNotEqual(result.returncode, 0)
            self.assertIn('requires Python assertions', result.stderr)
            self.assertFalse((binary.parent / 'acceptance.json').exists())
