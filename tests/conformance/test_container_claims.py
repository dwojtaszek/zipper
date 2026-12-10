import io
import json
import subprocess
import sys
import tempfile
import unittest
import zipfile
from pathlib import Path

from container_claims import members, verify_container

HERE = Path(__file__).resolve().parent
PROJECT = HERE.parents[1] / 'src/Zipper.csproj'


def zipped(entries):
    buffer = io.BytesIO()
    with zipfile.ZipFile(buffer, 'w') as archive:
        for name, data in entries.items():
            archive.writestr(name, data)
    return buffer.getvalue()


class ContainerVerifierTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        tmp = tempfile.TemporaryDirectory()
        cls.addClassCleanup(tmp.cleanup)
        root = Path(tmp.name)
        subprocess.run(['dotnet', 'build', str(PROJECT), '-o', str(root / 'bin')], check=True, timeout=180)
        subprocess.run(['dotnet', str(root / 'bin/Zipper.dll'), '--conformance-suite', 'containers',
                        '--seed', '-42', '--output-path', 'out'], cwd=root, check=True, timeout=30)
        cls.output = root / 'out'
        cls.cases = {}
        for path in cls.output.glob('*.json'):
            case = json.loads(path.read_bytes())
            files = {p.name: p.read_bytes() for p in path.with_suffix('').iterdir()}
            cls.cases[case['caseKey']] = (case['caseKey'], case['seed'], files, case['claims'][0]['expected'])

    def test_published_cases(self):
        self.assertEqual({k: (claim['maxDepth'], claim['postRetryDocumentCount'])
                          for k, _, _, claim in self.cases.values()}, {
            'containers-depth4-plain': (4, 4), 'containers-depth6-mixed-office': (6, 6),
            'containers-password-bank-partial': (3, 9), 'containers-corrupt-sibling-isolation': (3, 4)})
        subprocess.run([sys.executable, HERE / 'verify-conformance.py', self.output], check=True, timeout=30)

    def test_family_link_path_and_claim_mutations(self):
        k, s, files, claim = self.cases['containers-depth6-mixed-office']
        for old in (b'DOC0005', b'DOC0006', b'DOC0001', b'sheet.xlsx'):
            with self.subTest(old=old), self.assertRaisesRegex(ValueError, 'DAT family'):
                verify_container(k, s, files | {'family.dat': files['family.dat'].replace(old, b'wrong')}, claim)
        for change in ({'maxDepth': 5}, {'postRetryDocumentCount': 5}, {'exceptions': {}}):
            with self.subTest(change=change), self.assertRaisesRegex(ValueError, 'false family'):
                verify_container(k, s, files, claim | change)

    def test_bank_outcomes_and_omitted_ciphertext(self):
        k, s, files, claim = self.cases['containers-password-bank-partial']
        exceptions = claim['exceptions']
        self.assertCountEqual(exceptions.values(), ['resolved'] * 3 + ['wrong-case', 'omitted'])
        omitted = next(p for p, outcome in exceptions.items() if outcome == 'omitted')
        with self.assertRaisesRegex(ValueError, 'false family'):
            verify_container(k, s, files, claim | {'exceptions': exceptions | {omitted: 'wrong-case'}})
        with self.assertRaisesRegex(ValueError, 'Password Bank'):
            verify_container(k, s, files | {'passwords.txt': files['passwords.txt'].lower()}, claim)
        entries = members(files['root.zip'])
        name = omitted.split('!/')[-1]
        # Flip the final byte of the authenticated member, leaving the directory and passwords intact.
        raw = bytearray(entries[name])
        raw[raw.index(b'PK\x01\x02') - 1] ^= 1
        entries[name] = raw
        with self.assertRaisesRegex(ValueError, 'encrypted control failed'):
            verify_container(k, s, files | {'root.zip': zipped(entries)}, claim)

    def test_corrupt_child_does_not_hide_sibling_loss(self):
        k, s, files, claim = self.cases['containers-corrupt-sibling-isolation']
        entries = members(files['root.zip'])
        with self.assertRaisesRegex(ValueError, 'wrong MIME attachment'):
            verify_container(k, s, files | {'root.zip': zipped(entries | {'message.eml': b'no attachment'})}, claim)
        repaired = (PROJECT.parent / 'Conformance/Suites/bank-0.aes').read_bytes()
        with self.assertRaisesRegex(ValueError, 'expected truncated'):
            verify_container(k, s, files | {'root.zip': zipped(entries | {'broken.zip': repaired})}, claim)
