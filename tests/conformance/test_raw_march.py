"""Small in-memory EML controls for the independent March verifier."""

import unittest
from datetime import datetime, timezone
from email.utils import format_datetime

from raw_march import check, check_pair, observation

ADDRESSES = {owner: f"owner{owner}@example.test" for owner in (1, 2, 3)}


def mail(owner, day, recipient=3):
    stamp = format_datetime(datetime(2024, 3, day, 16, tzinfo=timezone.utc))
    return (
        f"From: {ADDRESSES[owner]}\r\nTo: {ADDRESSES[recipient]}\r\n"
        f"Date: {stamp}\r\n\r\nOn March 12 we discussed the renewal.\r\n"
    ).encode("ascii")


def fixture(treatment, witness=True):
    messages = []
    predicted = set()
    for owner in (1, 2, 3):
        for index in range(100):
            day = index + 1 if index < 30 else 1
            if treatment and owner == 1 and 9 <= day <= 14:
                day = 2
            peer = 2 if owner == 3 else 3
            if witness and owner == 2 and day == 12:
                peer = 1
            messages.append((owner, mail(owner, day, peer)))
            predicted.add((owner, day))
    return messages, predicted


class MarchTests(unittest.TestCase):
    def test_baseline_and_treatment(self):
        baseline, treatment = fixture(False), fixture(True)
        self.assertEqual(len(baseline[1]), 90)
        self.assertEqual(len(treatment[1]), 84)
        check_pair(ADDRESSES, baseline, treatment)

    def test_witness_body_must_remain_unchanged(self):
        baseline, treatment = fixture(False), fixture(True)
        messages, _ = treatment
        owner, data = messages[111]
        messages[111] = (owner, data.replace(b"renewal", b"shipment"))
        with self.assertRaisesRegex(ValueError, "control mailbox changed"):
            check_pair(ADDRESSES, baseline, treatment)

    def test_five_day_gap_in_either_or_both_outputs(self):
        for report, evidence in ((True, False), (False, True), (True, True)):
            with self.subTest(report=report, evidence=evidence):
                messages, predicted = fixture(True)
                if report:
                    predicted.add((1, 14))
                if evidence:
                    messages[99] = (1, mail(1, 14))
                with self.assertRaises(ValueError) as raised:
                    check(ADDRESSES, messages, predicted, treatment=True)
                for label, changed in (("report", report), ("evidence", evidence)):
                    self.assertEqual(
                        f"{label} missing [] extra [(1, 14)]" in str(raised.exception),
                        changed,
                    )

    def test_boundary_and_witness_are_independently_required(self):
        messages, predicted = fixture(True)
        messages[14] = (1, mail(1, 1))
        with self.assertRaisesRegex(ValueError, r"evidence missing \[\(1, 15\)\]"):
            check(ADDRESSES, messages, predicted, treatment=True)
        with self.assertRaisesRegex(ValueError, "missing owner 2 counterpart"):
            check(ADDRESSES, *fixture(True, witness=False), treatment=True)
        with self.assertRaisesRegex(ValueError, "incorrect EML counts"):
            check(ADDRESSES, messages[:-1], predicted, treatment=True)

    def test_midnight_pair_uses_final_received_hop(self):
        data = (
            b"Received: by final.example.test; 9 Mar 2024 05:01:00 +0000\r\n"
            b"Received: by relay.example.test; 9 Mar 2024 04:59:30 +0000\r\n"
            b"Date: 9 Mar 2024 04:59:00 +0000\r\n"
            b"From: owner2@example.test\r\nTo: owner1@example.test\r\n\r\nHello"
        )
        self.assertEqual(observation(2, ADDRESSES[2], data)[0], 8)
        self.assertEqual(observation(1, ADDRESSES[1], data)[0], 9)
