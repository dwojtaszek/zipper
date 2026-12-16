"""Verify RSMF 2.0 valid and structural-Chaos conformance fixtures independently of Zipper."""

import io
import json
import zipfile
from datetime import datetime
from email import policy
from email.parser import BytesParser

from suite_claims import dat, require

REQUIRED_HEADERS = (
    'X-RSMF-Version',
    'X-RSMF-EventCount',
    'X-RSMF-BeginDate',
    'X-RSMF-EndDate',
    'X-RSMF-Generator',
)
REQUIRED_MANIFEST_KEYS = {'version', 'participants', 'conversations', 'events'}


def _extract_rsmf_zip(rsmf_bytes):
    message = BytesParser(policy=policy.default).parsebytes(rsmf_bytes)
    for header in REQUIRED_HEADERS:
        require(message[header] is not None, f'missing header {header}')
    require(message['X-RSMF-Version'].strip() == '2.0.0', 'unexpected X-RSMF-Version')
    zip_part = None
    for part in message.iter_attachments():
        if part.get_filename() == 'rsmf.zip':
            zip_part = part.get_payload(decode=True)
            break
    require(zip_part is not None, 'missing rsmf.zip attachment')
    return message, zip_part


def _detect_defects(manifest, zip_names):
    defects = []
    participant_ids = {p['id'] for p in manifest['participants']}
    referenced_attachments = set()

    for event in manifest['events']:
        if event.get('participant') not in participant_ids:
            defects.append('missing-participant')
        for att in event.get('attachments', []):
            att_id = att['id']
            referenced_attachments.add(att_id)
            if att_id not in zip_names:
                defects.append('dangling-attachment')
        edits = event.get('edits', [])
        for edit in edits:
            if edit.get('participant') not in participant_ids:
                defects.append('missing-participant')
        timestamps = [e['timestamp'] for e in edits]
        if timestamps != sorted(timestamps, reverse=True):
            defects.append('unsorted-edits')

    payload_entries = {name for name in zip_names if name != 'rsmf_manifest.json'}
    if payload_entries - referenced_attachments:
        defects.append('orphan-zip-entry')

    return defects


def verify_rsmf(key, seed, files, expected):
    require('message.rsmf' in files and 'family.dat' in files, 'missing RSMF fixture files')
    message, zip_bytes = _extract_rsmf_zip(files['message.rsmf'])
    with zipfile.ZipFile(io.BytesIO(zip_bytes)) as archive:
        names = set(archive.namelist())
        require('rsmf_manifest.json' in names, 'missing rsmf_manifest.json in rsmf.zip')
        manifest = json.loads(archive.read('rsmf_manifest.json').decode('utf-8'))

    require(REQUIRED_MANIFEST_KEYS.issubset(manifest.keys()), 'missing required rsmf_manifest.json root keys')
    require(manifest['version'] == '2.0.0', 'unexpected manifest version')
    event_count = len(manifest['events'])
    require(int(message['X-RSMF-EventCount'].strip()) == event_count, 'X-RSMF-EventCount mismatch')
    require(event_count == expected['eventCount'], 'expected eventCount mismatch')

    dat_rows = dat(files['family.dat'])
    require(len(dat_rows) >= 1, 'RSMF family.dat must contain header and at least one family row')
    require(dat_rows[0].get('PATH') == 'message.rsmf', 'RSMF family.dat first row must reference message.rsmf')
    _reconcile_family_inventory(dat_rows, names)
    _check_envelope_dates(message, manifest['events'])

    defects = _detect_defects(manifest, names)
    if expected['valid']:
        require(expected['defect'] == 'none' and not defects, f'unexpected defects in valid case {key}: {defects}')
    else:
        require(expected['defect'] in defects, f'expected defect {expected["defect"]} not found in {defects}')


def _parse_aware(value, label):
    require(value, f'missing {label}')
    try:
        parsed = datetime.fromisoformat(str(value).replace('Z', '+00:00'))
    except ValueError as exc:
        raise ValueError(f'invalid {label}') from exc
    require(parsed.tzinfo is not None, f'{label} must be timezone-aware')
    return parsed


def _check_envelope_dates(message, events):
    begin = _parse_aware(message['X-RSMF-BeginDate'], 'X-RSMF-BeginDate')
    end = _parse_aware(message['X-RSMF-EndDate'], 'X-RSMF-EndDate')
    require(begin <= end, 'X-RSMF-EndDate precedes X-RSMF-BeginDate')
    for event in events:
        stamp = event.get('timestamp')
        if stamp is None:
            continue
        instant = _parse_aware(stamp, 'event timestamp')
        require(begin <= instant <= end, f'event timestamp {stamp} outside envelope')


def _reconcile_family_inventory(dat_rows, zip_names):
    root = dat_rows[0]
    parent_id = root.get('DOCID', '')
    require(parent_id, 'missing RSMF root DOCID')
    identities = [row.get('DOCID', '') for row in dat_rows]
    require(all(identities), 'missing child identity')
    require(len(identities) == len(set(identities)), 'duplicate child identity')
    payload = {name for name in zip_names if name != 'rsmf_manifest.json'}
    members = []
    prefix = 'message.rsmf!/rsmf.zip!/'
    for child in dat_rows[1:]:
        require(child.get('PARENTDOCID') == parent_id, 'RSMF child row PARENTDOCID mismatch')
        require(child.get('BEGATTACH') == root.get('BEGATTACH'), 'RSMF child BEGATTACH mismatch')
        require(child.get('ENDATTACH') == root.get('ENDATTACH'), 'RSMF child ENDATTACH mismatch')
        path = child.get('PATH', '')
        require(path.startswith(prefix), 'RSMF child DAT path must reference nested zip member')
        member = path[len(prefix):]
        require(member in payload, f'dangling DAT path {path}')
        members.append(member)
    require(len(members) == len(set(members)), 'duplicate child identity')
    require(set(members) == payload, 'DAT family inventory mismatch with zip members')
