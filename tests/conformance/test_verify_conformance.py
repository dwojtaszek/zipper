import hashlib
import json
import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path


class SmokeVerifierTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name) / 'output'
        fixture = 'cfc-197002f31f470c2ddc2decb27d177f8194fc5022041eb1e8558cd4ee7a0ff998'
        self.folder = self.root / fixture
        self.folder.mkdir(parents=True)
        self.payload = self.folder / 'sample.txt'
        sample = b'Conformance smoke seed: -42\n'
        self.payload.write_bytes(sample)
        self.sidecar = self.root / (fixture + '.json')
        self.case = dict(fixtureId=fixture, caseKey='smoke-text', caseRevision=1,
                         expectationRevision=1, seed=-42, budgets=dict(maxFiles=1, maxBytes=128),
                         artifacts=[dict(path='sample.txt', type='text', sizeBytes=len(sample),
                                         sha256=hashlib.sha256(sample).hexdigest())],
                         claims=[dict(id='smoke-size', category='sizeBytes', subject='sample.txt',
                                      expected=len(sample), disposition='checked')], expectations=['smoke-size'])
        self.sidecar.write_text(json.dumps(self.case), encoding='utf-8')

    def check(self, valid=False, reason=None):
        result = subprocess.run([sys.executable, Path(__file__).with_name('verify-conformance.py'), self.root],
                                capture_output=True, timeout=15)
        self.assertEqual(result.returncode, 0 if valid else 1, result.stderr)
        self.assertNotIn(b'Traceback', result.stderr)
        if reason:
            self.assertIn(reason.encode(), result.stderr)

    def test_known_answer(self):
        self.check(valid=True)

    def test_print_keys_after_success_and_rejects_duplicate_case_key(self):
        result = subprocess.run(
            [sys.executable, Path(__file__).with_name('verify-conformance.py'), '--print-keys', self.root],
            capture_output=True, timeout=15)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(result.stdout.decode().splitlines(), ['smoke-text'])

        other_sample = b'Conformance smoke seed: 1\n'
        other_digest = hashlib.sha256(
            f"sample.txt\ttext\t{len(other_sample)}\t{hashlib.sha256(other_sample).hexdigest()}\n".encode()
        ).hexdigest()
        other_fixture = 'cfc-' + hashlib.sha256(
            f"smoke-text\n1\n1\n1\n{other_digest}\n".encode()
        ).hexdigest()
        other_folder = self.root / other_fixture
        other_folder.mkdir()
        (other_folder / 'sample.txt').write_bytes(other_sample)
        other_case = dict(self.case, fixtureId=other_fixture, seed=1,
                          artifacts=[dict(path='sample.txt', type='text', sizeBytes=len(other_sample),
                                          sha256=hashlib.sha256(other_sample).hexdigest())],
                          claims=[dict(id='smoke-size', category='sizeBytes', subject='sample.txt',
                                       expected=len(other_sample), disposition='checked')])
        (self.root / f'{other_fixture}.json').write_text(json.dumps(other_case), encoding='utf-8')
        self.check(reason='duplicate Case Key')

    def test_nested_suite_inventory_and_claim_binding(self):
        key = 'metamorphic-source-paths'
        path = '東京/record.txt'
        nested = self.folder / '東京'
        nested.mkdir()
        self.payload.rename(self.folder / path)
        artifact = self.case['artifacts'][0]
        artifact['path'] = path
        self.case.update(caseKey=key, expectations=[key], budgets=dict(maxFiles=32, maxBytes=1048576),
                         claims=[dict(id=key, subject=key, category='paradox', expected=True, disposition='checked')])
        manifest = f"{path}\ttext\t{artifact['sizeBytes']}\t{artifact['sha256']}\n"
        descriptor = f"{key}\n1\n1\n-42\n{hashlib.sha256(manifest.encode()).hexdigest()}\n"
        fixture = 'cfc-' + hashlib.sha256(descriptor.encode()).hexdigest()
        self.case['fixtureId'] = fixture
        self.folder.rename(self.root / fixture)
        self.sidecar.unlink()
        self.sidecar = self.root / (fixture + '.json')
        self.sidecar.write_text(json.dumps(self.case), encoding='utf-8')
        self.check(reason='invalid suite claim')  # Unicode inventory and independent digest both passed.
        self.case['claims'][0]['category'] = 'metamorphic'
        self.sidecar.write_text(json.dumps(self.case), encoding='utf-8')
        self.check(reason=f'{key} claim failed')  # Correct identity cannot vouch for unrelated bytes.
        for unsafe in ['../record.txt', '/record.txt', 'C:/record.txt', r'a\record.txt', 'a//record.txt']:
            with self.subTest(path=unsafe):
                artifact['path'] = unsafe
                self.sidecar.write_text(json.dumps(self.case), encoding='utf-8')
                self.check(reason='unsafe artifact path')
        artifact['path'] = path
        self.sidecar.write_text(json.dumps(self.case), encoding='utf-8')
        nested = self.root / fixture / '東京'
        target = self.root.parent / 'external'
        nested.rename(target)
        try:
            nested.symlink_to(target, target_is_directory=True)
        except OSError as error:
            self.skipTest(f'symlinks unavailable: {error}')
        self.check(reason='expected payload directory')

    def test_total_budget_is_shared_by_artifacts(self):
        key = 'metamorphic-eol'
        self.payload.unlink()
        self.case.update(caseKey=key, expectations=[key], budgets=dict(maxFiles=32, maxBytes=1048576),
                         claims=[dict(id=key, subject=key, category='metamorphic', expected=True, disposition='checked')],
                         artifacts=[])
        data = b'x' * 524289
        for path in ['a.txt', 'b.txt']:
            (self.folder / path).write_bytes(data)
            self.case['artifacts'].append(dict(path=path, type='text', sizeBytes=len(data), sha256=hashlib.sha256(data).hexdigest()))
        self.sidecar.write_text(json.dumps(self.case), encoding='utf-8')
        self.check(reason='file exceeds budget')

    def test_manifest_and_claim_tampering(self):
        for parent, key, values in [
            (self.case, 'seed', [42, 2147483648, True]),
            (self.case, 'artifacts', [[], self.case['artifacts'] * 2]),
            (self.case, 'expectations', [[], ['unknown'], ['smoke-size'] * 2]),
            (self.case, 'claims', [[], self.case['claims'] * 2]),
            (self.case['budgets'], 'maxFiles', [0]), (self.case['budgets'], 'maxBytes', [129]),
            (self.case['claims'][0], 'expected', [4]), (self.case['claims'][0], 'disposition', ['skipped']),
            (self.case['artifacts'][0], 'path', ['../sample.txt', '/sample.txt', r'..\sample.txt']),
            (self.case['artifacts'][0], 'sizeBytes', [4]),
        ]:
            original = parent[key]
            for value in values:
                with self.subTest(key=key, value=value):
                    parent[key] = value
                    self.sidecar.write_text(json.dumps(self.case), encoding='utf-8')
                    self.check()
            parent[key] = original

    def test_missing_extra_and_changed_bytes(self):
        extra = self.folder / 'extra'
        extra.touch()
        self.check()
        extra.unlink()
        self.payload.write_bytes(b'abd')
        self.check()
        self.payload.unlink()
        self.check()
        self.sidecar.unlink()
        self.check()

    def test_links(self):
        target = self.root.parent / 'external'
        self.payload.rename(target)
        os.link(target, self.payload)
        self.check()
        self.payload.unlink()
        try:
            self.payload.symlink_to(target)
        except OSError as error:
            self.skipTest(f'symlinks unavailable: {error}')
        self.check()

    def test_hostile_json(self):
        original = self.sidecar.read_bytes()
        for data in [original.replace(b'{', b'{"seed": 0,', 1), b'[' * 5000 + b']' * 5000,
                     b'x' * 65537, b'\xff', b'null', b'NaN', original[:-1] + b',"extra":0}']:
            self.sidecar.write_bytes(data)
            self.check()


if __name__ == '__main__':
    unittest.main()
