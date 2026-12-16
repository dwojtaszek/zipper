"""Unit tests for Purview cloud-pointer conformance claim verification."""

import hashlib
import unittest

from cloud_claims import verify_cloud


def _eml(html=None, plain='hello'):
    if html is None:
        raw = f'From: a@example.invalid\r\nTo: b@example.invalid\r\nSubject: T\r\nContent-Type: text/plain\r\n\r\n{plain}\r\n'
    else:
        raw = (
            'From: a@example.invalid\r\nTo: b@example.invalid\r\nSubject: T\r\n'
            'MIME-Version: 1.0\r\nContent-Type: multipart/alternative; boundary="b1"\r\n\r\n'
            f'--b1\r\nContent-Type: text/plain\r\n\r\n{plain}\r\n'
            f'--b1\r\nContent-Type: text/html\r\n\r\n{html}\r\n--b1--\r\n'
        )
    return raw.encode('utf-8')


class CloudClaimsTests(unittest.TestCase):
    def _dat(self, custodian='bob@example.invalid', owner='alice@example.invalid', children=None, root_custodian=None, root_owner=None):
        header = '\xfeDOCID\xfe\x14\xfeBEGATTACH\xfe\x14\xfeENDATTACH\xfe\x14\xfePARENTDOCID\xfe\x14\xfeCUSTODIAN\xfe\x14\xfeSTORAGE_OWNER\xfe\x14\xfePATH\xfe'
        kids = list(children or [])
        end = f'CLD0001-{len(kids):02d}' if kids else 'CLD0001'
        root_c = custodian if root_custodian is None else root_custodian
        root_o = owner if root_owner is None else root_owner
        rows = [f'\xfeCLD0001\xfe\x14\xfeCLD0001\xfe\x14\xfe{end}\xfe\x14\xfe\xfe\x14\xfe{root_c}\xfe\x14\xfe{root_o}\xfe\x14\xfemessage.eml\xfe']
        for i, path in enumerate(kids, start=1):
            child_id = f'CLD0001-{i:02d}'
            rows.append(f'\xfe{child_id}\xfe\x14\xfeCLD0001\xfe\x14\xfe{end}\xfe\x14\xfeCLD0001\xfe\x14\xfe{custodian}\xfe\x14\xfe{owner}\xfe\x14\xfe{path}\xfe')
        return (header + '\r\n' + '\r\n'.join(rows) + '\r\n').encode('utf-8-sig')

    def test_plaintext_dropped(self):
        files = {'message.eml': _eml(None, 'https://contoso.sharepoint.com/a'), 'family.dat': self._dat()}
        verify_cloud('cloud-plaintext-dropped', 42, files, {
            'extractedLinks': 0, 'droppedLinks': 1, 'reason': 'plaintext',
            'v1Sha256': '', 'v2Sha256': '', 'messageCustodian': 'bob@example.invalid', 'storageOwner': 'alice@example.invalid',
        })

    def test_v1_v2_drift(self):
        v1, v2 = b'v1', b'v2'
        files = {
            'message.eml': _eml('<a href="https://contoso.sharepoint.com/a">a</a>'),
            'family.dat': self._dat(children=['CLOUD_OBJECTS/doc_v1.txt', 'CLOUD_OBJECTS/doc_v2.txt']),
            'CLOUD_OBJECTS/doc_v1.txt': v1,
            'CLOUD_OBJECTS/doc_v2.txt': v2,
        }
        verify_cloud('cloud-valid-html-v1-v2-drift', 42, files, {
            'extractedLinks': 1, 'droppedLinks': 0, 'reason': 'v1-v2-drift',
            'v1Sha256': hashlib.sha256(v1).hexdigest(), 'v2Sha256': hashlib.sha256(v2).hexdigest(),
            'messageCustodian': 'bob@example.invalid', 'storageOwner': 'alice@example.invalid',
        })

    def test_url_length_cliff_and_quoted_reply(self):
        ok_url = 'https://c.co/' + 'a' * (2048 - 13)
        bad_url = 'https://c.co/' + 'b' * (2049 - 13)
        html = f'<a href="{ok_url}">ok</a><a href="{bad_url}">bad</a><blockquote><a href="https://c.co/q">q</a></blockquote>'
        files = {'message.eml': _eml(html), 'family.dat': self._dat(children=['CLOUD_OBJECTS/doc_v1.txt']), 'CLOUD_OBJECTS/doc_v1.txt': b'x'}
        verify_cloud('cloud-url-2048-vs-2049', 42, files, {
            'extractedLinks': 1, 'droppedLinks': 2, 'reason': 'url-length-2048',
            'v1Sha256': '', 'v2Sha256': '', 'messageCustodian': 'bob@example.invalid', 'storageOwner': 'alice@example.invalid',
        })


    def test_swapped_custodian_and_storage_owner_fails(self):
        files = {'message.eml': _eml(None, 'https://contoso.sharepoint.com/a'), 'family.dat': self._dat('bob@example.invalid', 'alice@example.invalid')}
        with self.assertRaisesRegex(ValueError, 'messageCustodian mismatch'):
            verify_cloud('cloud-plaintext-dropped', 42, files, {
                'extractedLinks': 0, 'droppedLinks': 1, 'reason': 'plaintext',
                'v1Sha256': '', 'v2Sha256': '', 'messageCustodian': 'alice@example.invalid', 'storageOwner': 'bob@example.invalid',
            })

    def test_ragged_family_dat_row_fails(self):
        header = '\xfeDOCID\xfe\x14\xfeBEGATTACH\xfe\x14\xfeENDATTACH\xfe\x14\xfePARENTDOCID\xfe\x14\xfeCUSTODIAN\xfe\x14\xfeSTORAGE_OWNER\xfe\x14\xfePATH\xfe'
        extra_col_row = '\xfeCLD0001\xfe\x14\xfeCLD0001\xfe\x14\xfeCLD0001\xfe\x14\xfe\xfe\x14\xfebob@example.invalid\xfe\x14\xfealice@example.invalid\xfe\x14\xfemessage.eml\xfe\x14\xfeEXTRA\xfe'
        files = {
            'message.eml': _eml(None, 'https://contoso.sharepoint.com/a'),
            'family.dat': f'{header}\r\n{extra_col_row}\r\n'.encode('utf-8-sig'),
        }
        with self.assertRaisesRegex(ValueError, 'ragged DAT row'):
            verify_cloud('cloud-plaintext-dropped', 42, files, {
                'extractedLinks': 0, 'droppedLinks': 1, 'reason': 'plaintext',
                'v1Sha256': '', 'v2Sha256': '', 'messageCustodian': 'bob@example.invalid', 'storageOwner': 'alice@example.invalid',
            })

    def test_root_only_role_swap_with_healthy_child_fails(self):
        files = {
            'message.eml': _eml('<a href="https://contoso.sharepoint.com/a">a</a>'),
            'family.dat': self._dat(
                children=['CLOUD_OBJECTS/doc_v1.txt'],
                root_custodian='alice@example.invalid',
                root_owner='bob@example.invalid',
            ),
            'CLOUD_OBJECTS/doc_v1.txt': b'x',
        }
        with self.assertRaisesRegex(ValueError, 'messageCustodian mismatch'):
            verify_cloud('cloud-three-party-custodian', 42, files, {
                'extractedLinks': 1, 'droppedLinks': 0, 'reason': 'three-party',
                'v1Sha256': '', 'v2Sha256': '', 'messageCustodian': 'bob@example.invalid', 'storageOwner': 'alice@example.invalid',
            })

    def test_empty_child_identity_fails(self):
        header = '\xfeDOCID\xfe\x14\xfeBEGATTACH\xfe\x14\xfeENDATTACH\xfe\x14\xfePARENTDOCID\xfe\x14\xfeCUSTODIAN\xfe\x14\xfeSTORAGE_OWNER\xfe\x14\xfePATH\xfe'
        rows = [
            '\xfeCLD0001\xfe\x14\xfeCLD0001\xfe\x14\xfeCLD0001-01\xfe\x14\xfe\xfe\x14\xfebob@example.invalid\xfe\x14\xfealice@example.invalid\xfe\x14\xfemessage.eml\xfe',
            '\xfe\xfe\x14\xfeCLD0001\xfe\x14\xfeCLD0001-01\xfe\x14\xfeCLD0001\xfe\x14\xfebob@example.invalid\xfe\x14\xfealice@example.invalid\xfe\x14\xfeCLOUD_OBJECTS/doc_v1.txt\xfe',
        ]
        files = {
            'message.eml': _eml('<a href="https://contoso.sharepoint.com/a">a</a>'),
            'family.dat': (header + '\r\n' + '\r\n'.join(rows) + '\r\n').encode('utf-8-sig'),
            'CLOUD_OBJECTS/doc_v1.txt': b'x',
        }
        with self.assertRaisesRegex(ValueError, 'missing cloud identity'):
            verify_cloud('cloud-three-party-custodian', 42, files, {
                'extractedLinks': 1, 'droppedLinks': 0, 'reason': 'three-party',
                'v1Sha256': '', 'v2Sha256': '', 'messageCustodian': 'bob@example.invalid', 'storageOwner': 'alice@example.invalid',
            })

    def test_detached_child_parent_fails(self):
        header = '\xfeDOCID\xfe\x14\xfeBEGATTACH\xfe\x14\xfeENDATTACH\xfe\x14\xfePARENTDOCID\xfe\x14\xfeCUSTODIAN\xfe\x14\xfeSTORAGE_OWNER\xfe\x14\xfePATH\xfe'
        rows = [
            '\xfeCLD0001\xfe\x14\xfeCLD0001\xfe\x14\xfeCLD0001-01\xfe\x14\xfe\xfe\x14\xfebob@example.invalid\xfe\x14\xfealice@example.invalid\xfe\x14\xfemessage.eml\xfe',
            '\xfeCLD0001-01\xfe\x14\xfeCLD0001\xfe\x14\xfeCLD0001-01\xfe\x14\xfemissing-parent\xfe\x14\xfebob@example.invalid\xfe\x14\xfealice@example.invalid\xfe\x14\xfeCLOUD_OBJECTS/doc_v1.txt\xfe',
        ]
        files = {
            'message.eml': _eml('<a href="https://contoso.sharepoint.com/a">a</a>'),
            'family.dat': (header + '\r\n' + '\r\n'.join(rows) + '\r\n').encode('utf-8-sig'),
            'CLOUD_OBJECTS/doc_v1.txt': b'x',
        }
        with self.assertRaisesRegex(ValueError, 'PARENTDOCID mismatch'):
            verify_cloud('cloud-three-party-custodian', 42, files, {
                'extractedLinks': 1, 'droppedLinks': 0, 'reason': 'three-party',
                'v1Sha256': '', 'v2Sha256': '', 'messageCustodian': 'bob@example.invalid', 'storageOwner': 'alice@example.invalid',
            })


if __name__ == '__main__':
    unittest.main()
