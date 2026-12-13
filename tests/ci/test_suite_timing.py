"""Small worker controls, independent of the product CLI."""
from pathlib import Path
import subprocess
import sys
import unittest


class TimingTests(unittest.TestCase):
    def test_worker_outcome_and_clock(self):
        for status in (0, 17):
            with self.subTest(status=status):
                result = subprocess.run(
                    [sys.executable, 'tests/time_suite.py', 'tests/control', 'parallel',
                     sys.executable, '-c', f'import time; time.sleep(0.03); raise SystemExit({status})'],
                    cwd=Path(__file__).resolve().parents[2], capture_output=True, text=True, check=False,
                )
                self.assertEqual(status, result.returncode, result.stderr)
                fields = dict(pair.split('=', 1) for pair in result.stdout.split('] ')[1].split())
                self.assertEqual(fields['id'], 'tests/control')
                self.assertEqual(fields['mode'], 'parallel')
                self.assertEqual(int(fields['exit']), status)
                elapsed = int(fields['end_ns']) - int(fields['start_ns'])
                self.assertEqual(int(fields['duration_ms']), elapsed // 1_000_000)
                self.assertGreaterEqual(elapsed, 30_000_000)

    def test_failed_phase_is_visible_after_total(self):
        import os
        import tempfile
        with tempfile.TemporaryDirectory() as temp:
            timer = [sys.executable, 'tests/time_suite.py']
            result = subprocess.run(
                [*timer, 'sh', 'total', *timer, 'archive/check', 'phase',
                 sys.executable, '-c', 'raise SystemExit(17)'],
                cwd=Path(__file__).resolve().parents[2], capture_output=True, text=True, check=False,
                env=dict(os.environ, ZIPPER_EVIDENCE=str(Path(temp, 'report'))),
            )
            self.assertEqual(17, result.returncode, result.stderr)
            self.assertIn('mode=phase exit=17', result.stdout)
            self.assertIn('mode=total exit=17', result.stdout)
