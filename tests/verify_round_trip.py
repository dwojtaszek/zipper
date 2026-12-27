#!/usr/bin/env python3
"""Independent checker for --check-export against a clean or damaged delivery.

Usage:
    python3 tests/verify_round_trip.py DIR [--expected-class CLASS] [--report PATH]
"""

from __future__ import annotations

import argparse
import json
import os
import shutil
import subprocess
import sys
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[1]


def require_zbarimg() -> str | None:
    found = shutil.which("zbarimg")
    if found:
        return found
    if os.getenv("GITHUB_ACTIONS") == "true" and sys.platform == "linux":
        raise SystemExit("Round-trip page identity checks require zbarimg on Linux CI")
    print("[ SKIP ] zbarimg is not installed; page QR identities were not independently decoded")
    return None


def decode_pages(delivery: Path, zbarimg: str, verified: set[bytes] | None = None) -> None:
    images = sorted((delivery / "IMAGES").rglob("*.tif")) if (delivery / "IMAGES").is_dir() else []
    unread = 0
    for image in images:
        # Only the small seeded matrix shares verified bytes across its copies.
        if verified is not None:
            data = image.read_bytes()
            if data in verified:
                continue
        result = subprocess.run(
            [zbarimg, "--raw", "-q", str(image)],
            check=False,
            capture_output=True,
            text=True,
        )
        payload = (result.stdout or "").strip()
        if result.returncode != 0 or not payload.startswith("ZPR1/"):
            unread += 1
            print(f"unread QR: {image}")
        elif verified is not None:
            verified.add(data)
    if unread:
        raise SystemExit(f"{unread} page image(s) had no readable ZPR1 payload")


def zipper_cmd() -> list[str]:
    env_bin = os.environ.get("ZIPPER_EXECUTABLE")
    if env_bin:
        return [env_bin]
    helper_bin = os.environ.get("_ZIPPER_BIN")
    if helper_bin:
        return [helper_bin]
    return ["dotnet", "run", "-c", "Release", "--project", str(REPO_ROOT / "src" / "Zipper.csproj"), "--"]


def run_check(delivery: Path, report_path: Path) -> dict:
    cmd = zipper_cmd() + ["--check-export", str(delivery), "--output", str(report_path)]
    result = subprocess.run(cmd, check=False, capture_output=True, text=True)
    if not report_path.is_file():
        raise SystemExit(
            f"--check-export wrote no report (exit={result.returncode})\n"
            f"stdout={result.stdout}\nstderr={result.stderr}"
        )
    return json.loads(report_path.read_text(encoding="utf-8"))


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("delivery", type=Path)
    parser.add_argument("--expected-class")
    parser.add_argument("--report", type=Path)
    parser.add_argument("--skip-zbar", action="store_true")
    args = parser.parse_args()
    delivery = args.delivery.resolve()
    if not delivery.is_dir():
        print(f"delivery is not a directory: {delivery}", file=sys.stderr)
        return 1

    report_path = args.report or (delivery / "check-export-report.json")
    return verify_report(delivery, report_path, args.expected_class,
                         None if args.skip_zbar else require_zbarimg())


def verify_report(delivery: Path, report_path: Path, expected_class: str | None,
                  zbarimg: str | None, verified: set[bytes] | None = None) -> int:
    if zbarimg and expected_class not in {"page-image-swapped", "native-deleted"}:
        decode_pages(delivery, zbarimg, verified)
    report = run_check(delivery, report_path)
    findings = report.get("findings") or []
    classes = [item.get("class") for item in findings]
    errors = [item for item in findings if item.get("severity") == "error"]
    unverified = [item for item in findings if item.get("severity") == "unverified"]

    if expected_class:
        if expected_class not in classes:
            print(f"expected class {expected_class}, findings={classes}", file=sys.stderr)
            return 1
        if report.get("status") == "passed":
            print("damaged delivery reported passed", file=sys.stderr)
            return 1
        print(f"✓ {expected_class} named in {report_path}")
        return 0

    if errors or unverified or report.get("status") != "passed":
        print(f"clean delivery failed: status={report.get('status')} findings={classes}", file=sys.stderr)
        return 1
    print(f"✓ clean delivery passed ({report_path})")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
