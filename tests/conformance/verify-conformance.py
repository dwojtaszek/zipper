"""Verify Conformance Fixtures independently of Zipper; no network required."""

import argparse
import hashlib
import json
import re
import stat
import subprocess
import sys
import tempfile
from pathlib import Path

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
    artifacts = sorted(case['artifacts'], key=lambda artifact: artifact['path'])
    names = {a['path'] for a in artifacts}
    for entry in folder.iterdir():
        require(entry.name in names, 'unexpected payload entry')
    manifest = ''
    for artifact in artifacts:
        path = artifact['path']  # Schema permits only sample.txt, never arbitrary paths.
        payload = read_regular(folder / path, case['budgets']['maxBytes'])
        require(payload == f"Conformance smoke seed: {case['seed']}\n".encode(), 'smoke payload does not match seed')
        size, checksum = len(payload), digest(payload)
        require((size, checksum) == (artifact['sizeBytes'], artifact['sha256']), 'artifact mismatch')
        require(size == case['claims'][0]['expected'], 'false smoke-size claim')
        manifest += f"{path}\t{artifact['type']}\t{size}\t{checksum}\n"
    descriptor = ''.join(f'{case[k]}\n' for k in ('caseKey', 'caseRevision', 'expectationRevision', 'seed'))
    require(fixture == 'cfc-' + digest((descriptor + digest(manifest.encode()) + '\n').encode()),
            'canonical fixture ID mismatch')


def verify(root):
    require(stat.S_ISDIR(root.lstat().st_mode), 'expected output directory')
    folders, sidecars = set(), set()
    for entry in root.iterdir():
        match = FIXTURE.fullmatch(entry.name)
        require(match, 'unexpected output entry')
        (sidecars if match[2] else folders).add(match[1])
    require(folders and folders == sidecars, 'missing fixture pair')
    for fixture in sorted(folders):
        verify_case(root, fixture)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('directory', type=Path)
    try:
        verify(parser.parse_args().directory)
    except (OSError, ValueError, RecursionError, subprocess.TimeoutExpired) as error:
        sys.exit(f'Conformance verification failed: {error}')
