"""Run the existing seeded BZip2 case with a native Unicode path and probe denied writes."""
import csv
import os
from pathlib import Path
import subprocess
import sys
import tempfile


def deny_writes(folder):
    if os.name == 'nt':
        user = subprocess.check_output(['whoami', '/user', '/fo', 'csv', '/nh'], text=True)
        sid = '*' + next(csv.reader([user.strip()]))[1]
        subprocess.run(['icacls', str(folder), '/deny', f'{sid}:(WD,AD)'], check=True)
        return lambda: subprocess.run(['icacls', str(folder), '/remove:d', sid], check=True)
    folder.chmod(0o500)
    return lambda: folder.chmod(0o700)


def denied(command, root):
    folder = root / 'protected'
    folder.mkdir()
    sentinel = folder / 'keep.txt'
    sentinel.write_bytes(b'preserve')
    before = set(root.iterdir())
    restore = deny_writes(folder)
    try:
        try:
            (folder / 'write-probe').touch(exist_ok=False)
        except PermissionError:
            pass
        else:
            print('[ SKIP ] Effective user can write to protected fixture')
            return
        result = subprocess.run([*command, '--type', 'pdf', '--count', '1', '--output-path', str(folder)],
                                capture_output=True, text=True, timeout=30, check=False)
        error = result.stderr.lower()
        if (result.returncode != 1 or 'denied' not in error or 'access' not in error
                or str(folder).lower() not in error or 'exception' in error):
            raise ValueError(f'Expected controlled access denial, got {result.returncode}: {result.stderr}')
        if set(root.iterdir()) != before or set(folder.iterdir()) != {sentinel} or sentinel.read_bytes() != b'preserve':
            raise ValueError('Denied write changed existing output')
        print('[ PASS ] Verified denied destination and untouched sentinel')
    finally:
        restore()


def main(command):
    with tempfile.TemporaryDirectory(dir='.') as tmp:
        root = Path(os.path.relpath(tmp))
        target = root / 'Zażółć path'
        subprocess.run([*command, '--types', 'pdf:1,tiff:1,eml:1,jpg:1,docx:1,xlsx:1', '--count', '6',
                        '--seed', '42', '--with-text', '--with-metadata', '--include-load-file',
                        '--compression', 'BzIp2', '--output-path', str(target)], check=True)
        if list(root.iterdir()) != [target] or len(list(target.iterdir())) != 1:
            raise ValueError(f'Unexpected delivery under {root}')
        subprocess.run([sys.executable, Path(__file__).with_name('verify-bzip2.py'), target], check=True)
        denied(command, root)


if __name__ == '__main__':
    main(sys.argv[1:])
