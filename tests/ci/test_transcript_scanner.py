#!/usr/bin/env python3
"""Unit tests for .agents/skills/mine-agent-transcripts/scan.py summary clustering."""

from __future__ import annotations

import importlib.util
import unittest
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
SCAN_PY = REPO_ROOT / ".agents" / "skills" / "mine-agent-transcripts" / "scan.py"


def _load_scan_module():
    spec = importlib.util.spec_from_file_location("transcript_scan", SCAN_PY)
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


class TranscriptScannerSummaryTests(unittest.TestCase):
    def test_summarize_turns_clusters_by_prefix_and_orders_by_frequency(self):
        scan = _load_scan_module()
        t1 = 1_762_732_800_000  # 2025-11-10 UTC
        t2 = 1_764_547_200_000  # 2025-12-01 UTC
        turns = [
            ("PR 1", t1, "babysit. CI checks failed. Investigate the failures, fix them, commit."),
            ("PR 2", t2, "babysit. CI checks failed. Investigate the failures, fix them, commit."),
            ("PR 3", t2, "babysit. CI checks failed. Investigate the failures, fix them, commit."),
            ("One-off", t1, "fix the typo in README"),
        ]

        lines = scan.summarize_turns(turns)

        self.assertEqual(2, len(lines))
        self.assertTrue(lines[0].lstrip().startswith("3x [2025-11-10..2025-12-01] babysit."))
        self.assertTrue(lines[1].lstrip().startswith("1x [2025-11-10..2025-11-10] fix the typo"))


if __name__ == "__main__":
    unittest.main()
