"""Verify the native runners' existing rejection calls in one pass."""
import os
from pathlib import Path
import sys

# Lower layers own rule permutations. Here the first error identifies the rule
# that actually stopped dispatch. Every case must leave the output untouched.
ERRORS = {
    # CliPipelineTests
    "--loadfile-only + --include-load-file": "--loadfile-only conflicts with --include-load-file",
    "--loadfile-only + --target-zip-size": "--loadfile-only conflicts with --target-zip-size",
    "--chaos-mode without --loadfile-only or native type": "--chaos-mode requires --loadfile-only",
    "--chaos-mode with cross-format scenario in Standard mode": "--chaos-scenario does not apply to email",
    "--production-set + --chaos-mode without cross-format scenario or native type":
        "--chaos-mode with --production-set requires a cross-format chaos scenario",
    "--chaos-amount without --chaos-mode": "--chaos-amount requires --chaos-mode",
    "--chaos-types without --chaos-mode": "--chaos-types requires --chaos-mode",
    # CrossCuttingRulesTests
    "--production-set + --loadfile-only": "--production-set conflicts with --loadfile-only",
    "--production-set without --bates-prefix": "--production-set requires --bates-prefix",
    "--target-zip-size without --count": "--count is required",
    # ChaosModuleTests and ProductionModuleTests
    "--chaos-scenario + --chaos-types": "--chaos-scenario conflicts with --chaos-types",
    "--chaos-scenario without --chaos-mode": "--chaos-scenario requires --chaos-mode",
    "--production-zip without --production-set": "--production-zip requires --production-set",
    "--volume-size without --production-set": "--volume-size requires --production-set",
    # HashModuleTests and Loadfile-Only mode validation
    "invalid --hash-mode": "Invalid --hash-mode 'invalid'",
    "--hash-algorithms without --hash-mode": "--hash-algorithms requires --hash-mode",
    "invalid --hash-algorithms": "Invalid hash algorithm 'sha512'",
    "--hash-mode actual + --loadfile-only": "--hash-mode actual is not supported with --loadfile-only",
}


def verify(case):
    expected = "Error: " + ERRORS[case.name]
    status = (case / "status").read_text().strip()
    stderr = (case / "stderr").read_text(errors="replace")
    stdout = (case / "stdout").read_bytes()
    crashed = any(marker in stderr.casefold() for marker in ("unhandled exception", "nullreferenceexception", "exception:"))
    if (status != "1" or stdout or not stderr.startswith(expected)
            or crashed):
        raise ValueError(f"{case.name}: expected exit 1 and stderr {expected!r}, got {status}, {stdout!r}, {stderr!r}")
    output = case / "out"
    sentinel = output / "sentinel.txt"
    if ({entry.name for entry in case.iterdir()} != {"status", "stdout", "stderr", "out"}
            or output.is_symlink() or sentinel.is_symlink() or set(output.iterdir()) != {sentinel}
            or sentinel.read_bytes() != b"sentinel" + os.linesep.encode()):
        raise ValueError(f"{case.name}: unexpected output or changed sentinel")


def verify_all(root):
    difference = {case.name for case in root.iterdir()} ^ ERRORS.keys()
    if difference:
        raise ValueError(f"Missing or unexpected rejection cases: {sorted(difference)}")
    for name in ERRORS:
        verify(root / name)
        print(f"[ INFO ] PASS: {name}")


if __name__ == "__main__":
    verify_all(Path(sys.argv[1]))
