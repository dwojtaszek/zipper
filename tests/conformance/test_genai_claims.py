"""Small independent GenAI families and single-defect controls."""

import unittest

from genai_claims import verify_genai


ITEM = 'IPM.SkypeTeams.Message.Copilot.BizChat'
COLUMNS = 'DOCID BEGATTACH ENDATTACH PARENTDOCID AI_ITEM_CLASS AI_PROMPT_ID AI_CITED_DOCIDS AI_APP_NAME PATH'.split()


def dat(rows):
    return ('\ufeff' + ''.join('þ' + 'þ\x14þ'.join(row) + 'þ\r\n' for row in [COLUMNS, *rows])).encode()


def family(count=1):
    files = {'GROUNDING/policy.txt': b'policy'}
    rows = [['GND1', 'GND1', 'GND1', '', '', '', '', '', 'GROUNDING/policy.txt']]
    for i in range(1, count + 1):
        path = f'interaction_{i:02d}.eml'
        rows.append([f'AI{i}', 'AI1', f'AI{count}', '' if i == 1 else 'AI1',
                     ITEM, f'P{i}', 'GND1', 'Microsoft 365 Copilot', path])
        files[path] = (
            f'X-AI-Item-Class: {ITEM}\r\nX-AI-Prompt-Id: P{i}\r\n'
            'X-AI-Cited-DocIds: GND1\r\nX-AI-App-Name: Microsoft 365 Copilot\r\n'
            'From: a@example.invalid\r\nTo: b@example.invalid\r\nSubject: AI\r\n\r\nBody\r\n'
        ).encode()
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
