from pathlib import Path
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / ".github/scripts"))
from ci_performance import dashboard  # noqa: E402


class DashboardTests(unittest.TestCase):
    def test_retry_uses_final_duration_and_counts_both_jobs(self):
        run = dict(run_attempt=2, conclusion="success", run_started_at="2026-01-01T01:00:00Z",
                   updated_at="2026-01-01T01:01:00Z")
        job = dict(name="ci / build-and-test (ubuntu-latest, linux-x64, true)",
                   started_at=run["run_started_at"], completed_at=run["updated_at"],
                   run_attempt=2, conclusion="success")
        report = dashboard([(run, [dict(job, run_attempt=1, conclusion="failure"), job, dict(job, run_attempt=3)]),
                            (dict(run, run_attempt=1), [])])
        for expected in ("Median **60s**", "p95 **60s**", "across 1 successful",
                         "0.03", "Additional attempts | 1", "same SHA | 1"):
            self.assertIn(expected, report)
