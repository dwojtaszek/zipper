#!/usr/bin/env python3
"""Independent Relativity + EDRM checker for Zipper Answer Key archives.

Usage:
    python3 tests/verify_answer_key.py ARCHIVE.zip ARCHIVE_answer_key.json
"""

from __future__ import annotations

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
                    texts[f"DOC{match.group(1)}"] = archive.read(info)
                continue
            parsed = document_id(name)
            if parsed is None:
                continue
            doc_id, kind = parsed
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


def main(argv: list[str]) -> int:
    if len(argv) != 3:
        print("Usage: verify_answer_key.py ARCHIVE.zip ARCHIVE_answer_key.json", file=sys.stderr)
        return 2

    archive_path = Path(argv[1])
    answer_path = Path(argv[2])
    if not archive_path.is_file() or not answer_path.is_file():
        print("Error: archive and Answer Key paths must exist.", file=sys.stderr)
        return 2

    answer = load_answer(answer_path)
    documents, texts = load_documents(archive_path)
    parser = BytesParser(policy=policy.default)
    rel_keys: dict[str, tuple] = {}
    mih_keys: dict[str, str | None] = {}
    for doc_id, (kind, raw) in documents.items():
        if kind == "pdf":
            rel_keys[doc_id] = ("pdf", hashlib.sha256(raw).hexdigest())
            mih_keys[doc_id] = None
            continue
        message = parser.parsebytes(raw)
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

    extra_copies = sum(len(copies) for copies in expected.values())
    if differences:
        for line in differences:
            print(line)
        print(f"FAIL: {len(differences)} difference(s); answer extra copies={extra_copies}")
        return 1

    print(f"PASS: {len(expected)} duplicate groups, {extra_copies} extra copies")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
