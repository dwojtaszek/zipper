# Raw Collection guide

A Raw Collection is one synthetic, unprocessed intake ZIP. It holds native files in one folder per Custodian and nothing else: no Load File, no Bates numbers, no extracted text, no answer key. Everything in it is fictional. The wording was drafted with AI assistance and no fluent or legal reviewer has checked it.

## Quick start

```sh
zipper --raw-matter corporate-discovery --count 9 --custodian-count 4 --seed 42 --attachment-rate 100 \
  --types eml:1,docx:1,xlsx:1,pptx:1,odt:1,ods:1,odp:1,pdf:1,rsmf:1 --output-path intake
```

The result is `intake/raw_corporate-discovery_42.zip`. Upload only that file. The run prints its Seed; the same Seed, options and Zipper version give the same files. Without `--seed` a Seed is chosen and printed.

`--output-path` must be inside the working directory. An existing archive is never overwritten.

Add `--explain-request` to see the plan (counts per type and Custodian, languages, time zones, gaps) without writing anything.

[Examples with a directory tree and duplicate behaviour](../advanced-guide.md#raw-collection-examples).

## Matters

| Matter | What an investigator can work out |
|---|---|
| `corporate-discovery` | A renewal discount that was drafted at 12% and approved at 8% |
| `criminal-prosecution` | How much of an invoice the records leave unsupported, and a corrected payment date |
| `drug-discovery` | How much of a milestone budget was deferred after a late review |

## Counts

`--count` is the number of Loose Files (1 to 1,000,000). A processor reports more items than that, because it opens containers: a PST holds 500 messages, an RSMF Bundle 50 events, and mail carries attachments. Attachments are copies of Loose Files and do not raise the count.

`--custodian-count` takes 1 to 1,000 Custodians (default 1). `--folders` is the shorthand with a 1 to 100 range. When there are more Custodians than files, the extra folders stay empty.

`--types` sets weights: `eml`, `pst`, `docx`, `xlsx`, `pptx`, `odt`, `ods`, `odp`, `pdf`, `rsmf`, and `doc`, `xls`, `ppt`. The last three need LibreOffice on the machine. A small request can have no room for some of the story; the run then names the evidence it left out.

## Mail and chat

`--attachment-rate` (default 0) controls enclosures. `--with-threading` adds `In-Reply-To` and `References`. `--mime-realism standard` adds `multipart/alternative` and quoted-printable text. `non-rfc` and `full` are rejected, because native mail must be well formed.

Seven RSMF Bundles in a row cover Enterprise Channels, Workspace Spaces, Team Messaging, Mobile SMS/MMS, Mobile Rich Messaging, a general AI assistant and a document review AI assistant.

## Languages and time zones

```sh
zipper --raw-matter corporate-discovery --count 56 --custodian-count 4 --seed 42 \
  --types eml:4,rsmf:3,docx:2,odt:2,ods:2,odp:2,pptx:2,xlsx:2 \
  --languages de:25%,ja:15%,zh-Hans:10% --mixed-language-rate 25 --timezones auto --output-path multilingual
```

`--languages` takes counts (`ja:4`), percentages (`de:25%`) or both. The rest is `--default-language` (default `en`). Supported: `en`, `bg`, `bn`, `cs`, `da`, `de`, `el`, `es`, `fi`, `fr`, `hi`, `hu`, `id`, `it`, `ja`, `ko`, `ms`, `nl`, `no`, `pl`, `pt`, `ro`, `ru`, `sv`, `ta`, `th`, `tr`, `uk`, `vi`, `zh-Hans`, `zh-Hant`.

`--timezone` sets the reporting calendar (IANA name, `UTC` or `+05:30`). `--timezones` sets the display zone of each Custodian (`zone:quota,...` or `auto`).

## Date ranges and gaps

```sh
zipper --raw-matter corporate-discovery --count 300 --custodian-count 3 --type eml --seed 42 \
  --timezone America/New_York --start-date 2024-03-01 --end-date 2024-03-30 \
  --custodian-gap 1:2024-03-09..2024-03-14 --output-path march --expected-gap-report march-report.json
```

Custodian 1 has no evidence on six days; the others cover all thirty. A day is a civil day in the reporting zone. Sent mail counts on its `Date`, received mail on its top `Received` header.

A gap rule is `OWNER[/mail|chat|documents]:FROM..TO`, or `random=N%` or `block=N%` in place of the dates. `OWNER` is a number or `all`. The request fails before writing when there are too few files to cover the other days.

The report is the planner's prediction, for the person running the test. Keep it away from the reviewer. It must be outside `--output-path`.

## Rejected combinations

Options that belong to processed deliveries are rejected, for example `--target-zip-size`, `--production-set` or a Load File option. Remove the option; use `--count` to set the size.

## Large runs

One million files for 1,000 Custodians took 348 seconds, used 598 MB of memory and gave a 3.8 GB archive on a 12-core Linux host (default types, English). The same for one Custodian took 238 seconds, 528 MB and 3.3 GB. With `--attachment-rate 100` and 1,000 Custodians it took 315 seconds, 611 MB and 4.5 GB. Allow free disk space for the whole archive.

### Independent readback

Build `dotnet build src/Zipper.csproj -c Release` first. On Linux with libarchive and uv, run `uv run tests/raw-collections/readback.py pilot` for 30,000 files or replace `pilot` with `million` for both full runs. Allow at least 6 GB free. Each run creates a temporary collection and disk-backed path index under the current directory, reads every member and removes both afterward.

Seed 42, corporate matter, default mix on Linux, 2027-01-02:

| Custodians | Loose Files | PST messages | Chat events | Generate | Generate and verify |
|---:|---:|---:|---:|---:|---:|
| 1 | 1,000,000 | 500 | 6,456,450 | 162.1 s | 391.0 s |
| 1,000 | 1,000,000 | 500,000 | 6,450,000 | 210.8 s | 456.9 s |

The scale check reads PST bodies with libpff, checks chat relationships and media, and checks mail headers, Office archive integrity and PDF boundaries. It does not render a million documents.

For the smaller external-reader lane, dispatch `acceptance-weekly.yml` with `raw_only` enabled on the desired ref. It runs Raw Collection and path tests on Linux, Windows and macOS, without publishing a release. Linux also exercises a file-size limit and retry, then generates 56 files for each matter. It uses LibreOffice, Poppler, Apache Tika, libpff and the [RSMF 2.0.0 schema](https://github.com/relativitydev/rsmf-validator-samples/blob/c717cd322264b46115d27d034a6107c8c91043d8/RSMFManifestSchema/rsmf_schema_2_0_0.json). Text checks detect empty extraction and replacement characters, not semantic translation errors.

## Not verified

The Raw Collection test suite passes on Windows and macOS CI runners (Linux also runs the external-reader lane), but no external processing platform or desktop mail client has opened these collections yet.
