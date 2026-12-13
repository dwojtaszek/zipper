"""Time a native E2E command at the worker, independently of log replay."""
import os
from pathlib import Path
import subprocess
import sys
import time


def measure(identity, mode, command):
    phases = Path(os.environ["ZIPPER_EVIDENCE"] + ".phases") if mode in ("total", "phase") else None
    if mode == "total":
        phases.unlink(missing_ok=True)
    start = time.monotonic_ns()
    status = subprocess.run(command, check=False).returncode
    end = time.monotonic_ns()
    line = (f'[ E2E ] id={identity} platform={sys.platform} mode={mode} exit={status} '
          f'start_ns={start} end_ns={end} duration_ms={(end - start) // 1_000_000}')
    if mode == 'phase':
        with phases.open('a', encoding='utf-8') as stream:
            print(line, file=stream)
    else:
        if mode == "total" and phases.is_file():
            print(phases.read_text(encoding="utf-8"), end="")
        print(line, flush=True)
    return status if status >= 0 else 128 - status


if __name__ == '__main__':
    args = sys.argv[3:]
    if os.name == 'nt' and args[0].lower().endswith('.bat'):
        args = ['cmd.exe', '/d', '/c', 'call', *args]
    sys.exit(measure(sys.argv[1], sys.argv[2], args))
