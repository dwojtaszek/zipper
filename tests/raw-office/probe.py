"""Linux-only #1848 feasibility probe for generated documents, never user files."""

import os
import resource
from datetime import datetime
import shutil
import signal
import subprocess
import sys
import tempfile
import time
from pathlib import Path

import olefile

FORMATS = {
    "doc": ("swriter", "MS Word 97", "WordDocument"),
    "xls": ("scalc", "MS Excel 97", "Workbook"),
    "ppt": ("simpress", "MS PowerPoint 97", "PowerPoint Document"),
}
TITLE = "R17 Łódź 東京 한국"


def worker(root):
    import uno
    from com.sun.star.beans import PropertyValue
    from com.sun.star.connection import NoConnectException
    from com.sun.star.document.MacroExecMode import NEVER_EXECUTE
    from com.sun.star.document.UpdateDocMode import NO_UPDATE
    from com.sun.star.awt import Point, Size
    from com.sun.star.util import DateTime

    pipe = "pipe,name=zipper-" + root.parent.name + ";urp;"
    office = subprocess.Popen(
        [
            "soffice",
            "-env:UserInstallation=" + (root / "profile").as_uri(),
            "--headless",
            "--norestore",
            "--nodefault",
            "--nofirststartwizard",
            "--accept=" + pipe + "StarOffice.ComponentContext",
        ],
        cwd=root,
    )
    local = uno.getComponentContext()
    resolver = local.ServiceManager.createInstanceWithContext(
        "com.sun.star.bridge.UnoUrlResolver", local
    )
    while True:
        if office.poll() is not None:
            raise RuntimeError(
                f"LibreOffice exited before connection: {office.returncode}"
            )
        try:
            ctx = resolver.resolve("uno:" + pipe + "StarOffice.ComponentContext")
            break
        except NoConnectException:
            time.sleep(0.1)
    desktop = ctx.ServiceManager.createInstanceWithContext(
        "com.sun.star.frame.Desktop", ctx
    )
    options = tuple(
        PropertyValue(Name=k, Value=v)
        for k, v in (
            ("Hidden", True),
            ("MacroExecutionMode", NEVER_EXECUTE),
            ("UpdateDocMode", NO_UPDATE),
        )
    )
    for ext, (factory, export, _) in FORMATS.items():
        start = time.monotonic()
        path = root / ("renewal." + ext)
        doc = desktop.loadComponentFromURL(
            "private:factory/" + factory, "_blank", 0, options
        )
        try:
            if ext == "doc":
                doc.Text.String = TITLE
            elif ext == "xls":
                sheet = doc.Sheets[0]
                sheet.getCellRangeByName("A1:C1").setDataArray(
                    ((TITLE, 100000.0, 0.08),)
                )
                sheet.getCellRangeByName("D1").Formula = "=B1*(1-C1)"
            else:
                slide = doc.DrawPages[0]
                shape = doc.createInstance("com.sun.star.drawing.TextShape")
                shape.Position = Point(1000, 1000)
                shape.Size = Size(18000, 3000)
                slide.add(shape)
                shape.String = TITLE
            props = doc.DocumentProperties
            props.Author = "Maya Chen"
            props.CreationDate = DateTime(
                Year=2024, Month=3, Day=8, Hours=9, IsUTC=True
            )
            props.ModificationDate = DateTime(
                Year=2024, Month=3, Day=15, Hours=10, IsUTC=True
            )
            # A dirty document replaces the evidence modification date with export time.
            doc.setModified(False)
            doc.storeToURL(
                path.as_uri(), (PropertyValue(Name="FilterName", Value=export),)
            )
        finally:
            doc.close(True)
        copy = desktop.loadComponentFromURL(path.as_uri(), "_blank", 0, options)
        if copy is None:
            raise ValueError(f"{ext} reopen failed")
        try:
            if ext == "doc":
                text = copy.Text.String
            elif ext == "xls":
                sheet = copy.Sheets[0]
                text = sheet.getCellRangeByName("A1").String
                total = sheet.getCellRangeByName("D1")
                if not total.Formula.startswith("=") or total.Value != 92000:
                    raise ValueError("lost XLS formula or cached result")
                sheet.getCellRangeByName("C1").Value = 0.12
                copy.calculateAll()
                if total.Value != 88000:
                    raise ValueError("XLS failed recalculation")
                copy.setModified(False)
            else:
                text = "\n".join(
                    shape.String
                    for shape in copy.DrawPages[0]
                    if hasattr(shape, "String")
                )
            if TITLE not in text:
                raise ValueError(f"{ext} lost text: {text!r}")
        finally:
            copy.close(True)
        print(f"{ext} export and reopen {time.monotonic() - start:.3f}s")
    desktop.terminate()
    if office.wait(timeout=10):
        raise RuntimeError("LibreOffice failed on exit")
    print(
        "Office child peak RSS KiB",
        resource.getrusage(resource.RUSAGE_CHILDREN).ru_maxrss,
    )


def run():
    if not shutil.which("soffice"):
        raise SystemExit(
            "DOC/XLS/PPT require LibreOffice with Writer, Calc and Impress"
        )
    with tempfile.TemporaryDirectory(prefix="raw-office-") as tmp:
        root = Path(tmp)
        job = root / "job"
        proc = subprocess.Popen(
            [sys.executable, str(Path(__file__).resolve()), "--worker"],
            cwd=root,
            start_new_session=True,
            env=dict(
                os.environ,
                TMPDIR=tmp,
                HOME=tmp,
                TZ="UTC",
                SAL_USE_VCLPLUGIN="svp",
            ),
        )
        try:
            if proc.wait(timeout=60):
                raise RuntimeError("Office worker failed")
        finally:
            try:
                os.killpg(proc.pid, signal.SIGKILL)
            except ProcessLookupError:
                pass
            proc.wait()
        for ext, (_, _, stream) in FORMATS.items():
            path = job / ("renewal." + ext)
            with olefile.OleFileIO(str(path)) as ole:
                if not ole.exists(stream) or not ole.get_size(stream):
                    raise ValueError(f"missing {stream}")
                if TITLE.encode("utf-16le") not in ole.openstream(stream).read():
                    raise ValueError(f"{ext} missing UTF-16 title in {stream}")
                meta = ole.get_metadata()
                if (meta.author, meta.create_time, meta.last_saved_time) != (
                    b"Maya Chen",
                    datetime(2024, 3, 8, 9),
                    datetime(2024, 3, 15, 10),
                ):
                    raise ValueError(
                        f"{ext} wrong author or evidence time: {meta.author}, {meta.create_time}, {meta.last_saved_time}"
                    )
                print(
                    ext,
                    path.stat().st_size,
                    stream,
                    meta.author,
                    meta.create_time,
                    meta.last_saved_time,
                )


if __name__ == "__main__":
    if sys.argv[1:] == ["--worker"]:
        job = Path.cwd() / "job"
        job.mkdir()
        worker(job)
    else:
        run()
