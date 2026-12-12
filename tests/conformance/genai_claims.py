"""Verify Generative AI (Copilot / ChatGPT / Loop) conformance fixtures offline."""

import csv
import io
from email import policy
from email.parser import BytesParser


def require(condition, message):
    if not condition:
        raise ValueError(message)


def verify_genai(key, seed, files, expected):
    require('family.dat' in files, 'missing family.dat')
    rows = list(csv.DictReader(io.StringIO(files['family.dat'].decode('utf-8-sig')), delimiter='\x14', quotechar='þ', strict=True))
    doc_ids = {r['DOCID'] for r in rows}

    for cited in expected['citedDocIds']:
        require(cited in doc_ids, f'cited grounding DOCID {cited} missing from family.dat')

    eml_files = sorted(name for name in files if name.endswith('.eml'))
    require(len(eml_files) >= 1, 'missing interaction EML files')

    first_msg = BytesParser(policy=policy.default).parsebytes(files[eml_files[0]])
    require(first_msg['X-AI-Item-Class'] == expected['itemClass'], 'X-AI-Item-Class mismatch')

    for name in eml_files:
        msg = BytesParser(policy=policy.default).parsebytes(files[name])
        require(msg['X-AI-Prompt-Id'] is not None, f'missing X-AI-Prompt-Id in {name}')
        require(msg['X-AI-Cited-DocIds'] in expected['citedDocIds'], f'unlinked citation in {name}')

    if key == 'genai-loop-raw-vs-html':
        require('page_raw.json' in files and 'page_rendered.html' in files, 'missing Loop raw/HTML pair')

    if key == 'genai-privilege-spillage-purge-10-cap':
        require(len(eml_files) == expected['spilledCount'] and expected['spilledCount'] > 10, 'spillage must exceed 10-item Purview purge cap')
        require(expected['exceedsPurgeCap'] is True, 'exceedsPurgeCap must be true')
    else:
        require(expected['spilledCount'] == 0 and expected['exceedsPurgeCap'] is False, 'non-spillage case should not exceed purge cap')
