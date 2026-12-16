"""Unit tests for RSMF 2.0 conformance claim verification."""

import io
import json
import unittest
import zipfile

from rsmf_claims import verify_rsmf


def _make_rsmf(manifest, extra_entries=None, event_count=None):
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, 'w', compression=zipfile.ZIP_STORED) as archive:
        archive.writestr('rsmf_manifest.json', json.dumps(manifest).encode('utf-8'))
        for name, data in (extra_entries or {}).items():
            archive.writestr(name, data)
    import base64
    b64 = base64.b64encode(buf.getvalue()).decode('ascii')
    count = len(manifest['events']) if event_count is None else event_count
    eml = (
        f'X-RSMF-Version: 2.0.0\r\n'
        f'X-RSMF-EventCount: {count}\r\n'
        f'X-RSMF-BeginDate: 2024-01-01T09:00:00Z\r\n'
        f'X-RSMF-EndDate: 2024-01-01T10:30:00Z\r\n'
        f'X-RSMF-Generator: Test\r\n'
        f'From: a@example.invalid\r\n'
        f'To: b@example.invalid\r\n'
        f'Subject: Test\r\n'
        f'MIME-Version: 1.0\r\n'
        f'Content-Type: multipart/mixed; boundary="b1"\r\n\r\n'
        f'--b1\r\nContent-Type: text/plain\r\n\r\nBody\r\n'
        f'--b1\r\nContent-Type: application/zip; name="rsmf.zip"\r\n'
        f'Content-Disposition: attachment; filename="rsmf.zip"\r\n'
        f'Content-Transfer-Encoding: base64\r\n\r\n{b64}\r\n--b1--\r\n'
    )
    return {'message.rsmf': eml.encode('utf-8'), 'family.dat': _family_dat([
        ['RSMF0001', 'RSMF0001', 'RSMF0001', '', 'message.rsmf'],
    ])}


def _family_dat(rows):
    header = '\xfeDOCID\xfe\x14\xfeBEGATTACH\xfe\x14\xfeENDATTACH\xfe\x14\xfePARENTDOCID\xfe\x14\xfePATH\xfe'
    encoded = [header]
    for row in rows:
        encoded.append('\xfe' + '\xfe\x14\xfe'.join(row) + '\xfe')
    return ('\r\n'.join(encoded) + '\r\n').encode('utf-8-sig')


class RsmfClaimsTests(unittest.TestCase):
    def _base_manifest(self, events):
        return {
            'version': '2.0.0',
            'participants': [{'id': 'P1', 'display': 'Alice'}],
            'conversations': [{'id': 'C1', 'display': 'Chat'}],
            'events': events,
        }

    def test_valid_manifest_passes(self):
        manifest = self._base_manifest([{'id': 'E1', 'participant': 'P1', 'timestamp': '2024-01-01T09:15:00Z', 'edits': [{'participant': 'P1', 'timestamp': '2024-01-01T09:10:00Z'}, {'participant': 'P1', 'timestamp': '2024-01-01T09:05:00Z'}]}])
        verify_rsmf('rsmf-valid-slack', 42, _make_rsmf(manifest), {'valid': True, 'eventCount': 1, 'defect': 'none'})

    def test_dangling_attachment_detected(self):
        manifest = self._base_manifest([{'id': 'E1', 'participant': 'P1', 'timestamp': '2024-01-01T09:15:00Z', 'attachments': [{'id': 'missing.bin'}]}])
        verify_rsmf('rsmf-dangling-attachment', 42, _make_rsmf(manifest), {'valid': False, 'eventCount': 1, 'defect': 'dangling-attachment'})

    def test_orphan_zip_entry_detected(self):
        manifest = self._base_manifest([{'id': 'E1', 'participant': 'P1', 'timestamp': '2024-01-01T09:15:00Z'}])
        files = _make_rsmf(manifest, {'orphan.bin': b'x'})
        files['family.dat'] = _family_dat([
            ['RSMF0001', 'RSMF0001', 'RSMF0001-01', '', 'message.rsmf'],
            ['RSMF0001-01', 'RSMF0001', 'RSMF0001-01', 'RSMF0001', 'message.rsmf!/rsmf.zip!/orphan.bin'],
        ])
        verify_rsmf('rsmf-orphan-zip-entry', 42, files, {'valid': False, 'eventCount': 1, 'defect': 'orphan-zip-entry'})

    def test_unsorted_edits_detected(self):
        manifest = self._base_manifest([{'id': 'E1', 'participant': 'P1', 'timestamp': '2024-01-01T09:15:00Z', 'edits': [{'timestamp': '2024-01-01T09:05:00Z'}, {'timestamp': '2024-01-01T09:10:00Z'}]}])
        verify_rsmf('rsmf-unsorted-edits', 42, _make_rsmf(manifest), {'valid': False, 'eventCount': 1, 'defect': 'unsorted-edits'})

    def test_missing_participant_detected(self):
        manifest = self._base_manifest([{'id': 'E1', 'participant': 'P999', 'timestamp': '2024-01-01T09:15:00Z'}])
        verify_rsmf('rsmf-missing-participant', 42, _make_rsmf(manifest), {'valid': False, 'eventCount': 1, 'defect': 'missing-participant'})

    def test_valid_case_with_defect_fails(self):
        manifest = self._base_manifest([{'id': 'E1', 'participant': 'P999', 'timestamp': '2024-01-01T09:15:00Z'}])
        files = _make_rsmf(manifest)
        with self.assertRaisesRegex(ValueError, 'unexpected defects'):
            verify_rsmf('rsmf-valid-slack', 42, files, {'valid': True, 'eventCount': 1, 'defect': 'none'})


    def test_header_only_family_dat_fails(self):
        manifest = self._base_manifest([{'id': 'E1', 'participant': 'P1', 'timestamp': '2024-01-01T09:15:00Z'}])
        files = _make_rsmf(manifest)
        files['family.dat'] = '\xfeDOCID\xfe\x14\xfePATH\xfe\r\n'.encode('utf-8-sig')
        with self.assertRaisesRegex(ValueError, 'at least one family row'):
            verify_rsmf('rsmf-valid-slack', 42, files, {'valid': True, 'eventCount': 1, 'defect': 'none'})

    def test_ragged_family_dat_row_fails(self):
        manifest = self._base_manifest([{'id': 'E1', 'participant': 'P1', 'timestamp': '2024-01-01T09:15:00Z'}])
        files = _make_rsmf(manifest)
        header = '\xfeDOCID\xfe\x14\xfeBEGATTACH\xfe\x14\xfeENDATTACH\xfe\x14\xfePARENTDOCID\xfe\x14\xfePATH\xfe'
        extra_col_row = '\xfeRSMF0001\xfe\x14\xfeRSMF0001\xfe\x14\xfeRSMF0001\xfe\x14\xfe\xfe\x14\xfemessage.rsmf\xfe\x14\xfeEXTRA\xfe'
        files['family.dat'] = f'{header}\r\n{extra_col_row}\r\n'.encode('utf-8-sig')
        with self.assertRaisesRegex(ValueError, 'ragged DAT row'):
            verify_rsmf('rsmf-valid-slack', 42, files, {'valid': True, 'eventCount': 1, 'defect': 'none'})

    def _sms_files(self):
        manifest = self._base_manifest([
            {'id': 'E1', 'participant': 'P1', 'timestamp': '2024-01-01T09:15:00Z', 'attachments': [{'id': 'photo.txt'}]},
        ])
        files = _make_rsmf(manifest, {'photo.txt': b'img'})
        files['family.dat'] = _family_dat([
            ['RSMF0001', 'RSMF0001', 'RSMF0001-01', '', 'message.rsmf'],
            ['RSMF0001-01', 'RSMF0001', 'RSMF0001-01', 'RSMF0001', 'message.rsmf!/rsmf.zip!/photo.txt'],
        ])
        return files

    def test_sms_attachments_family_inventory_passes(self):
        verify_rsmf('rsmf-valid-sms-attachments', 42, self._sms_files(), {'valid': True, 'eventCount': 1, 'defect': 'none'})

    def test_omitted_child_row_fails(self):
        files = self._sms_files()
        files['family.dat'] = _family_dat([['RSMF0001', 'RSMF0001', 'RSMF0001-01', '', 'message.rsmf']])
        with self.assertRaisesRegex(ValueError, 'DAT family inventory mismatch'):
            verify_rsmf('rsmf-valid-sms-attachments', 42, files, {'valid': True, 'eventCount': 1, 'defect': 'none'})

    def test_invented_child_path_fails(self):
        files = self._sms_files()
        files['family.dat'] = _family_dat([
            ['RSMF0001', 'RSMF0001', 'RSMF0001-01', '', 'message.rsmf'],
            ['RSMF0001-01', 'RSMF0001', 'RSMF0001-01', 'RSMF0001', 'message.rsmf!/rsmf.zip!/missing.txt'],
        ])
        with self.assertRaisesRegex(ValueError, 'dangling DAT path'):
            verify_rsmf('rsmf-valid-sms-attachments', 42, files, {'valid': True, 'eventCount': 1, 'defect': 'none'})

    def test_empty_child_identity_fails(self):
        files = self._sms_files()
        files['family.dat'] = _family_dat([
            ['RSMF0001', 'RSMF0001', 'RSMF0001-01', '', 'message.rsmf'],
            ['', 'RSMF0001', 'RSMF0001-01', 'RSMF0001', 'message.rsmf!/rsmf.zip!/photo.txt'],
        ])
        with self.assertRaisesRegex(ValueError, 'missing child identity'):
            verify_rsmf('rsmf-valid-sms-attachments', 42, files, {'valid': True, 'eventCount': 1, 'defect': 'none'})

    def test_duplicate_child_identity_fails(self):
        files = self._sms_files()
        files['family.dat'] = _family_dat([
            ['RSMF0001', 'RSMF0001', 'RSMF0001-01', '', 'message.rsmf'],
            ['RSMF0001-01', 'RSMF0001', 'RSMF0001-01', 'RSMF0001', 'message.rsmf!/rsmf.zip!/photo.txt'],
            ['RSMF0001-01', 'RSMF0001', 'RSMF0001-01', 'RSMF0001', 'message.rsmf!/rsmf.zip!/photo.txt'],
        ])
        with self.assertRaisesRegex(ValueError, 'duplicate child identity'):
            verify_rsmf('rsmf-valid-sms-attachments', 42, files, {'valid': True, 'eventCount': 1, 'defect': 'none'})

    def test_reversed_envelope_dates_fail(self):
        files = self._sms_files()
        files['message.rsmf'] = files['message.rsmf'].replace(
            b'X-RSMF-EndDate: 2024-01-01T10:30:00Z',
            b'X-RSMF-EndDate: 1999-01-01T00:00:00Z',
        )
        with self.assertRaisesRegex(ValueError, 'EndDate precedes'):
            verify_rsmf('rsmf-valid-sms-attachments', 42, files, {'valid': True, 'eventCount': 1, 'defect': 'none'})


if __name__ == '__main__':
    unittest.main()
