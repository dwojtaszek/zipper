"""Small independent GenAI families and single-defect controls."""

import io
import json
import unittest
import zipfile
from email.mime.application import MIMEApplication
from email.mime.multipart import MIMEMultipart
from email.mime.text import MIMEText

from genai_claims import verify_genai


ITEM = 'IPM.SkypeTeams.Message.Copilot.BizChat'
COLUMNS = 'DOCID BEGATTACH ENDATTACH PARENTDOCID AI_ITEM_CLASS AI_PROMPT_ID AI_CITED_DOCIDS AI_APP_NAME PATH'.split()


def dat(rows):
    return ('\ufeff' + ''.join('þ' + 'þ\x14þ'.join(row) + 'þ\r\n' for row in [COLUMNS, *rows])).encode()


def zip_payload(prompt='P1', item=ITEM, app='Microsoft 365 Copilot', cited='GND1', raw=None):
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, 'w') as archive:
        archive.writestr('interaction.json', raw if raw is not None else json.dumps({
            'promptId': prompt, 'itemClass': item, 'appName': app, 'citedDocIds': [cited],
        }))
    return buf.getvalue()


def eml_with_zip(prompt, zip_bytes, item=ITEM, cited='GND1', app='Microsoft 365 Copilot', extra_zip=False):
    msg = MIMEMultipart()
    msg['X-AI-Item-Class'] = item
    msg['X-AI-Prompt-Id'] = prompt
    msg['X-AI-Cited-DocIds'] = cited
    msg['X-AI-App-Name'] = app
    msg['From'] = 'a@example.invalid'
    msg['To'] = 'b@example.invalid'
    msg['Subject'] = 'AI'
    msg.attach(MIMEText('Body\r\n'))
    attachment = MIMEApplication(zip_bytes, Name='interaction.zip')
    attachment['Content-Disposition'] = 'attachment; filename="interaction.zip"'
    msg.attach(attachment)
    if extra_zip:
        duplicate = MIMEApplication(zip_bytes, Name='interaction.zip')
        duplicate['Content-Disposition'] = 'attachment; filename="interaction.zip"'
        msg.attach(duplicate)
    return msg.as_bytes()


def family(count=1):
    files = {'GROUNDING/policy.txt': b'policy'}
    rows = [['GND1', 'GND1', 'GND1', '', '', '', '', '', 'GROUNDING/policy.txt']]
    for i in range(1, count + 1):
        path = f'interaction_{i:02d}.eml'
        prompt = f'P{i}'
        rows.append([f'AI{i}', 'AI1', f'AI{count}', '' if i == 1 else 'AI1',
                     ITEM, prompt, 'GND1', 'Microsoft 365 Copilot', path])
        files[path] = eml_with_zip(prompt, zip_payload(prompt))
    return rows, files


def check(rows, files, cited='GND1', spilled=0):
    verify_genai('genai-privilege-spillage-purge-10-cap' if spilled else 'genai-copilot-citation-family',
                 42, {**files, 'family.dat': dat(rows)}, {
                     'itemClass': ITEM, 'citedDocIds': [cited],
                     'spilledCount': spilled, 'exceedsPurgeCap': bool(spilled),
                 })


class GenAiClaimsTests(unittest.TestCase):
    def test_copilot_citation_passes(self):
        check(*family())

    def test_spillage_over_10_passes(self):
        check(*family(12), spilled=12)

    def test_missing_row(self):
        rows, files = family()
        with self.assertRaisesRegex(ValueError, 'missing DAT row'):
            check(rows[:1], files)

    def test_duplicate_row(self):
        rows, files = family()
        with self.assertRaisesRegex(ValueError, 'duplicate PATH'):
            check(rows + [rows[-1]], files)

    def test_orphan_path(self):
        rows, files = family(2)
        del files['interaction_02.eml']
        with self.assertRaisesRegex(ValueError, 'missing artifact'):
            check(rows, files)

    def test_wrong_grounding_type(self):
        rows, files = family()
        rows[1][6] = 'AI1'
        files['interaction_01.eml'] = files['interaction_01.eml'].replace(b'GND1', b'AI1')
        with self.assertRaisesRegex(ValueError, 'not a grounding'):
            check(rows, files, cited='AI1')

    def test_consistent_but_wrong_class(self):
        rows, files = family(12)
        rows[2][4] = 'IPM.Wrong'
        files['interaction_02.eml'] = files['interaction_02.eml'].replace(ITEM.encode(), b'IPM.Wrong')
        with self.assertRaisesRegex(ValueError, 'X-AI-Item-Class mismatch'):
            check(rows, files, spilled=12)

    def test_bad_second_record(self):
        for column, value, reason in [
            ('DOCID', 'AI1', 'duplicate DOCID'), ('PARENTDOCID', 'GND1', 'parent'),
            ('PARENTDOCID', '', 'parent'), ('AI_PROMPT_ID', 'P1', 'AI_PROMPT_ID'),
            ('AI_APP_NAME', '', 'AI_APP_NAME'), ('AI_ITEM_CLASS', 'wrong', 'AI_ITEM_CLASS'),
            ('AI_CITED_DOCIDS', 'AI1', 'AI_CITED_DOCIDS'), ('PATH', '', 'PATH'),
        ]:
            with self.subTest(column=column, value=value):
                rows, files = family(2)
                rows[2][COLUMNS.index(column)] = value
                with self.assertRaisesRegex(ValueError, reason):
                    check(rows, files)

    def test_missing_interaction_zip(self):
        rows, files = family()
        files['interaction_01.eml'] = (
            f'X-AI-Item-Class: {ITEM}\r\nX-AI-Prompt-Id: P1\r\n'
            'X-AI-Cited-DocIds: GND1\r\nX-AI-App-Name: Microsoft 365 Copilot\r\n'
            'From: a@example.invalid\r\nTo: b@example.invalid\r\nSubject: AI\r\n\r\nBody\r\n'
        ).encode()
        with self.assertRaisesRegex(ValueError, 'interaction.zip count'):
            check(rows, files)

    def test_duplicate_interaction_zip(self):
        rows, files = family()
        files['interaction_01.eml'] = eml_with_zip('P1', zip_payload('P1'), extra_zip=True)
        with self.assertRaisesRegex(ValueError, 'interaction.zip count'):
            check(rows, files)

    def test_malformed_interaction_json(self):
        rows, files = family()
        files['interaction_01.eml'] = eml_with_zip('P1', zip_payload(raw='{'))
        with self.assertRaisesRegex(ValueError, 'malformed interaction.json'):
            check(rows, files)

    def test_payload_disagrees_with_headers(self):
        rows, files = family()
        files['interaction_01.eml'] = eml_with_zip('P1', zip_payload(prompt='OTHER'))
        with self.assertRaisesRegex(ValueError, 'promptId mismatch'):
            check(rows, files)
