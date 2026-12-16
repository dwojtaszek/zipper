"""Verify Generative AI (Copilot / ChatGPT / Loop) conformance fixtures offline."""

import csv
import io
import json
import zipfile
from collections import Counter
from email import policy
from email.parser import BytesParser


def require(condition, message):
    if not condition:
        raise ValueError(message)


def read_family(files):
    require('family.dat' in files, 'missing family.dat')
    reader = csv.DictReader(io.StringIO(files['family.dat'].decode('utf-8-sig')), delimiter='\x14', quotechar='þ', strict=True)
    metadata = {'AI_ITEM_CLASS': 'X-AI-Item-Class', 'AI_PROMPT_ID': 'X-AI-Prompt-Id',
                'AI_CITED_DOCIDS': 'X-AI-Cited-DocIds', 'AI_APP_NAME': 'X-AI-App-Name'}
    required = {'DOCID', 'PATH', 'PARENTDOCID', 'BEGATTACH', 'ENDATTACH', *metadata}
    fields = reader.fieldnames or []
    require(required <= set(fields) and len(fields) == len(set(fields)), 'missing or duplicate family.dat columns')
    rows_by_path = {}
    doc_ids = set()
    grounding = set()
    for row in reader:
        require(None not in row and None not in row.values(), 'malformed family.dat row')
        name, doc_id = row['PATH'], row['DOCID']
        require(name.strip() and doc_id.strip(), 'empty PATH or DOCID')
        require(name not in rows_by_path, f'duplicate PATH {name}')
        require(doc_id not in doc_ids, f'duplicate DOCID {doc_id}')
        require(name in files, f'missing artifact {name}')
        if name.startswith('GROUNDING/') and not name.endswith('.eml'):
            require(not row['PARENTDOCID'] and not any(row[k] for k in metadata), f'invalid grounding row {name}')
            require(row['BEGATTACH'] == row['ENDATTACH'] == doc_id, f'invalid grounding identity {name}')
            grounding.add(doc_id)
        else:
            require(name.endswith('.eml'), f'unexpected interaction PATH {name}')
        rows_by_path[name] = row
        doc_ids.add(doc_id)

    return rows_by_path, grounding, metadata


def verify_genai(key, seed, files, expected):
    try:
        rows_by_path, grounding, metadata = read_family(files)
    except csv.Error as error:
        raise ValueError(f'invalid family.dat: {error}') from error
    for cited in expected['citedDocIds']:
        require(cited in grounding, f'cited DOCID {cited} is not a grounding record')

    eml_files = sorted(name for name in files if name.endswith('.eml'))
    require(eml_files, 'missing interaction EML files')
    for name in eml_files:
        require(name in rows_by_path, f'missing DAT row for {name}')
    first, last = (rows_by_path[name]['DOCID'] for name in (eml_files[0], eml_files[-1]))
    mailbox_counts = Counter()
    for index, name in enumerate(eml_files):
        row = rows_by_path[name]
        require(row['PARENTDOCID'] == ('' if name == eml_files[0] else first), f'invalid parent in {name}')
        require((row['BEGATTACH'], row['ENDATTACH']) == (first, last), f'invalid family range in {name}')
        msg = BytesParser(policy=policy.default).parsebytes(files[name])
        for column, header in metadata.items():
            require(row[column].strip() and msg.get_all(header) == [row[column]], f'DAT {column} mismatch for {name}')
        item_class = expected['itemClass']
        if key == 'genai-chatgpt-enterprise-connectors' and index == 1:
            item_class = 'IPM.SkypeTeams.Message.CloudAIApp.SaaS.ChatGPT'
        require(msg['X-AI-Item-Class'] == item_class, f'X-AI-Item-Class mismatch in {name}')
        require(msg['X-AI-Cited-DocIds'] in expected['citedDocIds'], f'unlinked citation in {name}')
        payload = read_interaction_payload(msg, name)
        require(payload['promptId'] == row['AI_PROMPT_ID'] == msg['X-AI-Prompt-Id'], f'promptId mismatch in {name}')
        require(payload['itemClass'] == row['AI_ITEM_CLASS'] == msg['X-AI-Item-Class'], f'itemClass mismatch in {name}')
        require(payload['appName'] == row['AI_APP_NAME'] == msg['X-AI-App-Name'], f'appName mismatch in {name}')
        cited = payload['citedDocIds']
        require(isinstance(cited, list) and cited, f'citedDocIds missing in {name}')
        require(all(isinstance(doc_id, str) and doc_id in grounding for doc_id in cited), f'unlinked payload citation in {name}')
        require(msg['X-AI-Cited-DocIds'] in cited, f'envelope citation missing from payload in {name}')
        mailbox_counts[(msg['To'] or '').strip().lower()] += 1

    if key == 'genai-loop-raw-vs-html':
        require('page_raw.json' in files and 'page_rendered.html' in files, 'missing Loop raw/HTML pair')

    if key == 'genai-privilege-spillage-purge-10-cap':
        max_per_mailbox = max(mailbox_counts.values(), default=0)
        require(max_per_mailbox == expected['spilledCount'] and max_per_mailbox > 10, 'spillage must exceed 10-item per-mailbox Purview purge cap')
        require(expected['exceedsPurgeCap'] is True, 'exceedsPurgeCap must be true')
    else:
        require(expected['spilledCount'] == 0 and expected['exceedsPurgeCap'] is False, 'non-spillage case should not exceed purge cap')


def read_interaction_payload(msg, name):
    attachments = [part for part in msg.walk() if (part.get_filename() or '') == 'interaction.zip']
    require(len(attachments) == 1, f'interaction.zip count for {name}')
    data = attachments[0].get_payload(decode=True)
    require(data, f'empty interaction.zip in {name}')
    try:
        with zipfile.ZipFile(io.BytesIO(data)) as archive:
            members = archive.namelist()
            require(members.count('interaction.json') == 1, f'interaction.json member in {name}')
            raw = archive.read('interaction.json')
    except zipfile.BadZipFile as error:
        raise ValueError(f'invalid interaction.zip in {name}') from error
    try:
        payload = json.loads(raw)
    except json.JSONDecodeError as error:
        raise ValueError(f'malformed interaction.json in {name}') from error
    require(isinstance(payload, dict), f'interaction.json object in {name}')
    for field in ('promptId', 'itemClass', 'appName', 'citedDocIds'):
        require(field in payload, f'{field} missing in {name}')
    require(isinstance(payload['promptId'], str) and payload['promptId'].strip(), f'promptId type in {name}')
    require(isinstance(payload['itemClass'], str) and payload['itemClass'].strip(), f'itemClass type in {name}')
    require(isinstance(payload['appName'], str) and payload['appName'].strip(), f'appName type in {name}')
    return payload
