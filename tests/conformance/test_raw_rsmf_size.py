"""M0 sizing control for #1848, independent of production and conformance generation."""

import io
import json
import unittest
import zipfile
from datetime import datetime, timedelta
from email import policy
from email.message import EmailMessage

from rsmf_claims import _check_envelope_dates, _detect_defects, _extract_rsmf_zip
from suite_claims import require

DRAFT = b"renewal,base,discount,net\r\nR17,100000,12%,88000\r\n"
MANIFEST = "rsmf_manifest.json"


def bundle(count=50):
    start = datetime.fromisoformat("2024-03-08T09:00:00+05:30")
    events = []
    for i in range(count):
        topic = i // 2 + 1
        event = {
            "id": f"E{i + 1}",
            "timestamp": (start + timedelta(minutes=i)).isoformat(),
            "type": "message",
            "participant": "P2" if i % 2 else "P1",
            "conversation": "C1",
            "body": f"Please reconcile renewal R{topic} with the latest forecast.",
        }
        if i % 2:
            event.update(parent=f"E{i}", body=f"R{topic} checked. 確認済み")
        if i == 32:
            event["attachments"] = [
                {"id": "draft.csv", "display": "draft.csv", "size": len(DRAFT)}
            ]
        events.append(event)

    platform = "Team Messaging"
    manifest = {
        "version": "2.0.0",
        "participants": [
            {"id": "P1", "display": "Maya Chen"},
            {"id": "P2", "display": "Omar Bell"},
        ],
        "conversations": [
            {
                "id": "C1",
                "type": "channel",
                "display": "Renewals",
                "platform": platform,
                "participants": ["P1", "P2"],
            }
        ],
        "events": events,
    }
    data = io.BytesIO()
    with zipfile.ZipFile(data, "w") as archive:
        archive.writestr(
            zipfile.ZipInfo(MANIFEST),
            json.dumps(manifest, ensure_ascii=False, separators=(",", ":")).encode(),
        )
        archive.writestr(zipfile.ZipInfo("draft.csv"), DRAFT)
    mail = EmailMessage(policy=policy.SMTP)
    mail["From"] = "maya.chen@example.test"
    mail["Date"] = start
    mail["Subject"] = "Renewals"
    mail["X-RSMF-Version"] = "2.0.0"
    mail["X-RSMF-Generator"] = "Zipper sizing probe"
    mail["X-RSMF-Application"] = platform
    mail["X-RSMF-Custodian"] = "Maya Chen"
    mail["X-RSMF-EventCount"] = str(count)
    mail["X-RSMF-BeginDate"] = events[0]["timestamp"]
    mail["X-RSMF-EndDate"] = events[-1]["timestamp"]
    mail.set_content("Renewal reconciliation")
    mail.add_attachment(
        data.getvalue(), maintype="application", subtype="zip", filename="rsmf.zip"
    )
    mail.set_boundary("zipper-raw-sizing")
    return mail.as_bytes()


def measure(payload):
    message, nested = _extract_rsmf_zip(payload)
    with zipfile.ZipFile(io.BytesIO(nested)) as archive:
        raw = archive.read(MANIFEST)
        manifest = json.loads(raw)
        events = manifest["events"]
        require(len(events) == 50, "expected 50 events")
        require(message["X-RSMF-EventCount"] == "50", "wrong envelope count")
        _check_envelope_dates(message, events)
        require(
            message["X-RSMF-BeginDate"] == "2024-03-08T09:00:00+05:30", "wrong start"
        )
        require(message["X-RSMF-EndDate"] == "2024-03-08T09:49:00+05:30", "wrong end")
        require(
            not _detect_defects(manifest, archive.namelist()),
            "manifest reference error",
        )
        require(archive.read("draft.csv") == DRAFT, "draft mismatch")
        require(
            events[32]["attachments"][0]["id"] == "draft.csv", "wrong evidence link"
        )
        for i in range(1, 50, 2):
            require(events[i]["parent"] == events[i - 1]["id"], "wrong reply parent")
            require("確認済み" in events[i]["body"], "lost Unicode")
    return len(raw), len(nested), len(payload)


class RawRsmfSizeTests(unittest.TestCase):
    def test_round_trip(self):
        payload = bundle()
        self.assertEqual(payload, bundle())
        print("Manifest, nested ZIP and MIME bytes:", measure(payload))

    def test_bounds_and_misreported_count(self):
        for count in (49, 51):
            with self.assertRaisesRegex(ValueError, "expected 50 events"):
                measure(bundle(count))
        with self.assertRaisesRegex(ValueError, "wrong envelope count"):
            measure(bundle().replace(b"EventCount: 50", b"EventCount: 49"))


if __name__ == "__main__":
    unittest.main()
