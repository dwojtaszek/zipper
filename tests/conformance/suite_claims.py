"""Interpret bounded fixture artifacts independently of the generator."""

import csv
import io
import unicodedata
import xml.etree.ElementTree as ET
import zipfile
from email import policy
from email.parser import BytesParser
from email.utils import parsedate_to_datetime


def require(value, message):
    if not value:
        raise ValueError(message)


def dat(data):
    reader = csv.DictReader(io.StringIO(data.decode('utf-8-sig')), delimiter='\x14', quotechar='þ', strict=True)
    require(bool(reader.fieldnames) and all(name != '' for name in reader.fieldnames), 'empty or malformed DAT header')
    rows = list(reader)
    for row in rows:
        require(None not in row and all(value is not None for value in row.values()), 'ragged DAT row')
    return rows


def verify_claim(key, seed, files):
    doc = f'DOC{seed & 0xffffffff:08X}'
    if key == 'paradox-timestamp-triad':
        with zipfile.ZipFile(io.BytesIO(files['native.zip'])) as archive:
            entries = archive.infolist()
            require(len(entries) == 1 and entries[0].filename == 'message.eml' and entries[0].file_size < 8192, 'invalid native inventory')
            require(entries[0].date_time == (2024, 1, 1, 12, 0, 0), 'wrong native timestamp')
            with archive.open(entries[0]) as stream:
                message = BytesParser(policy=policy.default).parsebytes(stream.read(8192))
        require(message['Subject'] == doc and message['Date'].datetime.isoformat() == '2024-01-02T12:00:00+00:00', 'wrong email identity/date')
        received = parsedate_to_datetime(message['Received'].rsplit(';', 1)[1].strip())
        require(received.isoformat() == '2024-01-03T12:00:00+00:00', 'wrong receipt timestamp')
        require(dat(files['delivery.dat']) == [{'Control Number': doc, 'Date Sent': '2024-01-04T12:00:00Z'}], 'wrong DAT timestamp')
    elif key == 'paradox-dst-excel-1900':
        rows = dat(files['calendar.dat'])
        require([r['Control Number'] for r in rows] == [f'{doc}-{i}' for i in range(1, 5)], 'wrong calendar identities')
        require([(r['Local Time'], r['Time Zone'], r['UTC Offset'], r['Excel Serial']) for r in rows] == [
            ('2024-03-10 02:30:00', 'America/New_York', '', ''),
            ('2024-11-03 01:30:00', 'America/New_York', '-04:00', ''),
            ('2024-11-03 01:30:00', 'America/New_York', '-05:00', ''),
            ('1900-02-29', '', '', '60')], 'calendar boundary mismatch')
    elif key == 'paradox-opt-ansi-lossy':
        label = 'Café-東京-שלום'
        require(dat(files['delivery.dat']) == [{'Control Number': doc, 'Volume': label}], 'missing Unicode source')
        require(files['delivery.opt'] == f'{doc},{label},images/page.tif,Y,,,1\r\n'.encode('cp1252', 'replace'), 'wrong ANSI projection')
    elif key == 'paradox-unicode-bidi':
        rows = dat(files['metadata.dat'])
        require([r['Control Number'] for r in rows] == [f'{doc}-{i}' for i in range(1, 4)], 'wrong Unicode identities')
        a, b, c = [r['Subject'] for r in rows]
        require(a == 'Café' and b == unicodedata.normalize('NFD', a) and c == 'Invoice \u202e123\u202c', 'incorrect Unicode probe')
    else:
        verify_pair(key, seed, files)


def verify_pair(key, seed, files):
    for side in ('pair_a', 'pair_b'):
        alternate = side == 'pair_b'
        delivery = {p[len(side)+1:]: data for p, data in files.items() if p.startswith(side + '/')}
        if key == 'metamorphic-compression':
            require(set(delivery) == {'delivery.zip'}, 'expected one ZIP')
            with zipfile.ZipFile(io.BytesIO(delivery['delivery.zip'])) as z:
                entries = z.infolist()
                require(len(entries) == 3 and len({e.filename for e in entries}) == 3, 'ZIP inventory mismatch')
                method = zipfile.ZIP_DEFLATED if alternate else zipfile.ZIP_STORED
                require(all(e.compress_type == method and e.file_size < 8192 for e in entries), 'ZIP method/size mismatch')
                delivery = {e.filename: z.read(e) for e in entries}
        if alternate and key == 'metamorphic-format':
            xml = delivery.pop('delivery.xml')
            require(b'<!' not in xml, 'unexpected XML declaration')
            docs = ET.fromstring(xml).findall('./Batch/Document')
            rows = [(d.attrib['DocID'], d.find("./Tags/Tag[@TagName='BatesNumber']").attrib['TagValue'],
                     d.find('./Files/File/ExternalFile').attrib['FilePath']) for d in docs]
        else:
            data = delivery.pop('delivery.dat')
            require(data.startswith(b'\xef\xbb\xbf') != (alternate and key == 'metamorphic-bom'), 'incorrect BOM')
            lf_only = alternate and key == 'metamorphic-eol'
            require(data.count(b'\n') == 3 and data.count(b'\r\n') == (0 if lf_only else 3), 'incorrect EOL')
            rows = [(r['Control Number'], r['Bates Number'], r['Native Path']) for r in dat(data)]
        require(len(rows) == 2, 'expected two documents')
        for i, (control, bates, path) in enumerate(rows, 1):
            require(control == f'DOC{seed & 0xffffffff:08X}-{i}' and bates == f'BATES{i:08d}', 'identity mismatch')
            vol = 2 if i == 2 and alternate and key == 'metamorphic-volumes' else 1
            expected_path = f'NATIVES/VOL{vol:03d}/{bates}.txt'
            if alternate and key == 'metamorphic-source-paths':
                expected_path = f'ORIGINALS/mail/note-{i}.txt'
            require(path == expected_path and delivery.pop(path) == f'Document {control}\n'.encode(), 'native mismatch')
        require(not delivery, 'unexpected delivery artifact')
