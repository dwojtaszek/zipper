# Raw intake compatibility matrix

Version 1, for Raw Matter content revision 1. A row is `verified` only when a program other than Zipper's own writer opened the output and the result was observed. `untested` means nobody has run it. Nothing here is inferred from a local unzip. All observations are from one Linux x64 host.

## Local readers (Gate A)

| Workflow or format | Status | Observed | Rerun |
|---|---|---|---|
| ZIP, up to 1,000,000 entries and past 4 GiB | verified | Python `testzip` and `unzip -t` passed; 510,188 entries start past 4 GiB | `--compression store --count 1000000`, then `unzip -tq` |
| DOCX, XLSX, PPTX, ODT, ODS, ODP | verified (LibreOffice 26.8 only) | Converted without errors; the forecast recalculates to USD 92,000 | `soffice --headless --convert-to pdf` or `csv` |
| PDF, Latin and East Asian text | verified (`pdftotext` only) | Text extracts, including a Japanese paragraph. Rendering was not reviewed for all scripts | `pdftotext -layout` |
| PST, 500 messages per store | verified (libpff only) | Read back during the writer probe | [tests/raw-pst/README.md](../tests/raw-pst/README.md) |
| DOC, XLS, PPT | untested | LibreOffice writes them; no separate reader has checked them | |
| EML | untested | Checked by Zipper's tests only, no mail client | |
| RSMF 2.0 | untested | Checked by Zipper's tests only, no viewer | |
| Desktop Outlook, PowerPoint, Word, Excel | untested | | |
| Windows and macOS extraction | untested | | |
| Blind human investigation | untested | Kit: [trial.md](raw-collections/trial.md) | |
| Fluent review of localized evidence | untested | Wording is AI-drafted | |

## Processing platforms (Gate B)

No test tenant or licence has been available.

| Workflow | Status |
|---|---|
| Unstructured raw intake, deduplication off | untested |
| Unstructured raw intake, Global and Custodian deduplication | untested |
| Path-based multi-custodian native upload | untested |
| Directory-mapped compliance intake (needs tenant alias remapping first) | untested |

For each run record the platform build, processing settings, deduplication scope, processing time zone, selected paths and warnings, with discovered, published and exception counts kept apart. Use synthetic files and disposable matters only, and keep credentials out of CI.
