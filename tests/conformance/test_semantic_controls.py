"""REQ-252 controls where every changed byte is covered by a fresh manifest."""
import hashlib
import json
from pathlib import Path
import runpy
import tempfile
import unittest

VERIFY = runpy.run_path(str(Path(__file__).with_name('verify-conformance.py')))['verify']
KEY = 'metamorphic-format'


def digest(data):
    return hashlib.sha256(data).hexdigest()


def delivery():
    files = {}
    dat = ['Control Number\x14Bates Number\x14Native Path']
    xml = []
    for index in (1, 2):
        control = f'DOC0000002A-{index}'
        bates = f'BATES{index:08d}'
        path = f'NATIVES/VOL001/{bates}.txt'
        for side in ('pair_a', 'pair_b'):
            files[f'{side}/{path}'] = f'Document {control}\n'.encode()
        dat.append(f'{control}\x14{bates}\x14{path}')
        xml.append(f'<Document DocID="{control}"><Tags><Tag TagName="BatesNumber" TagValue="{bates}"/></Tags>'
                   f'<Files><File><ExternalFile FilePath="{path}"/></File></Files></Document>')
    files['pair_a/delivery.dat'] = ('\r\n'.join(dat) + '\r\n').encode('utf-8-sig')
    files['pair_b/delivery.xml'] = ('<Root><Batch>' + ''.join(xml) + '</Batch></Root>').encode()
    return files


def verify_copy(files):
    artifacts = []
    manifest = ''
    for name, data in sorted(files.items()):
        kind = Path(name).suffix[1:] if not name.endswith('.txt') else 'text'
        artifacts.append(dict(path=name, type=kind, sizeBytes=len(data), sha256=digest(data)))
        manifest += f'{name}\t{kind}\t{len(data)}\t{digest(data)}\n'
    fixture = 'cfc-' + digest(f'{KEY}\n1\n1\n42\n{digest(manifest.encode())}\n'.encode())
    case = dict(fixtureId=fixture, caseKey=KEY, caseRevision=1, expectationRevision=1,
                seed=42, budgets=dict(maxFiles=32, maxBytes=1048576), artifacts=artifacts, expectations=[KEY],
                claims=[dict(id=KEY, subject=KEY, category='metamorphic', expected=True, disposition='checked')])
    with tempfile.TemporaryDirectory() as temp:
        root = Path(temp)
        for name, data in files.items():
            path = root / fixture / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(data)
        (root / f'{fixture}.json').write_text(json.dumps(case), encoding='utf-8')
        VERIFY(root)


class SemanticControls(unittest.TestCase):
    def test_format_pair(self):
        original = delivery()
        verify_copy(original)
        attempted = detected = survived = invalid = 0
        for name, old, new, reason in [
            ('pair_a/NATIVES/VOL001/BATES00000001.txt', b'2A-1', b'2A-2', 'native mismatch'),
            ('pair_b/delivery.xml', b'DocID="DOC0000002A-1"', b'DocID="DOC0000002A-2"', 'identity mismatch'),
        ]:
            with self.subTest(artifact=name):
                attempted += 1
                changed = original[name].replace(old, new)
                if changed == original[name]:
                    invalid += 1
                    self.fail(f"No change to {name}")
                try:
                    verify_copy({**original, name: changed})
                except ValueError as error:
                    if reason not in str(error):
                        invalid += 1
                        raise
                    detected += 1
                except (OSError, RuntimeError, AssertionError):
                    invalid += 1
                    raise
                else:
                    survived += 1
                    self.fail(f'Accepted {name} with {reason}')
        verify_copy(original)
        print(f'Semantic controls: attempted {attempted}, detected {detected}, survived {survived}, invalid {invalid}')
