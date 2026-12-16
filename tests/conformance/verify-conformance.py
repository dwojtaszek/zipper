"""Verify Conformance Fixtures independently of Zipper; no network required."""

import argparse
import hashlib
import json
import os
import re
import stat
import subprocess
import sys
import tempfile
from pathlib import Path, PureWindowsPath

TESTS = Path(__file__).resolve().parents[1]
AJV = TESTS / 'archive-tests/node_modules/ajv-cli/dist/index.js'
SCHEMA = TESTS / 'fixtures/conformance-case.schema.json'
FIXTURE = re.compile(r'(cfc-[0-9a-f]{64})(\.json)?')


def require(condition, message):
    if not condition:
        raise ValueError(message)


def read_regular(path, limit):
    info = path.lstat()
    require(stat.S_ISREG(info.st_mode) and info.st_nlink == 1, 'expected unlinked regular file')
    require(info.st_size <= limit, 'file exceeds budget')
    with path.open('rb') as stream:
        data = stream.read(limit + 1)
    require(len(data) <= limit, 'file exceeds budget')
    return data


def unique_object(pairs):
    obj = dict(pairs)
    require(len(obj) == len(pairs), 'duplicate JSON key')
    return obj


def reject_number(_):
    raise ValueError('expected a JSON integer')


def digest(data):
    return hashlib.sha256(data).hexdigest()


def check_inventory(folder, artifacts):
    names, directories = set(), {''}
    for artifact in artifacts:
        path = artifact['path']
        parts = path.split('/')
        require(all(part and not part.endswith(('.', ' ')) and not PureWindowsPath(part).is_reserved()
                    and all(c.isalnum() or c in '-_. ' for c in part) for part in parts), 'unsafe artifact path')
        require(path not in names, 'duplicate artifact path')
        names.add(path)
        directories.update('/'.join(parts[:i]) for i in range(1, len(parts)))
    require(not names.intersection(directories), 'conflicting artifact paths')
    for directory in sorted(directories):  # Parents precede children; never enter an unlisted directory.
        with os.scandir(folder / directory) as entries:
            for entry in entries:
                path = f'{directory}/{entry.name}' if directory else entry.name
                if path in directories:
                    require(entry.is_dir(follow_symlinks=False), 'expected payload directory')
                else:
                    require(path in names, 'unexpected payload entry')
                    names.remove(path)
    require(not names, 'missing payload entry')


def verify_case(root, fixture):
    data = read_regular(root / (fixture + '.json'), 65536)
    case = json.loads(data.decode('utf-8'), object_pairs_hook=unique_object,
                      parse_float=reject_number, parse_constant=reject_number)
    # Ajv CLI accepts globs; validate exactly the bytes parsed, at a trusted name.
    with tempfile.TemporaryDirectory() as tmp:
        Path(tmp, 'case.json').write_bytes(data)
        result = subprocess.run(['node', str(AJV), 'validate', '--spec=draft7', '-s', str(SCHEMA),
                                 '-d', 'case.json'], cwd=tmp, capture_output=True, timeout=10)
    require(result.returncode == 0, 'Ajv rejected case or is unavailable (install tests/archive-tests dependencies)')
    require(case['fixtureId'] == fixture, 'fixture name mismatch')
    folder = root / fixture
    require(stat.S_ISDIR(folder.lstat().st_mode), 'expected payload directory')
    artifacts = sorted(case['artifacts'], key=lambda artifact: artifact['path'].encode('utf-16-be'))
    check_inventory(folder, artifacts)
    remaining = case['budgets']['maxBytes']
    files = {}
    manifest = ''
    for artifact in artifacts:
        path = artifact['path']
        extension = Path(path).suffix[1:]
        require(artifact['type'] == ('text' if extension == 'txt' else extension), 'artifact type mismatch')
        payload = read_regular(folder / path, remaining)
        size, checksum = len(payload), digest(payload)
        remaining -= size
        files[path] = payload
        require((size, checksum) == (artifact['sizeBytes'], artifact['sha256']), 'artifact mismatch')
        manifest += f"{path}\t{artifact['type']}\t{size}\t{checksum}\n"
    descriptor = ''.join(f'{case[k]}\n' for k in ('caseKey', 'caseRevision', 'expectationRevision', 'seed'))
    require(fixture == 'cfc-' + digest((descriptor + digest(manifest.encode()) + '\n').encode()),
            'canonical fixture ID mismatch')
    key, seed = case['caseKey'], case['seed']
    claim = case['claims'][0]
    if key == 'smoke-text':
        require(files['sample.txt'] == f'Conformance smoke seed: {seed}\n'.encode(), 'smoke payload does not match seed')
        require(len(files['sample.txt']) == claim['expected'], 'false smoke-size claim')
    else:
        require(case['expectations'] == [key] and claim['id'] == claim['subject'] == key
                and claim['category'] == key.split('-')[0], 'invalid suite claim')
        from suite_claims import verify_claim
        try:
            if key.startswith('containers-'):
                from container_claims import verify_container
                verify_container(key, seed, files, claim['expected'])
            elif key.startswith('rsmf-'):
                from rsmf_claims import verify_rsmf
                verify_rsmf(key, seed, files, claim['expected'])
            elif key.startswith('cloud-'):
                from cloud_claims import verify_cloud
                verify_cloud(key, seed, files, claim['expected'])
            elif key.startswith('genai-'):
                from genai_claims import verify_genai
                verify_genai(key, seed, files, claim['expected'])
            else:
                verify_claim(key, seed, files)
        except Exception as error:  # ZIP, CSV, date, and XML parsers raise different errors for malformed inputs.
            raise ValueError(f'{key} claim failed: {error}') from error
    return key


def verify(root):
    require(stat.S_ISDIR(root.lstat().st_mode), 'expected output directory')
    folders, sidecars = set(), set()
    with os.scandir(root) as entries:
        for entry in entries:
            require(len(folders) + len(sidecars) < 30, 'too many fixtures')
            match = FIXTURE.fullmatch(entry.name)
            require(match, 'unexpected output entry')
            (sidecars if match[2] else folders).add(match[1])
    require(folders and folders == sidecars, 'missing fixture pair')
    keys = []
    for fixture in sorted(folders):
        keys.append(verify_case(root, fixture))
    require(len(keys) == len(set(keys)), 'duplicate Case Key')
    return keys


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('directory', type=Path)
    parser.add_argument('--print-keys', action='store_true',
                        help='Print verified Case Keys, one per line, after the directory passes.')
    args = parser.parse_args()
    try:
        keys = verify(args.directory)
        if args.print_keys:
            print('\n'.join(keys))
    except (OSError, ValueError, RecursionError, subprocess.TimeoutExpired) as error:
        sys.exit(f'Conformance verification failed: {error}')
