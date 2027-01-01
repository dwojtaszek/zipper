"""Offline validation of the Raw Matter library (#1833), independent of the planner."""

import copy
import json
import re
import unittest
from datetime import datetime
from pathlib import Path
from zoneinfo import ZoneInfo

from test_raw_nfc import safe_fragment

ROOT = Path(__file__).resolve().parents[2]
MATTERS = sorted((ROOT / "src/RawCollections/Matters").glob("*.json"))
FIELDS = {"weekday", "colleague"}
ACTIONS = {"create", "revise", "send", "forward", "discuss", "approve"}
ENCLOSURE = re.compile(r"\b(attach|enclos)", re.IGNORECASE)


def strings(value):
    if isinstance(value, str):
        yield value
    elif isinstance(value, dict):
        for item in value.values():
            yield from strings(item)
    elif isinstance(value, list):
        for item in value:
            yield from strings(item)


def unique(items, label):
    ids = [item["id"] for item in items]
    if len(ids) != len(set(ids)):
        raise ValueError(f"duplicate {label} id")
    return {item["id"]: item for item in items}


def validate(matter):
    for text in strings(matter):
        if "\ufffd" in text or not safe_fragment(text):
            raise ValueError(f"unsafe text {text!r}")
        if unknown := set(re.findall(r"\{([^}]*)\}", text)) - FIELDS:
            raise ValueError(f"unknown field {sorted(unknown)}")
    if not matter["sources"]:
        raise ValueError("missing provenance")
    for source in matter["sources"]:
        for key in ("url", "retrieved", "reuse", "observations"):
            if not source.get(key):
                raise ValueError(f"missing provenance {key}")
        if not source.get("digest") and not source.get("digestGap"):
            raise ValueError("missing provenance digest")

    people = unique(matter["people"], "person")
    documents = unique(matter["documents"], "document")
    revisions = unique(matter["revisions"], "revision")
    unique(matter["activities"] + matter["routine"], "activity")
    for person in people.values():
        if not person["address"].endswith((".example", ".test", ".invalid")):
            raise ValueError("address is not reserved")
    for revision in revisions.values():
        if revision["document"] not in documents:
            raise ValueError("broken document reference")

    known = {person: set() for person in people}
    created = set()
    previous = None
    for activity in sorted(
        matter["activities"], key=lambda a: datetime.fromisoformat(a["at"])
    ):
        label = activity["id"]
        actor = activity["actor"]
        if activity["action"] not in ACTIONS:
            raise ValueError(f"{label} unknown action")
        recipients = activity.get("to", [])
        if actor not in people or any(r not in people for r in recipients):
            raise ValueError(f"{label} broken person reference")
        at = datetime.fromisoformat(activity["at"])
        local = at.astimezone(ZoneInfo(people[actor]["zone"]))
        if at.utcoffset() != local.utcoffset():
            raise ValueError(f"{label} offset does not match the actor's zone")
        if previous == at:
            raise ValueError(f"{label} ambiguous order")
        previous = at
        if name := activity.get("replyTo"):
            parent = next(a for a in matter["activities"] if a["id"] == name)
            if actor not in {parent["actor"], *parent.get("to", [])}:
                raise ValueError(f"{label} replies to mail {actor} never received")
        for key in ("uses", "attaches"):
            if (name := activity.get(key)) and name not in known[actor]:
                raise ValueError(f"{label} {actor} does not yet have {name}")
        if name := activity.get("creates"):
            if name not in revisions or name in created:
                raise ValueError(f"{label} broken revision reference")
            created.add(name)
            known[actor].add(name)
        if name := activity.get("attaches"):
            for recipient in recipients:
                known[recipient].add(name)
            plain = activity.get("bodyWithoutAttachment")
            if not plain or ENCLOSURE.search(plain):
                raise ValueError(f"{label} needs wording without an enclosure")
    if created != set(revisions):
        raise ValueError("revision never created")


def facts(text):
    """Amounts, rates and placeholders, which no translation may change."""
    return sorted(re.findall(r"\d+,\d{3}|\d+%|\{\w+\}", text))


def validate_pack(matter, pack):
    for text in strings(pack):
        if "\ufffd" in text or not safe_fragment(text):
            raise ValueError(f"unsafe text {text!r}")
    pairs = [
        (r["id"], r["text"], pack["revisions"][r["id"]]) for r in matter["revisions"]
    ]
    for item in matter["activities"] + matter["routine"]:
        words = pack["activities"] if "actor" in item else pack["routine"]
        for key in ("subject", "body", "bodyWithoutAttachment"):
            if key in item:
                pairs.append((f"{item['id']} {key}", item[key], words[item["id"]][key]))
    for label, source, translated in pairs:
        if facts(source) != facts(translated):
            raise ValueError(f"{label} changes a fact")
        if source == translated:
            raise ValueError(f"{label} is not translated")
    if set(pack["documents"]) != {d["id"] for d in matter["documents"]}:
        raise ValueError("missing document title")
    for key in ("weekdays", "labels"):
        if len(pack[key]) != len(matter[key]):
            raise ValueError(f"missing {key}")


def load_matter(matter_id):
    path = ROOT / f"src/RawCollections/Matters/{matter_id}.json"
    return json.loads(path.read_text(encoding="utf-8"))


class RawMatterTests(unittest.TestCase):
    def setUp(self):
        self.matter = load_matter("corporate-discovery")

    def test_every_matter_is_valid(self):
        self.assertTrue(MATTERS)
        for path in MATTERS:
            with self.subTest(matter=path.stem):
                matter = json.loads(path.read_text(encoding="utf-8"))
                validate(matter)
                self.assertEqual(path.stem, matter["matterId"])

    def test_every_pack_keeps_the_facts(self):
        packs = sorted((ROOT / "src/RawCollections/Packs").glob("*-*.*.json"))
        self.assertTrue(packs)
        for path in packs:
            with self.subTest(pack=path.stem):
                pack = json.loads(path.read_text(encoding="utf-8"))
                matter_id = path.stem.rsplit(".", 1)[0]
                validate_pack(load_matter(matter_id), pack)
                self.assertEqual(path.stem, f"{matter_id}.{pack['language']}")

        path = ROOT / "src/RawCollections/Packs/corporate-discovery.de.json"
        changed = json.loads(path.read_text(encoding="utf-8"))
        changed["revisions"]["deck-r1"] = changed["revisions"]["deck-r1"].replace(
            "8%", "9%"
        )
        with self.assertRaisesRegex(ValueError, "changes a fact"):
            validate_pack(self.matter, changed)

    def test_sealed_keys_agree_with_the_library(self):
        for path in MATTERS:
            with self.subTest(matter=path.stem):
                self.check_key(load_matter(path.stem))

    def check_key(self, matter):
        path = ROOT / f"tests/raw-collections/{matter['matterId']}.expected.json"
        key = json.loads(path.read_text(encoding="utf-8"))
        answer = key["answer"]
        for rate, net in (("draftRate", "draftNet"), ("approvedRate", "approvedNet")):
            self.assertEqual(answer[net], answer["base"] * (100 - answer[rate]) // 100)
        self.assertEqual(key["timeline"], [a["id"] for a in matter["activities"]])
        revisions = {r["id"]: r["text"] for r in matter["revisions"]}
        activities = {a["id"]: a for a in matter["activities"]}
        self.assertEqual(3, len(key["proof"]))
        for name in key["proof"]:
            text = revisions.get(name) or activities[name]["body"]
            self.assertIn(f"{answer['approvedNet']:,}", text)
        first, second = (revisions[n] for n in key["nearDuplicates"][0])
        self.assertEqual(first.replace(*key["nearDuplicateChange"]), second)

    def test_chat_packs_keep_the_shape(self):
        folder = ROOT / "src/RawCollections/Packs"
        english = json.loads((folder / "chat.en.json").read_text(encoding="utf-8"))
        packs = sorted(folder.glob("chat.*.json"))
        languages = {
            path.stem.rsplit(".", 1)[1] for path in folder.glob("*-*.*.json")
        } | {"en"}
        self.assertEqual(languages, {path.stem.split(".", 1)[1] for path in packs})
        for path in packs:
            with self.subTest(pack=path.stem):
                pack = json.loads(path.read_text(encoding="utf-8"))
                self.assertEqual(set(english), set(pack))
                for text in strings(pack):
                    self.assertTrue(safe_fragment(text) and "\ufffd" not in text)
                for name in ("general", "document", "openers", "replies"):
                    self.assertEqual(
                        [facts(line) for line in english[name]],
                        [facts(line) for line in pack[name]],
                    )
                self.assertEqual(
                    [facts(m["subject"] + m["body"]) for m in english["mail"]],
                    [facts(m["subject"] + m["body"]) for m in pack["mail"]],
                )

    def test_defects_are_rejected(self):
        def broken(change):
            matter = copy.deepcopy(self.matter)
            change(matter)
            return matter

        def activity(matter, name):
            return next(a for a in matter["activities"] if a["id"] == name)

        cases = {
            "duplicate": lambda m: m["activities"].append(m["activities"][0]),
            "provenance": lambda m: m["sources"][0].pop("reuse"),
            "unsafe text": lambda m: m["revisions"][0].update(text="Cafe\u0301"),
            "unknown field": lambda m: m["routine"][0].update(body="{amount}"),
            "reserved": lambda m: m["people"][0].update(address="a@b.com"),
            "offset": lambda m: activity(m, "A01").update(
                at="2024-03-04T09:10:00+00:00"
            ),
            "does not yet have": lambda m: activity(m, "A02").update(actor="lena"),
            "never received": lambda m: activity(m, "A02").update(to=["omar"]),
            "broken revision": lambda m: activity(m, "A01").update(creates="x"),
            "enclosure": lambda m: activity(m, "A02").update(
                bodyWithoutAttachment="See attached."
            ),
        }
        for message, change in cases.items():
            with self.subTest(defect=message):
                with self.assertRaisesRegex(ValueError, message):
                    validate(broken(change))


if __name__ == "__main__":
    unittest.main()
