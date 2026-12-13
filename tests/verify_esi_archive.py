"""REQ-260: independently verify the native reader and the auditor's dispositions."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import zipfile


def find_reader():
    for name in ("7z", "7zz"):
        reader = shutil.which(name)
        if reader:
            return reader
    if os.name == "nt":
        for key in ("ProgramFiles", "ProgramFiles(x86)"):
            if key in os.environ:
                candidate = Path(os.environ[key], "7-Zip", "7z.exe")
                if candidate.is_file():
                    return str(candidate)
    raise SystemExit("REQ-260 needs an installed 7z or 7zz to prove native verification")


def audit(directory, expected_exit, disposition, codes):
    result = subprocess.run(
        [*sys.argv[1:], "--audit-production", str(directory), "--esi-protocol", "sec-2026"],
        capture_output=True, timeout=60, check=False,
    )
    report = json.loads(result.stdout)
    if (result.returncode != expected_exit
            or report["protocolId"] != "sec-2026"
            or not all(isinstance(report[field], dict) for field in ("checkedFileCounts", "checkedLoadFileRowCounts", "aggregateCounts"))
            or report["warningCount"] != 0
            or report["status"] != ("failed" if codes else "passed")
            or report["checks"]["archive-7zip"] != disposition
            or report["errorCount"] != len(codes)
            or [item["code"] for item in report["findings"]] != codes):
        raise SystemExit(f"Expected {disposition}, got {result.returncode}: {report} {result.stderr!r}")
    print(f"REQ-260 archive-7zip={disposition} exit={result.returncode}")


with tempfile.TemporaryDirectory() as temp:
    valid = Path(temp, "valid", "delivery.zip")
    damaged = Path(temp, "damaged", "delivery.zip")
    valid.parent.mkdir()
    damaged.parent.mkdir()
    with zipfile.ZipFile(valid, "w") as archive:
        archive.writestr("DOC001.txt", b"original")
    damaged.write_bytes(valid.read_bytes().replace(b"original", b"modified"))
    reader = find_reader()
    print(f"REQ-260 testing with {reader}")
    subprocess.run([reader, "t", str(valid)], stdout=subprocess.DEVNULL, check=True, timeout=15)
    audit(valid.parent, 0, "checked", [])
    audit(damaged.parent, 1, "failed", ["ESI_7ZIP_VERIFY"])
