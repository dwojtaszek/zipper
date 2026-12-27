"""Run all seeded damage checks with a per-invocation cache of readable page bytes."""
import shutil
import sys
from pathlib import Path

from damage_export import DAMAGE_CLASSES, apply_damage
from verify_round_trip import require_zbarimg, verify_report


def main(clean: Path, output: Path) -> int:
    zbar = require_zbarimg()
    verified: set[bytes] = set()
    if verify_report(clean, output / "clean.json", None, zbar, verified):
        return 1
    for damage in DAMAGE_CLASSES:
        print(f"Fail check: {damage}...", flush=True)
        copy = output / f"damage-{damage}"
        shutil.copytree(clean, copy)
        apply_damage(copy, damage)
        if verify_report(copy, output / f"{damage}.json", damage, zbar, verified):
            return 1
    return 0


if __name__ == "__main__":
    sys.exit(main(Path(sys.argv[1]).resolve(), Path(sys.argv[2]).resolve()))
