import io
import json
import os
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
        executable = os.environ.get('ZIPPER_EXECUTABLE')
        if executable:
            cli = [str(Path(executable).resolve(strict=True))]
        else:
            subprocess.run(['dotnet', 'build', str(PROJECT), '-o', str(root / 'bin')], check=True, timeout=180)
            cli = ['dotnet', str(root / 'bin/Zipper.dll')]
        subprocess.run([*cli, '--conformance-suite', 'containers',
                        '--seed', '-42', '--output-path', 'out'], cwd=root, check=True, timeout=30)
        cls.output = root / 'out'
        cls.cases = []
        for path in cls.output.glob('*.json'):
            case = json.loads(path.read_bytes())
            files = {p.name: p.read_bytes() for p in path.with_suffix('').iterdir()}
            cls.cases.append((case['caseKey'], case['seed'], files, case['claims'][0]['expected']))

    def _case(self, key):
        return next(entry for entry in self.cases if entry[0] == key)

    def test_published_cases(self):
        self.assertEqual({k: (claim['maxDepth'], claim['postRetryDocumentCount'])
                          for k, _, _, claim in self.cases}, {
            'containers-depth4-plain': (4, 4), 'containers-depth6-mixed-office': (6, 6),
            'containers-password-bank-partial': (3, 9), 'containers-corrupt-sibling-isolation': (3, 4)})
        subprocess.run([sys.executable, HERE / 'verify-conformance.py', self.output], check=True, timeout=30)

    def test_family_link_path_and_claim_mutations(self):
        k, s, files, claim = self._case('containers-depth6-mixed-office')
        for old in (b'DOC0005', b'DOC0006', b'DOC0001', b'sheet.xlsx'):
            mutated = files | {'family.dat': files['family.dat'].replace(old, b'wrong')}
            with self.subTest(old=old), self.assertRaisesRegex(ValueError, 'DAT family'):
                verify_container(k, s, mutated, claim)
        for change in ({'maxDepth': 5}, {'postRetryDocumentCount': 5}, {'exceptions': {}}):
            mutated_claim = claim | change
            with self.subTest(change=change), self.assertRaisesRegex(ValueError, 'false family'):
                verify_container(k, s, files, mutated_claim)

    def test_bank_outcomes_and_omitted_ciphertext(self):
        k, s, files, claim = self._case('containers-password-bank-partial')
        exceptions = claim['exceptions']
        self.assertCountEqual(exceptions.values(), ['resolved'] * 3 + ['wrong-case', 'omitted'])
        omitted = next(p for p, outcome in exceptions.items() if outcome == 'omitted')
        wrong_claim = claim | {'exceptions': exceptions | {omitted: 'wrong-case'}}
        with self.assertRaisesRegex(ValueError, 'false family'):
            verify_container(k, s, files, wrong_claim)
        lowered_bank = files | {'passwords.txt': files['passwords.txt'].lower()}
        with self.assertRaisesRegex(ValueError, 'Password Bank'):
            verify_container(k, s, lowered_bank, claim)
        entries = members(files['root.zip'])
        name = omitted.split('!/')[-1]
        # Flip the final byte of the authenticated member, leaving the directory and passwords intact.
        raw = bytearray(entries[name])
        raw[raw.index(b'PK\x01\x02') - 1] ^= 1
        entries[name] = raw
        tampered = files | {'root.zip': zipped(entries)}
        with self.assertRaisesRegex(ValueError, 'encrypted control failed'):
            verify_container(k, s, tampered, claim)

    def test_corrupt_child_does_not_hide_sibling_loss(self):
        k, s, files, claim = self._case('containers-corrupt-sibling-isolation')
        entries = members(files['root.zip'])
        missing_attachment = files | {'root.zip': zipped(entries | {'message.eml': b'no attachment'})}
        with self.assertRaisesRegex(ValueError, 'wrong MIME attachment'):
            verify_container(k, s, missing_attachment, claim)
        repaired = (PROJECT.parent / 'Conformance/Suites/bank-0.aes').read_bytes()
        repaired_root = files | {'root.zip': zipped(entries | {'broken.zip': repaired})}
        with self.assertRaisesRegex(ValueError, 'expected truncated'):
            verify_container(k, s, repaired_root, claim)
