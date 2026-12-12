"""Verify Purview-calibrated cloud-pointer attachment conformance fixtures offline."""

import hashlib
import re
from email import policy
from email.parser import BytesParser

HREF_RE = re.compile(r'<a\s+href="([^"]+)"', re.IGNORECASE)
BLOCKQUOTE_RE = re.compile(r'<blockquote\b[^>]*>.*?</blockquote>', re.IGNORECASE | re.DOTALL)


def require(condition, message):
    if not condition:
        raise ValueError(message)


def _get_html_part(message):
    for part in message.walk():
        if part.get_content_type() == 'text/html':
            return part.get_content()
    return None


def _evaluate_purview_links(html, files):
    if html is None:
        return 0, 1
    stripped = BLOCKQUOTE_RE.sub('', html)
    quoted_count = len(HREF_RE.findall(html)) - len(HREF_RE.findall(stripped))
    extracted, dropped = 0, quoted_count
    has_cloud_objects = any(name.startswith('CLOUD_OBJECTS/') for name in files)

    for match in HREF_RE.finditer(stripped):
        url = match.group(1)
        if match.start() >= 100_000:
            dropped += 1
        elif len(url) > 2048:
            dropped += 1
        elif '[' in url or ']' in url:
            dropped += 1
        elif not has_cloud_objects:
            dropped += 1
        elif extracted >= 50:
            dropped += 1
        else:
            extracted += 1

    return extracted, dropped


def verify_cloud(key, seed, files, expected):
    require('message.eml' in files and 'family.dat' in files, 'missing cloud fixture files')
    message = BytesParser(policy=policy.default).parsebytes(files['message.eml'])
    html = _get_html_part(message)

    if key == 'cloud-plaintext-dropped':
        require(html is None, 'plaintext case must not carry text/html')
    else:
        require(html is not None, f'{key} must carry text/html')

    extracted, dropped = _evaluate_purview_links(html, files)
    require(extracted == expected['extractedLinks'], f'extractedLinks mismatch: {extracted} != {expected["extractedLinks"]}')
    require(dropped == expected['droppedLinks'], f'droppedLinks mismatch: {dropped} != {expected["droppedLinks"]}')

    if expected['v1Sha256']:
        require('CLOUD_OBJECTS/doc_v1.txt' in files and 'CLOUD_OBJECTS/doc_v2.txt' in files, 'missing v1/v2 cloud objects')
        v1 = hashlib.sha256(files['CLOUD_OBJECTS/doc_v1.txt']).hexdigest()
        v2 = hashlib.sha256(files['CLOUD_OBJECTS/doc_v2.txt']).hexdigest()
        require(v1 == expected['v1Sha256'] and v2 == expected['v2Sha256'] and v1 != v2, 'v1/v2 SHA-256 drift mismatch')

    dat_lines = [line for line in files['family.dat'].decode('utf-8-sig').splitlines() if line.strip()]
    require(len(dat_lines) >= 2, 'cloud family.dat must contain header and at least one data row')
    headers = [cell.strip('þ') for cell in dat_lines[0].split('')]
    rows = [dict(zip(headers, [cell.strip('þ') for cell in line.split('')], strict=False)) for line in dat_lines[1:]]
    require(any(r.get('CUSTODIAN') == expected['messageCustodian'] for r in rows), 'messageCustodian mismatch in CUSTODIAN column')
    require(any(r.get('STORAGE_OWNER') == expected['storageOwner'] for r in rows), 'storageOwner mismatch in STORAGE_OWNER column')
