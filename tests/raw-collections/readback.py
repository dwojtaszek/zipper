"""Read product ZIPs independently. Run with uv run tests/raw-collections/readback.py."""
# /// script
# requires-python = ">=3.11"
# dependencies = ["libarchive-c==5.3", "libpff-python==20261030", "jsonschema==4.25.1"]
# ///

import argparse
import io
import json
import sqlite3
import subprocess
import tempfile
import zipfile
from collections import Counter
from email import message_from_bytes
from pathlib import Path
from time import monotonic

import libarchive
import pypff
from jsonschema import Draft7Validator

DLL = Path(__file__).resolve().parents[2] / "src/bin/Release/net10.0/Zipper.dll"
WEIGHTS = dict(
    docx=200, eml=200, odp=20, ods=30, odt=40, pdf=200, pptx=60, rsmf=129, xlsx=120
)


def check(ok, field):
    if not ok:
        raise ValueError(field)


def failed_write(work):
    import os
    import resource
    import signal

    # Limit only the child, without exhausting the host's disk.
    def limit():
        signal.signal(signal.SIGXFSZ, signal.SIG_IGN)
        resource.setrlimit(resource.RLIMIT_FSIZE, (4 << 20, 4 << 20))

    args = [
        "dotnet",
        DLL,
        "--raw-matter",
        "corporate-discovery",
        "--count",
        "20000",
        "--custodian-count",
        "3",
        "--type",
        "eml",
        "--seed",
        "42",
        "--output-path",
        "intake",
        "--start-date",
        "2024-03-01",
        "--end-date",
        "2024-03-30",
        "--expected-gap-report",
        "report.json",
    ]
    # CoreCLR otherwise hits the file limit on its JIT memfd before opening the ZIP.
    result = subprocess.run(
        args,
        cwd=work,
        preexec_fn=limit,
        capture_output=True,
        text=True,
        timeout=60,
        env={**os.environ, "DOTNET_EnableWriteXorExecute": "0", "LC_ALL": "C"},
    )
    check(
        result.returncode == 1 and "file length was too large" in result.stderr,
        result.stderr,
    )
    check(not list((work / "intake").iterdir()), "partial intake")
    check(not (work / "report.json").exists(), "published report after failed write")
    check(not list(work.glob("*.tmp")), "report staging residue")
    subprocess.run(args, cwd=work, check=True, timeout=60)
    check((work / "report.json").is_file(), "retry missing report")
    check(len(list((work / "intake").glob("*.zip"))) == 1, "retry missing ZIP")


def messages(folder):
    count = 0
    for message in folder.sub_messages:
        check(message.subject and message.plain_text_body, "empty PST message")
        count += 1
    return count + sum(messages(child) for child in folder.sub_folders)


def mailbox(data, path):
    path.write_bytes(data)
    store = pypff.file()
    store.open(str(path))
    try:
        count = messages(store.root_folder)
        check(count == 500, f"PST messages: {count}")
        return count
    finally:
        store.close()
        path.unlink()


def conversation(mail, validator):
    parts = [p for p in mail.walk() if p.get_filename() == "rsmf.zip"]
    check(len(parts) == 1, "missing or duplicate chat ZIP")
    with zipfile.ZipFile(io.BytesIO(parts[0].get_payload(decode=True))) as chat:
        manifest = json.loads(chat.read("rsmf_manifest.json"))
        if validator is not None:
            validator.validate(manifest)
        check(manifest["version"] == "2.0.0", "chat version")
        people = {p["id"] for p in manifest["participants"]}
        conversations = {c["id"] for c in manifest["conversations"]}
        seen = set()
        for event in manifest["events"]:
            check(event["participant"] in people, "unknown participant")
            check(event["conversation"] in conversations, "unknown conversation")
            check("parent" not in event or event["parent"] in seen, "orphan reply")
            check(event["id"] not in seen, "duplicate event")
            seen.add(event["id"])
            for media in event.get("attachments", []):
                check(len(chat.read(media["id"])) == media["size"], "media size")
        check(len(seen) == 50 == int(mail["X-RSMF-EventCount"]), "event count")
        return len(seen)


def render(work, documents, tika):
    inputs = [p for p in documents if p.suffix != ".pdf"]
    subprocess.run(
        [
            "soffice",
            f"-env:UserInstallation={(work / 'profile').as_uri()}",
            "--headless",
            "--convert-to",
            "pdf",
            "--outdir",
            work,
            *inputs,
        ],
        check=True,
        timeout=180,
        stdout=subprocess.DEVNULL,
    )
    for doc in documents:
        text = subprocess.check_output(
            ["pdftotext", doc.with_suffix(".pdf"), "-"], timeout=30
        ).decode()
        check(text.strip() and "\ufffd" not in text, f"bad text: {doc.name}")
    for doc in inputs:
        text = subprocess.check_output(
            ["java", "-jar", tika, "--text", doc], timeout=60
        ).decode()
        check(text.strip() and "\ufffd" not in text, f"Tika text: {doc.name}")


def verify(work, count, owners, matter, office, validator, tika):
    started = monotonic()
    args = [
        "dotnet",
        DLL,
        "--raw-matter",
        matter,
        "--count",
        str(count),
        "--custodian-count",
        str(owners),
        "--seed",
        "42",
        "--output-path",
        "out",
    ]
    if office:
        args += [
            "--types",
            "pst:1,odt:1,ods:1,odp:1,doc:1,docx:1,pdf:1,ppt:1,"
            "pptx:1,xls:1,xlsx:1,rsmf:3",
        ]
    subprocess.run(args, cwd=work, check=True)
    archive = work / "out" / f"raw_{matter}_42.zip"
    print(
        f"Generated {count} files, {archive.stat().st_size} bytes, "
        f"{monotonic() - started:.1f}s",
        flush=True,
    )
    types, roots = Counter(), Counter()
    records = events = 0
    documents = []
    db = sqlite3.connect(work / "inventory.sqlite")
    try:
        db.execute("CREATE TABLE paths(name TEXT PRIMARY KEY) WITHOUT ROWID")
        with libarchive.file_reader(str(archive)) as entries:
            for entry in entries:
                name = entry.pathname
                check(entry.isfile, f"unexpected directory or link: {name}")
                db.execute("INSERT INTO paths VALUES (?)", (name.casefold(),))
                root, _, _ = name.split("/", 2)
                kind = name.rsplit(".", 1)[1]
                types[kind] += 1
                roots[root] += 1
                data = b"".join(entry.get_blocks())
                check(data, f"empty member: {name}")
                try:
                    if kind == "pst":
                        records += mailbox(data, work / "store.pst")
                    elif kind == "rsmf":
                        events += conversation(message_from_bytes(data), validator)
                    elif kind == "eml":
                        mail = message_from_bytes(data)
                        check(mail["Message-ID"] and mail["Date"], "mail headers")
                    elif kind == "pdf":
                        check(
                            data.startswith(b"%PDF-") and b"%%EOF" in data[-128:], "PDF"
                        )
                    elif kind not in ("doc", "ppt", "xls"):
                        with zipfile.ZipFile(io.BytesIO(data)) as doc:
                            check(doc.testzip() is None, "Office CRC")
                    if office and kind not in ("pst", "rsmf", "eml"):
                        path = work / f"{len(documents)}.{kind}"
                        path.write_bytes(data)
                        documents.append(path)
                except Exception as error:
                    raise ValueError(f"{name}: {error}") from error
    finally:
        db.close()
    check(len(roots) == owners and set(roots.values()) == {count // owners}, roots)
    if office:
        expected = dict.fromkeys(
            "pst odt ods odp doc docx pdf ppt pptx xls xlsx".split(), 4
        )
        expected["rsmf"] = 12
        render(work, documents, tika)
    elif count == 1_000_000:
        expected = {
            key: weight * (1001 if owners == 1 else 1000)
            for key, weight in WEIGHTS.items()
        }
        expected["pst"] = owners
    else:
        expected = types
    check(types == expected, f"expected {expected}, got {types}")
    check(records == 500 * expected["pst"], records)
    check(events == 50 * expected["rsmf"], events)
    print(
        f"Verified {matter} roots={owners} files={sum(types.values())} "
        f"messages={records} events={events} total={monotonic() - started:.1f}s",
        flush=True,
    )


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("mode", choices=["office", "pilot", "million"])
    parser.add_argument("--schema", type=Path)
    parser.add_argument("--tika", type=Path)
    options = parser.parse_args()
    mode = options.mode
    schema = None
    if mode == "office":
        if not options.schema or not options.tika:
            parser.error("office needs --schema and --tika")
        schema = Draft7Validator(json.loads(options.schema.read_bytes()))
        with tempfile.TemporaryDirectory(dir=Path.cwd()) as directory:
            failed_write(Path(directory))
    cases = {
        "office": [
            (56, 4, topic)
            for topic in (
                "corporate-discovery",
                "criminal-prosecution",
                "drug-discovery",
            )
        ],
        "pilot": [(30_000, 30, "corporate-discovery")],
        "million": [(1_000_000, n, "corporate-discovery") for n in (1, 1000)],
    }
    for case in cases[mode]:
        with tempfile.TemporaryDirectory(dir=Path.cwd()) as directory:
            verify(Path(directory), *case, mode == "office", schema, options.tika)
