"""Read Zipper's method 12 Archive using Python's independent ZIP and BZip2 codecs."""
import sys
import zipfile
from pathlib import Path

archive, = Path(sys.argv[1]).rglob("*.zip")
with zipfile.ZipFile(archive) as source:
    files = source.infolist()
    assert sorted(Path(entry.filename).suffix for entry in files) == sorted(
        [".pdf", ".tiff", ".eml", ".jpg", ".docx", ".xlsx", ".dat", ".opt", ".json", ".json"] + [".txt"] * 6
    )
    for entry in files:
        assert entry.compress_type == zipfile.ZIP_BZIP2 and entry.extract_version == 46, entry
        data = source.read(entry)
        assert data, entry
        if entry.filename.endswith(".dat"):
            assert b"BZip2" in data, entry
