# Linux legacy Office feasibility probe (#1848)

Requires LibreOffice with Writer, Calc, Impress and Python UNO bindings. Use a disposable Python environment with access to the system UNO bindings. No Office dependency is added to Zipper.

```sh
python3 -m venv --system-site-packages /tmp/zipper-uno
/tmp/zipper-uno/bin/python -m pip install olefile==0.47
soffice --version
/tmp/zipper-uno/bin/python tests/raw-office/probe.py
```

The supervisor gives one worker a private profile, temporary directory, local UNO pipe and 60-second deadline. It creates its own data, never opens supplied documents, and disables macros and link updates. Writer, Calc and Impress share the same process. Each exported file must reopen. The spreadsheet must recalculate from 92,000 to 88,000 when the discount changes. An independent olefile reader then verifies the named stream, UTF-16 title, author and both UTC evidence times. Run two copies concurrently to check profile isolation.

## Linux observations

With LibreOffice 26.8.3.1 and Python 3.14, two simultaneous jobs passed. Peak child RSS was 392,588 and 393,348 KiB. Timings below include document preparation, export and reopen, excluding worker startup. These are tiny fixture measurements.

| Format | Required stream | Bytes | Seconds across both jobs |
|---|---|---:|---:|
| DOC | WordDocument | 9,216 | 0.183–0.183 |
| XLS | Workbook | 5,632 | 0.099–0.100 |
| PPT | PowerPoint Document | 459,264 | 0.187–0.190 |

The initial dirty-document export overwrote the specified modification date with conversion time in all three formats. Clearing the modified flag after setting metadata preserved 2024-03-08 09:00 UTC creation and 2024-03-15 10:00 UTC last save. Remove that one call to reproduce the failure on this version.

Native Windows and macOS execution, a second Office client, POI or Tika extraction, speaker notes, production cancellation, resource peaks during batches, and other LibreOffice versions still require evidence. This probe does not select production pool limits.

## Interruption controls on Linux

Run `/tmp/zipper-uno/bin/python tests/raw-office/probe.py --interruptions`
under the same conditions as the normal probe. The worker pauses in the
UNO output stream after writing the first nonempty DOC chunk. The XLS
and PPT jobs are still pending. The supervisor checks the private profile,
process group and partial output before each fault.

With LibreOffice 26.8.3.1 the worker kill, supervisor SIGINT and timed wait
each started with three processes and one partial DOC. All three groups
disappeared from /proc, including unreaped children, and each temporary
directory was removed. A subsequent normal run reopened all three formats.
This covers the isolated Linux supervisor. Production queue cancellation,
publication rollback and native Windows and macOS cleanup remain open.
