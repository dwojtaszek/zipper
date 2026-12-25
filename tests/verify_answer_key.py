#!/usr/bin/env python3
"""Independent Relativity + EDRM checker for Zipper Answer Key archives.

Usage:
    python3 tests/verify_answer_key.py ARCHIVE.zip ARCHIVE_answer_key.json [PROCESSING.csv]

Optional normalized global processing export: Control Number,Group,heliotrope,amber lantern.
Use the same nonempty Group for every member including the original, blank for unique
records, and 0/1 for the two search results. Include every record before suppression.
"""

from __future__ import annotations

import csv
import hashlib
import json
import re
import sys
import zipfile
from datetime import timezone
from email import policy
from email.parser import BytesParser
from email.utils import parsedate_to_datetime
from pathlib import Path

DOC_ID_RE = re.compile(r"(\d{8})\.(eml|pdf)$", re.IGNORECASE)
TXT_ID_RE = re.compile(r"(\d{8})\.txt$", re.IGNORECASE)
Tj_RE = re.compile(rb"\((?:\\.|[^\\)])*\) Tj")
MAILBOX_RE = re.compile(r'^(?:"([^"]*)"|([^<]*?))\s*<([^>]+)>\s*$')
STRIP_BODY = str.maketrans("", "", "\r\n \t")


def unicode_sha256(text: str) -> str:
    return hashlib.sha256(text.encode("utf-16le")).hexdigest()


def parse_mailbox(value: str) -> tuple[str, str]:
    value = (value or "").strip()
    match = MAILBOX_RE.match(value)
    if match:
        name = (match.group(1) or match.group(2) or "").strip()
        return name, match.group(3).strip()
    return "", value


def split_addresses(header: str | None) -> list[str]:
    if not header:
        return []
    return [part.strip() for part in header.split(",") if part.strip()]


def client_submit_time(date_header: str) -> str:
    parsed = parsedate_to_datetime(date_header)
    if parsed.tzinfo is not None:
        parsed = parsed.astimezone(timezone.utc).replace(tzinfo=None)
    hour12 = parsed.hour % 12
    if hour12 == 0:
        hour12 = 12
    ampm = "AM" if parsed.hour < 12 else "PM"
    return f"{parsed.month}/{parsed.day}/{parsed.year} {hour12:02d}:{parsed.minute:02d}:{parsed.second:02d} {ampm}"


def body_text(message) -> str:
    if message.is_multipart():
        for part in message.walk():
            if part.get_content_type() != "text/plain":
                continue
            if part.get_content_disposition() == "attachment":
                continue
            payload = part.get_payload(decode=True)
            if payload is None:
                continue
            charset = part.get_content_charset() or "utf-8"
            return payload.decode(charset, errors="replace")
        return ""
    payload = message.get_payload(decode=True)
    if payload is None:
        return str(message.get_payload() or "")
    charset = message.get_content_charset() or "utf-8"
    return payload.decode(charset, errors="replace")


def attachment_payloads(message) -> list[bytes]:
    blobs: list[bytes] = []
    if not message.is_multipart():
        return blobs
    for part in message.walk():
        disposition = part.get_content_disposition()
        filename = part.get_filename()
        if disposition != "attachment" and not filename:
            continue
        if part.get_content_type() == "text/plain" and disposition != "attachment":
            continue
        payload = part.get_payload(decode=True)
        if payload:
            blobs.append(payload)
    return blobs


def attachment_hash(blobs: list[bytes]) -> str:
    concatenated = "".join(hashlib.sha256(blob).hexdigest() for blob in blobs)
    return unicode_sha256(concatenated)


def relativity_key(message) -> tuple[str, str, str, str]:
    body = unicode_sha256(body_text(message).translate(STRIP_BODY))
    sender_name, sender_email = parse_mailbox(message.get("From", ""))
    header = unicode_sha256(
        "\r\n".join(
            [
                message.get("Subject", "") or "",
                sender_name,
                sender_email,
                client_submit_time(message.get("Date", "")),
            ]
        )
    )
    recipient_parts: list[str] = []
    for header_name in ("To", "Cc", "Bcc"):
        for address in split_addresses(message.get(header_name)):
            name, email = parse_mailbox(address)
            recipient_parts.append(f"{name}\r\n{email}\r\n")
    recipient = unicode_sha256("".join(recipient_parts))
    attach = attachment_hash(attachment_payloads(message))
    return body, header, recipient, attach


def edrm_mih(message) -> str | None:
    message_id = message.get("Message-ID")
    if not message_id:
        return None
    value = message_id.strip()
    if not (value.startswith("<") and value.endswith(">")):
        return None
    return hashlib.md5(value.encode("ascii")).hexdigest()


def document_id(entry_name: str) -> tuple[str, str] | None:
    match = DOC_ID_RE.search(entry_name.replace("\\", "/"))
    if not match:
        return None
    return f"DOC{match.group(1)}", match.group(2).lower()


def unescape_pdf_string(payload: bytes) -> str:
    out = bytearray()
    i = 0
    while i < len(payload):
        if payload[i] == 0x5C and i + 1 < len(payload):  # backslash
            nxt = payload[i + 1]
            if nxt in (0x6E, 0x72, 0x74):  # n r t
                out.extend({0x6E: b"\n", 0x72: b"\r", 0x74: b"\t"}[nxt])
                i += 2
                continue
            if 0x30 <= nxt <= 0x37:
                octal = bytearray()
                j = i + 1
                while j < len(payload) and j < i + 4 and 0x30 <= payload[j] <= 0x37:
                    octal.append(payload[j])
                    j += 1
                out.append(int(octal.decode("ascii"), 8) & 0xFF)
                i = j
                continue
            out.append(nxt)
            i += 2
            continue
        out.append(payload[i])
        i += 1
    return out.decode("latin-1", errors="replace")


def extract_pdf_words(raw: bytes) -> list[str]:
    words: list[str] = []
    for match in Tj_RE.finditer(raw):
        inner = match.group(0)[1:-4]  # drop "(" and ") Tj"
        text = unescape_pdf_string(inner)
        words.extend(text.split())
    return words


def load_documents(archive_path: Path) -> tuple[dict[str, tuple[str, bytes]], dict[str, bytes]]:
    documents: dict[str, tuple[str, bytes]] = {}
    texts: dict[str, bytes] = {}
    with zipfile.ZipFile(archive_path) as archive:
        for info in archive.infolist():
            name = info.filename.replace("\\", "/")
            if info.is_dir():
                continue
            lower = name.lower()
            if "_attachment" in lower:
                continue
            if lower.endswith(".txt"):
                match = TXT_ID_RE.search(name)
                if match:
                    key = f"DOC{match.group(1)}"
                    if key in texts:
                        raise ValueError(f"duplicate text {key}")
                    texts[key] = archive.read(info)
                continue
            parsed = document_id(name)
            if parsed is None:
                continue
            doc_id, kind = parsed
            if doc_id in documents:
                raise ValueError(f"duplicate native {doc_id}")
            documents[doc_id] = (kind, archive.read(info))
    return documents, texts


def clusters_from_keys(keys: dict[str, tuple]) -> dict[tuple, set[str]]:
    groups: dict[tuple, set[str]] = {}
    for doc_id, key in keys.items():
        groups.setdefault(key, set()).add(doc_id)
    return groups


def load_answer(path: Path) -> dict:
    return json.loads(path.read_text(encoding="utf-8"))


def answer_groups(answer: dict) -> dict[str, set[str]]:
    groups: dict[str, set[str]] = {}
    for group in answer.get("duplicateGroups", []):
        original = group["original"]
        copies = {copy["id"] for copy in group.get("copies", [])}
        groups[original] = copies
    return groups


NEAR_MISS_COMPONENT = {
    "BodyWord": "body",
    "SubjectCase": "header",
    "SentSecond": "header",
    "Recipient": "recipient",
    "Bcc": "recipient",
    "Attachment": "attach",
}


def component_tuple(key: tuple) -> dict[str, str] | None:
    if not key or key[0] != "eml" or len(key) != 5:
        return None
    return {
        "body": key[1],
        "header": key[2],
        "recipient": key[3],
        "attach": key[4],
    }


def extracted_text(doc_id: str, texts: dict[str, bytes]) -> str:
    raw = texts.get(doc_id)
    if raw is None:
        return ""
    return raw.decode("utf-8", errors="replace")


DAT_COL = "\x14"
DAT_QUOTE = "\xfe"


def unquote_dat(cell: str) -> str:
    return cell.strip(DAT_QUOTE)


def verify_dedupe_group_ids(dat_path: Path, expected: dict[str, set[str]], documents: dict) -> list[str]:
    text = dat_path.read_text(encoding="utf-8-sig")
    lines = [line for line in text.splitlines() if line]
    if not lines:
        return [f"empty DAT {dat_path}"]
    header = [unquote_dat(part) for part in lines[0].split(DAT_COL)]
    control_idx = header.index("Control Number")
    controls = [unquote_dat(line.split(DAT_COL)[control_idx]) for line in lines[1:]]
    if len(controls) != len(documents) or set(controls) != documents.keys():
        return ["DAT control numbers differ from archive"]
    if "Dedupe Group ID" not in header:
        return []
    group_idx = header.index("Dedupe Group ID")

    grouped_to_original: dict[str, str] = {}
    for original, copies in expected.items():
        grouped_to_original[original] = original
        for copy_id in copies:
            grouped_to_original[copy_id] = original

    differences: list[str] = []
    for line in lines[1:]:
        cells = [unquote_dat(part) for part in line.split(DAT_COL)]
        if max(control_idx, group_idx) >= len(cells):
            differences.append(f"DAT row too short: {line!r}")
            continue
        control = cells[control_idx]
        group_id = cells[group_idx]
        original = grouped_to_original.get(control)
        if original is None:
            if group_id:
                differences.append(f"DAT {control} should be blank, has {group_id!r}")
            continue
        if group_id != original:
            differences.append(f"DAT {control} group {group_id!r} != {original}")
    return differences


def term_pattern(term: str) -> re.Pattern[str]:
    stripped = term.strip('"')
    return re.compile(r"\b" + re.escape(stripped) + r"\b")


def validate_contract(answer, documents, texts):
    def require(condition, field):
        if not condition:
            raise ValueError(f"invalid Answer Key: {field}")

    require(type(answer["schemaVersion"]) is int and answer["schemaVersion"] == 1, "schemaVersion")
    require(type(answer["seed"]) is int and -(2**31) <= answer["seed"] < 2**31, "seed")
    require(answer["duplicateRule"] == "relativity-processing-2026", "duplicateRule")
    require(type(answer["documents"]) is int and answer["documents"] == len(documents) > 0, "documents")
    require(texts.keys() == documents.keys() and all(value.strip() for value in texts.values()), "Extracted Text")
    for field in ("duplicateGroups", "nearMisses", "searchTerms"):
        require(isinstance(answer[field], list), field)
    grouped = set()
    for group in answer["duplicateGroups"]:
        original = group["original"]
        require(original in documents and original not in grouped, "original")
        grouped.add(original)
        require(isinstance(group["copies"], list) and group["copies"], "copies")
        for copy in group["copies"]:
            member = copy["id"]
            require(member in documents and member not in grouped, "copy id")
            grouped.add(member)
            kind, raw = documents[member]
            require(copy["kind"] in {"ExactCopy", "TransportHeader", "BodySpacing"}, "copy kind")
            if kind == "pdf":
                require(copy["kind"] == "ExactCopy", "PDF copy kind")
            else:
                require((copy["kind"] == "TransportHeader") == raw.startswith(b"Received:"), "transport header")
    seen = set()
    for miss in answer["nearMisses"]:
        member, original = miss["id"], miss["resembles"]
        require(member not in seen and member != original, "near miss id")
        seen.add(member)
        require(documents[member][0] == documents[original][0], "near miss type")
        require(miss["difference"] in NEAR_MISS_COMPONENT, "difference")
    require(sorted(item["term"] for item in answer["searchTerms"]) == ['"amber lantern"', "heliotrope"], "terms")
    for item in answer["searchTerms"]:
        hits = item["documents"]
        require(isinstance(hits, list) and len(hits) == len(set(hits)), "term documents")


def compare_processing(path, answer, documents):
    groups = {}
    seen = set()
    hits = {term["term"].strip('"'): set(term["documents"]) for term in answer["searchTerms"]}
    with path.open(encoding="utf-8-sig", newline="") as stream:
        for row in csv.DictReader(stream):
            control = row["Control Number"]
            if control in seen or control not in documents:
                raise ValueError("duplicate or unexpected export control number")
            seen.add(control)
            if row["Group"]:
                groups.setdefault(row["Group"], set()).add(control)
            for term, expected in hits.items():
                if row[term] != str(int(control in expected)):
                    raise ValueError(f"processing search mismatch {control}: {term}")
    if seen != documents.keys():
        raise ValueError("incomplete processing export")
    expected_groups = {frozenset({original} | copies) for original, copies in answer_groups(answer).items()}
    if {frozenset(group) for group in groups.values()} != expected_groups:
        raise ValueError("processing duplicate groups differ")


def main(argv: list[str]) -> int:
    try:
        return verify(argv)
    except (OSError, ValueError, TypeError, KeyError, IndexError, AttributeError, zipfile.BadZipFile) as error:
        print(f"FAIL: {error}", file=sys.stderr)
        return 1


def verify(argv: list[str]) -> int:
    if len(argv) not in (3, 4):
        print("Usage: verify_answer_key.py ARCHIVE.zip ARCHIVE_answer_key.json [PROCESSING.csv]", file=sys.stderr)
        return 2

    archive_path = Path(argv[1])
    answer_path = Path(argv[2])
    if not archive_path.is_file() or not answer_path.is_file():
        print("Error: archive and Answer Key paths must exist.", file=sys.stderr)
        return 2

    answer = load_answer(answer_path)
    documents, texts = load_documents(archive_path)
    validate_contract(answer, documents, texts)
    if len(argv) == 4:
        compare_processing(Path(argv[3]), answer, documents)
    parser = BytesParser(policy=policy.default)
    rel_keys: dict[str, tuple] = {}
    mih_keys: dict[str, str | None] = {}
    for doc_id, (kind, raw) in documents.items():
        if kind == "pdf":
            rel_keys[doc_id] = ("pdf", hashlib.sha256(raw).hexdigest())
            mih_keys[doc_id] = None
            continue
        message = parser.parsebytes(raw)
        if not re.fullmatch(r"<doc\d{8}\." + str(answer["seed"]) + r"@mail\.example\.com>", str(message["Message-ID"])):
            raise ValueError(f"Message-ID/seed mismatch {doc_id}")
        rel_keys[doc_id] = ("eml",) + relativity_key(message)
        mih_keys[doc_id] = edrm_mih(message)

    expected = answer_groups(answer)
    found = clusters_from_keys(rel_keys)
    differences: list[str] = []

    claimed_members = set(expected)
    for original, copies in expected.items():
        claimed_members |= copies
        if original not in rel_keys:
            differences.append(f"missing original {original}")
            continue
        cluster = found[rel_keys[original]]
        wanted = {original} | copies
        extra = cluster - wanted
        missing = wanted - cluster
        if extra or missing:
            differences.append(
                f"group {original}: extra={sorted(extra)} missing={sorted(missing)}"
            )
        if documents.get(original, ("", b""))[0] == "eml":
            original_mih = mih_keys.get(original)
            for copy_id in copies:
                if mih_keys.get(copy_id) != original_mih:
                    differences.append(f"MIH mismatch {original} vs {copy_id}")

    for doc_id, (kind, raw) in documents.items():
        if kind != "pdf":
            continue
        pdf_words = extract_pdf_words(raw)
        text_entry = texts.get(doc_id)
        if text_entry is None:
            differences.append(f"missing Extracted Text for {doc_id}")
            continue
        txt_words = text_entry.decode("utf-8", errors="replace").split()
        if pdf_words != txt_words:
            differences.append(f"PDF/text word mismatch {doc_id}")

    for key, members in found.items():
        if len(members) < 2:
            continue
        unexpected = members - claimed_members
        if unexpected == members:
            differences.append(f"unexpected duplicate cluster {sorted(members)}")

    claimed_near_misses = set()
    for near_miss in answer.get("nearMisses", []):
        doc_id = near_miss["id"]
        resembles = near_miss["resembles"]
        difference = near_miss["difference"]
        claimed_near_misses.add(doc_id)
        if doc_id in claimed_members:
            differences.append(f"near miss {doc_id} is grouped as a duplicate")
            continue
        if resembles not in rel_keys or doc_id not in rel_keys:
            differences.append(f"near miss {doc_id} or original {resembles} missing from archive")
            continue
        orig_key = rel_keys[resembles]
        miss_key = rel_keys[doc_id]
        orig_parts = component_tuple(orig_key)
        miss_parts = component_tuple(miss_key)
        if orig_parts is None or miss_parts is None:
            if orig_key == miss_key:
                differences.append(f"near miss {doc_id} matches original {resembles}")
            continue
        expected_component = NEAR_MISS_COMPONENT.get(difference)
        if expected_component is None:
            differences.append(f"unknown near-miss difference {difference} for {doc_id}")
            continue
        for name in ("body", "header", "recipient", "attach"):
            same = orig_parts[name] == miss_parts[name]
            should_differ = name == expected_component
            if should_differ and same:
                differences.append(f"near miss {doc_id} {difference} left {name} unchanged")
            if not should_differ and not same:
                differences.append(f"near miss {doc_id} {difference} also changed {name}")

    # Distinct unclaimed originals must not differ in just one processing component.
    for omitted in range(1, 5):
        signatures = {}
        for control, key in rel_keys.items():
            if key[0] != "eml" or control in claimed_near_misses:
                continue
            signature = key[:omitted] + key[omitted + 1:]
            prior = signatures.setdefault(signature, control)
            if rel_keys[prior] != key:
                differences.append(f"unreported near miss: {prior} and {control}")

    for term_entry in answer.get("searchTerms", []):
        term = term_entry["term"]
        expected_hits = set(term_entry.get("documents", []))
        pattern = term_pattern(term)
        found_hits = {
            doc_id
            for doc_id in documents
            if pattern.search(extracted_text(doc_id, texts))
        }
        extra = found_hits - expected_hits
        missing = expected_hits - found_hits
        if extra or missing:
            differences.append(
                f"search term {term}: extra={sorted(extra)} missing={sorted(missing)}"
            )

    dat_path = archive_path.with_suffix(".dat")
    differences.extend(verify_dedupe_group_ids(dat_path, expected, documents))

    extra_copies = sum(len(copies) for copies in expected.values())
    if differences:
        for line in differences:
            print(line)
        print(f"FAIL: {len(differences)} difference(s); answer extra copies={extra_copies}")
        return 1

    print(
        f"PASS: {len(expected)} duplicate groups, {extra_copies} extra copies, "
        f"{len(answer.get('nearMisses', []))} near misses"
    )
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
