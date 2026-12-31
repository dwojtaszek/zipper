"""Independent #1848 readback. Run against a published RawPst executable."""

import argparse
import hashlib
import subprocess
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


def read_folder(folder, owner, draft_hash, indices, receipts):
    parents = {1: None, 2: 1, 3: 2, 4: 1}
    ids = {i: f"<m{i}@example.test>" for i in parents}
    for message in folder.sub_messages:
        props = {p.entry_type: p.data for p in message.record_sets[0].entries}

        def text(tag, values=props):
            return values.get(tag, b"").decode("utf-16le").rstrip("\0")

        mid = text(0x1035)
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
        read_folder(child, owner, draft_hash, indices, receipts)


def verify(path, owner, draft_hash, routine_count=0):
    store = pypff.file()
    store.open(str(path))
    try:
        indices = {}
        receipts = {
            f"<receipt{i}@example.test>": i for i in range(1, routine_count + 1)
        }
        read_folder(store.root_folder, owner, draft_hash, indices, receipts)
        check(owner + " missing receipts", len(receipts), 0)
        check(owner + " messages", set(indices), {1, 2, 3, 4})
        check(owner + " root length", len(indices[1]), 22)
        for child, parent in [(2, 1), (3, 2), (4, 1)]:
            check(f"{owner}/M{child} index", indices[child][:-5], indices[parent])
        check(owner + " distinct branches", indices[2] != indices[4], True)
        return indices
    finally:
        store.close()


def run(executable, directory):
    directory.mkdir()
    draft = directory / "draft.zip"
    with zipfile.ZipFile(draft, "x") as archive:
        archive.writestr(
            zipfile.ZipInfo("renewal.csv"),
            b"id,base,discount,net\nR17,100000,12%,88000\n",
        )
    expected = digest(draft.read_bytes())
    subprocess.run([executable], cwd=directory, check=True, timeout=60)
    first = verify(directory / "A.pst", "A", expected)
    check("shared index", verify(directory / "B.pst", "B", expected), first)
    for owner in ("A", "B"):
        path = directory / f"full-{owner}.pst"
        check(path.name, verify(path, owner, expected, routine_count=496), first)
        print(path.name, "500 messages", path.stat().st_size, "bytes")
    for name, reason in [
        ("wrong-parent", "A/M3 parent"),
        ("wrong-attachment", "A/M1 attachment"),
    ]:
        try:
            verify(directory / (name + ".pst"), "A", expected)
        except ValueError as exc:
            check(name, str(exc).split(":")[0], reason)
        else:
            raise ValueError(f"missed {name}")
    try:
        verify(directory / "empty-map.pst", "A", expected)
    except OSError as exc:
        if "missing name to id map class identifiers data" not in str(exc):
            raise
        print("Empty-map diagnostic reproduced. Desktop compatibility remains open.")
    else:
        print("Empty-map store readable with this reader.")
    return {p.name: digest(p.read_bytes()) for p in directory.glob("*.pst")}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("executable", type=Path)
    parser.add_argument(
        "output", type=Path, help="New directory for desktop inspection"
    )
    args = parser.parse_args()
    binary = args.executable.resolve(strict=True)
    results = run(binary, args.output)
    with tempfile.TemporaryDirectory() as tmp:
        check("replay", run(binary, Path(tmp) / "repeat"), results)
    print(
        "Paired readback, negative controls and replay passed with libpff",
        pypff.get_version(),
    )
