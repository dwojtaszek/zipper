"""Read Zipper's method 12 Archive using Python's independent ZIP and BZip2 codecs."""
import csv
import io
import sys
import zipfile
from pathlib import Path, PurePosixPath

archive, = Path(sys.argv[1]).rglob("*.zip")
with zipfile.ZipFile(archive) as source:
    files = source.infolist()
    if sorted(Path(entry.filename).suffix for entry in files) != sorted(
        [".pdf", ".tiff", ".eml", ".jpg", ".docx", ".xlsx", ".dat", ".opt", ".json", ".json"] + [".txt"] * 6
    ):
        raise ValueError("Unexpected BZip2 delivery inventory")
    for entry in files:
        if entry.compress_type != zipfile.ZIP_BZIP2 or entry.extract_version != 46:
            raise ValueError(f"Unexpected compression: {entry}")
        data = source.read(entry)
        if not data:
            raise ValueError(f"Empty entry: {entry}")
        if entry.filename.endswith(".dat"):
            if b"BZip2" not in data:
                raise ValueError("Missing compression metadata")
            rows = list(csv.DictReader(io.StringIO(data.decode("utf-8-sig")), delimiter="\x14", quotechar="þ"))
            paths = [row[key] for row in rows for key in ("File Path", "Extracted Text")]
            expected = {item.filename for item in files if item.filename.startswith("folder_")}
            if len(rows) != 6 or len(set(paths)) != 12 or set(paths) != expected:
                raise ValueError("DAT references do not match Native Files and extracted text")
            for row in rows:
                native = PurePosixPath(row["File Path"])
                if native.suffix == ".txt" or native.with_suffix(".txt").as_posix() != row["Extracted Text"]:
                    raise ValueError(f"Wrong extracted text for {native}")
