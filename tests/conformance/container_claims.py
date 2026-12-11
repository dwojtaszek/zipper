"""Check Document Families from actual ZIP members, MIME attachments and Office parts."""

import io
import shutil
import sys
import tempfile
import xml.etree.ElementTree as ET
import zipfile
from email import policy
from email.parser import BytesParser
from pathlib import Path

from suite_claims import dat, require

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'archive-tests'))
from reader_process import run_reader_command

LIMIT = 1048576


def members(data):
    with zipfile.ZipFile(io.BytesIO(data)) as archive:
        entries = archive.infolist()
        require(len(entries) <= 32 and sum(e.file_size for e in entries) <= LIMIT, 'ZIP exceeds budget')
        require(len({e.filename for e in entries}) == len(entries), 'duplicate ZIP member')
        require(all(e.compress_type in (0, 8) for e in entries), 'unexpected compression')
        parts = {}
        for entry in entries:
            with archive.open(entry) as stream:
                parts[entry.filename] = stream.read(entry.file_size + 1)
            require(len(parts[entry.filename]) == entry.file_size, 'short ZIP member')
        return parts


def decrypt(data, password):
    executable = shutil.which('7zz') or shutil.which('7z')
    require(executable, '7-Zip required for AES retry')
    with tempfile.TemporaryDirectory() as directory:
        archive = Path(directory) / 'member.zip'
        archive.write_bytes(data)
        return run_reader_command([executable, 'x', '-tzip', '-so', '-p' + password, str(archive)], 5, LIMIT)


def verify_container(key, seed, files, expected):
    require(set(files) == {'root.zip', 'family.dat', 'passwords.txt'}, 'unexpected container artifacts')
    bank = files['passwords.txt'].decode('utf-8').splitlines()
    slots = [((seed & 0xffffffff) + i) % 5 for i in range(5)]
    partial = key == 'containers-password-bank-partial'
    mixed = key == 'containers-depth6-mixed-office'
    corrupt = key == 'containers-corrupt-sibling-isolation'
    passwords = [f'Fixture-Bank-{s}' for s in slots]
    wanted = passwords[:3] + [passwords[3].lower()] if partial else (
        ['fixture-office'] if mixed else ['Fixture-Bank-0'] if corrupt else [])
    require(sorted(bank) == sorted(wanted), 'unexpected Password Bank')
    rows, outcomes = [], {}

    def visit(name, data, path, parent):
        doc = f'DOC{len(rows) + 1:04d}'
        rows.append(dict(DOCID=doc, PARENTDOCID=parent, PATH=path))
        children = {}
        if name in ('root.zip', 'inner.zip'):
            children = members(data)
            names = (['note.txt'] if name == 'inner.zip' else [f'bank-{s}.zip' for s in slots] if partial
                     else ['broken.zip', 'message.eml'] if corrupt else ['message.eml'])
            require(list(children) == names, 'unexpected ZIP family paths')
        elif name == 'broken.zip':
            require(not zipfile.is_zipfile(io.BytesIO(data)) and data.startswith(b'PK\x03\x04')
                    and data[8:10] == b'\x63\x00', 'expected truncated AES ZIP')
            result = decrypt(data, bank[0])
            # Its member survives but the central directory was truncated: 7-Zip can
            # recover the plaintext yet must report an unsuccessful archive read.
            require(result.returncode != 0 and result.stdout == b'Synthetic container document 0\n',
                    'expected a structural failure with the supplied password')
            outcomes[path] = 'corrupt'
        elif name.endswith('.zip'):
            office = name == 'office.zip'
            canonical = 'fixture-office' if office else 'Fixture-Bank-' + name[5]
            child = 'inner.eml' if office else 'note.txt'
            with zipfile.ZipFile(io.BytesIO(data)) as archive:
                require(archive.namelist() == [child], 'wrong encrypted member')
                entry = archive.getinfo(child)
                require(entry.flag_bits & 1 and entry.compress_type == 99 and entry.file_size <= LIMIT
                        and b'\x01\x99\x07\x00\x02\x00AE\x03' in entry.extra, 'expected AE-2 AES-256')
            # A known-good control distinguishes a missing password from damaged ciphertext.
            control = decrypt(data, canonical)
            require(control.returncode == 0 and len(control.stdout) == entry.file_size, 'encrypted control failed')
            if not office:
                require(control.stdout == f'Synthetic container document {name[5]}\n'.encode(), 'wrong bank member')
            for candidate in bank:
                result = decrypt(data, candidate)
                require((result.returncode == 0) == (candidate == canonical), 'unexpected AES retry outcome')
                if result.returncode == 0:
                    require(result.stdout == control.stdout, 'inconsistent AES retry')
                    children[child] = result.stdout
            outcomes[path] = ('resolved' if children else 'wrong-case' if canonical.lower() in bank else 'omitted')
        elif name.endswith('.eml'):
            message = BytesParser(policy=policy.default).parsebytes(data)
            attachments = list(message.iter_attachments())
            child = ('document.docx' if name == 'inner.eml' else 'office.zip' if mixed
                     else 'note.txt' if corrupt else 'inner.zip')
            require(len(attachments) == 1 and attachments[0].get_filename() == child, 'wrong MIME attachment')
            children[child] = attachments[0].get_payload(decode=True)
        elif name == 'document.docx':
            parts = members(data)
            require(ET.fromstring(parts['word/document.xml']).tag.endswith('}document'), 'invalid Word document')
            rels = ET.fromstring(parts['word/_rels/document.xml.rels'])
            require(any(r.get('Target') == 'embeddings/sheet.xlsx' and r.get('Type', '').endswith('/package')
                        and r.get('TargetMode', 'Internal') == 'Internal' for r in rels), 'missing package relationship')
            child = 'word/embeddings/sheet.xlsx'
            children[child] = parts[child]
        elif name.endswith('.xlsx'):
            parts = members(data)
            require(ET.fromstring(parts['xl/workbook.xml']).tag.endswith('}workbook') and
                    ET.fromstring(parts['xl/worksheets/sheet1.xml']).tag.endswith('}worksheet'), 'invalid workbook')
        elif not partial:
            require(name == 'note.txt' and data == f'Synthetic note {seed}\n'.encode(), 'wrong readable note')
        for child, payload in children.items():
            visit(child, payload, path + '!/' + child, doc)

    visit('root.zip', files['root.zip'], 'root.zip', '')
    for row in rows:
        row.update(BEGATTACH=rows[0]['DOCID'], ENDATTACH=rows[-1]['DOCID'])
    require(dat(files['family.dat']) == rows, 'wrong DAT family paths or links')
    require(expected == dict(maxDepth=max(row['PATH'].count('!/') + 1 for row in rows),
                             postRetryDocumentCount=len(rows), exceptions=outcomes), 'false family or exception claim')
