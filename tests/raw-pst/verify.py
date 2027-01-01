"""Independent #1848 readback. Run against a published RawPst executable."""

import argparse
import hashlib
import struct
import subprocess
import uuid
import tempfile
import zipfile
from datetime import datetime, timedelta
from pathlib import Path

import pypff


def check(label, actual, expected):
    if actual != expected:
        raise ValueError(f"{label}: expected {expected!r}, got {actual!r}")


def digest(data):
    return hashlib.sha256(data).hexdigest()


def reminder_tag(store):
    # MS-PST NID_NAME_TO_ID_MAP. Numeric names encode the GUID index above bit 0.
    mapping = next(
        item for item in store.root_item.sub_items if item.identifier == 0x61
    )
    props = {
        p.entry_type: p.data
        for p in mapping.record_sets[0].entries
        if p.entry_type in (2, 3)
    }
    common = uuid.UUID("00062008-0000-0000-c000-000000000046").bytes_le
    for lid, flags, index in struct.iter_unpack("<IHH", props[3]):
        start = ((flags >> 1) - 3) * 16
        if (
            lid == 0x8503
            and not flags & 1
            and start >= 0
            and props[2][start : start + 16] == common
        ):
            return 0x8000 + index
    raise ValueError("missing PidLidReminderSet mapping")


def read_folder(folder, owner, draft_hash, indices, receipts, reminder, records):
    parents = {1: None, 2: 1, 3: 2, 4: 1}
    ids = {i: f"<m{i}@example.test>" for i in parents}
    for message in folder.sub_messages:
        props = {p.entry_type: p.data for p in message.record_sets[0].entries}

        def text(tag, values=props):
            return values.get(tag, b"").decode("utf-16le").rstrip("\0")

        mid = text(0x1035)
        if records is not None:
            records[owner, mid] = props
        if mid in receipts:
            number = receipts.pop(mid)
            sender = "A" if number % 2 == 0 else "B"
            check(mid, message.sender_name, sender)
            check(mid, message.subject, f"Delivery receipt {number}")
            check(mid, folder.name, "Sent Items" if sender == owner else "Inbox")
            check(mid, message.number_of_attachments, 0)
            continue
        i = next((k for k, v in ids.items() if v == mid), None)
        if i is None or i in indices:
            raise ValueError(f"{owner}: unknown or repeated message {mid}")
        label = f"{owner}/M{i}"
        if reminder is not None:
            check(label + " reminder present", reminder in props, True)
            prop = next(
                p for p in message.record_sets[0].entries if p.entry_type == reminder
            )
            check(label + " reminder type", prop.value_type, 0x000B)
            check(label + " reminder", prop.data_as_boolean, False)
        sender = "B" if i == 2 else "A"
        check(label + " sender", message.sender_name, sender)
        check(
            label + " folder", folder.name, "Sent Items" if sender == owner else "Inbox"
        )
        check(label + " subject", message.subject, "R17 東京 Αθήνα")
        check(
            label + " body",
            message.plain_text_body.decode(),
            "Łódź Αθήνα Москва 東京 한국 ไทย हिन्दी বাংলা தமிழ் é שלום",
        )
        check(label + " topic", text(0x70), "R17")
        check(label + " code page", int.from_bytes(props[0x3FDE], "little"), 65001)
        check(label + " parent", text(0x1042), ids.get(parents[i], ""))
        references = {1: "", 2: ids[1], 3: ids[1] + " " + ids[2], 4: ids[1]}
        check(label + " references", text(0x1039), references[i])
        indices[i] = props[0x71]
        sent = datetime(2026, 1, 1, 9, i)
        check(label + " submitted", message.client_submit_time, sent)
        check(label + " delivered", message.delivery_time, sent + timedelta(seconds=5))
        check(label + " offset", "+0530" in message.transport_headers, True)
        check(label + " attachment count", message.number_of_attachments, int(i == 1))
        if i == 1:
            attachment = message.attachments[0]
            check(
                label + " attachment",
                digest(attachment.read_buffer(attachment.size)),
                draft_hash,
            )
    for child in folder.sub_folders:
        read_folder(child, owner, draft_hash, indices, receipts, reminder, records)


def verify(path, owner, draft_hash, routine_count=0, *, records=None, named=True):
    store = pypff.file()
    store.open(str(path))
    try:
        reminder = reminder_tag(store) if named else None
        indices = {}
        receipts = {
            f"<receipt{i}@example.test>": i for i in range(1, routine_count + 1)
        }
        read_folder(
            store.root_folder, owner, draft_hash, indices, receipts, reminder, records
        )
        if not named and path.name == "empty-one-A.pst":
            # OneMail registers the name even when messages have no reminder value.
            tag = reminder_tag(store)
            for identity, props in records.items():
                check(f"{identity} unexpected reminder", tag in props, False)
        check(owner + " missing receipts", len(receipts), 0)
        check(owner + " messages", set(indices), {1, 2, 3, 4})
        check(owner + " root length", len(indices[1]), 22)
        for child, parent in [(2, 1), (3, 2), (4, 1)]:
            check(f"{owner}/M{child} index", indices[child][:-5], indices[parent])
        check(owner + " distinct branches", indices[2] != indices[4], True)
        return indices
    finally:
        store.close()


def prepare(directory):
    directory.mkdir()
    draft = directory / "draft.zip"
    with zipfile.ZipFile(draft, "x") as archive:
        archive.writestr(
            zipfile.ZipInfo("renewal.csv"),
            b"id,base,discount,net\nR17,100000,12%,88000\n",
        )
    return digest(draft.read_bytes())


def without_reminder(path, expected):
    try:
        verify(path, "A", expected, named=False, records={})
    except OSError as exc:
        failure = {
            "empty-map.pst": "missing name to id map class identifiers data",
            "empty-builder-A.pst": "missing name to id map entries data",
        }.get(path.name)
        if not failure or failure not in str(exc):
            raise
        print(
            path.name,
            "No explicit reminder: diagnostic reproduced. Desktop compatibility remains open.",
        )
    else:
        print(path.name, "No explicit reminder: store readable with this reader.")


def candidates(executable, directory):
    expected = prepare(directory)
    subprocess.run([executable], cwd=directory, check=True, timeout=60)
    results = {}
    records = {}
    for writer in ("one", "builder"):
        without_reminder(directory / f"empty-{writer}-A.pst", expected)
        paths = []
        first = None
        for owner in "AB":
            path = directory / f"{writer}-{owner}.pst"
            full = directory / f"full-{writer}-{owner}.pst"
            paths.extend([path, full])
            indices = verify(path, owner, expected)
            if first is None:
                first = indices
            check(writer + " shared index", indices, first)
            fields = records if writer == "builder" else None
            check(full.name, verify(full, owner, expected, 496, records=fields), first)
        results[writer] = [digest(path.read_bytes()) for path in paths]
        print(writer, "store bytes", [path.stat().st_size for path in paths])
    return results, records


def compare_properties(before, after):
    check("PstBuilder replay IDs", before.keys(), after.keys())
    changed = set()
    for key, fields in before.items():
        other = after[key]
        check(f"{key} tags", fields.keys(), other.keys())
        changed.update(tag for tag in fields if fields[tag] != other[tag])
    print("PstBuilder changed message properties", sorted(map(hex, changed)))
    check("PstBuilder full replay records", len(before), 1000)
    if changed - {0x300B}:
        raise ValueError("Unexpected replay differences beyond PR_SEARCH_KEY")


def batch(executable, directory, writer=None):
    expected = prepare(directory)
    command = [executable, "--batch"] + ([writer] if writer else [])
    subprocess.run(command, cwd=directory, check=True, timeout=300)
    check("batch count", len(list(directory.glob("*.pst"))), 100)
    total = 0
    for i in range(100):
        path = directory / f"batch-{i}.pst"
        verify(path, "AB"[i % 2], expected, routine_count=496)
        total += path.stat().st_size
    print("Verified 50,000 messages in 100 stores,", total, "bytes")


def run(executable, directory):
    expected = prepare(directory)
    subprocess.run([executable], cwd=directory, check=True, timeout=60)
    first = verify(directory / "A.pst", "A", expected)
    check("shared index", verify(directory / "B.pst", "B", expected), first)
    for owner in ("A", "B"):
        path = directory / f"full-{owner}.pst"
        check(path.name, verify(path, owner, expected, routine_count=496), first)
        print(path.name, "500 messages", path.stat().st_size, "bytes")
    for name, reason in [
        ("wrong-parent", "A/M3 parent"),
        ("wrong-reminder", "A/M2 reminder"),
        ("wrong-attachment", "A/M1 attachment"),
    ]:
        try:
            verify(directory / (name + ".pst"), "A", expected)
        except ValueError as exc:
            check(name, str(exc).split(":")[0], reason)
        else:
            raise ValueError(f"missed {name}")
    without_reminder(directory / "empty-map.pst", expected)
    return {p.name: digest(p.read_bytes()) for p in directory.glob("*.pst")}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("executable", type=Path)
    parser.add_argument(
        "output", type=Path, help="New directory for desktop inspection"
    )
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--batch", action="store_true")
    mode.add_argument("--candidates", action="store_true")
    parser.add_argument("--writer", choices=["one", "builder"])
    args = parser.parse_args()
    binary = args.executable.resolve(strict=True)
    if args.candidates:
        first, before = candidates(binary, args.output)
        with tempfile.TemporaryDirectory() as tmp:
            second, after = candidates(binary, Path(tmp) / "repeat")
        compare_properties(before, after)
        check("OneMail replay", second["one"], first["one"])
        print("PstBuilder byte replay:", first["builder"] == second["builder"])
        raise SystemExit(0)
    if args.batch:
        batch(binary, args.output, args.writer)
        raise SystemExit(0)
    results = run(binary, args.output)
    with tempfile.TemporaryDirectory() as tmp:
        check("replay", run(binary, Path(tmp) / "repeat"), results)
    print(
        "Paired readback, negative controls and replay passed with libpff",
        pypff.get_version(),
    )
