"""QR reuse is scoped to byte-identical pages in a seeded test run."""
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from verify_round_trip import decode_pages  # noqa: E402


class RoundTripDecodeTests(unittest.TestCase):
    def test_only_successfully_decoded_bytes_are_reused(self):
        with tempfile.TemporaryDirectory() as root, patch("verify_round_trip.subprocess.run") as decode:
            delivery = Path(root)
            images = delivery / "IMAGES"
            images.mkdir()
            page = images / "1.tif"
            page.write_bytes(b"first")
            verified = set()
            decode.return_value = subprocess.CompletedProcess([], 0, "ZPR1/id")
            decode_pages(delivery, "zbarimg", verified)
            decode_pages(delivery, "zbarimg", verified)
            self.assertEqual(decode.call_count, 1)
            page.write_bytes(b"other")
            decode.return_value = subprocess.CompletedProcess([], 1, "")
            for _ in range(2):
                with self.assertRaisesRegex(SystemExit, "no readable"):
                    decode_pages(delivery, "zbarimg", verified)
            self.assertEqual(decode.call_count, 3)
