# Zipper Advanced CLI & Reference Guide

This reference guide covers output directory structure visualizers, format comparison matrices, common use case recipes, custom column profile authoring, advanced flags, delimiter configurations, Chaos Engine usage, Production Set comparisons, and audit schema details.

---

## 1. Output Directory Structure Visualizers

Zipper operates in three distinct generation modes, each producing a specific output layout on disk.

### Standard Mode (`Archive + Load File`)
Generates a `.zip` file containing native files distributed across subfolders, accompanied by a root Load File (`.dat`, `.opt`, `.csv`, `.xml`, or `concordance`).

```text
<output-path>/
├── archive_20260731_120000.zip
│   ├── folder_001/
│   │   ├── 00000001.pdf
│   │   └── 00000003.pdf
│   └── folder_002/
│       ├── 00000002.pdf
│       └── 00000004.pdf
└── archive_20260731_120000.dat  (Load File)
```

### Production Set Mode (`Volume Layout`)
Generates a structured e-discovery Production Set with volume folders, single-page image renders (`.tif`), extracted text (`.txt`), native files, DAT/OPT load files, and a JSON manifest.

```text
<output-path>/
└── PRODUCTION_20260731_120000/
    ├── DATA/
    │   ├── loadfile.dat                 (Standard Production DAT)
    │   ├── loadfile.opt                 (Opticon Page-Level Image Load File)
    │   ├── loadfile_properties.json     (DAT Audit File)
    │   └── loadfile.opt_properties.json (OPT Audit File)
    ├── IMAGES/
    │   └── VOL001/
    │       ├── CLIENT00100000001.tif
    │       └── CLIENT00100000002.tif
    ├── NATIVES/
    │   └── VOL001/
    │       ├── CLIENT00100000001.pdf
    │       └── CLIENT00100000002.pdf
    ├── TEXT/                           (Present when --with-text is enabled)
    │   └── VOL001/
    │       ├── CLIENT00100000001.txt
    │       └── CLIENT00100000002.txt
    ├── _manifest.json                  (Production Set Manifest)
    └── _validation_report.json          (Self-Validation Summary)
```

#### Reading `_validation_report.json`

`checkedFileCounts` reports how many file references the validator **examined**, by kind. For `native`, `text`, and `image` the unit is a reference examined — not a distinct file, and not a file that was found:

- `image` is the sum of the DAT Load File's `IMAGE_PATH` references (one per DAT row: one per Native File, plus one per Attachment family child under `--with-families`) and the OPT Load File's image references (one record per page). For a single-page Native File, and for every non-TIFF File Type, both Load Files name the **same** file, so it is counted twice. Only a multipage TIFF makes the two diverge, and there the DAT's base path is resolved through the page-one fallback rather than existing literally.
- `native` and `text` are DAT-only. `native` reports `0` when `--withheld-native-policy replace-with-placeholder` skips native path validation, and also when `--withheld-native-policy omit-native-path` leaves `NATIVE_PATH` empty. `text` is still counted under the placeholder policy, which skips only the native path.
- Redacted Image and Redacted Text references are examined but counted in no key (REQ-149).
- `dat` and `opt` report whether that Load File was present (1 or 0), not how many rows it holds — record counts live in `checkedLoadFileRowCounts`, where `dat` includes its header row and `opt` has none, so the two differ by one for equal record counts.

To count distinct image files, do not use `image`; resolve the Load File paths instead.

### Loadfile-Only Mode (`Standalone Metadata`)
Generates metadata or image-referencing load files directly to disk without creating native files or zip archives.

```text
<output-path>/
├── loadfile_20260731_120000.dat
└── loadfile_20260731_120000_properties.json  (Audit File)
```

---

## 2. Load File Format Comparison Matrix

| Format | File Extension | Column Delimiter | Quote Delimiter | Multi-Value Separator | Image Referencing | E-Discovery Standards |
|--------|---------------|------------------|-----------------|----------------------|-------------------|----------------------|
| `dat` | `.dat` | ASCII 20 (`\x14`) | ASCII 254 (`þ`) | `;` | Document-level | Standard Metadata Export |
| `opt` | `.opt` | Comma (`,`) | None | N/A | Single/Multi-page TIFF/JPG | Page-Level Image Import |
| `csv` | `.csv` | Comma (`,`) | Double-quote (`"`) | `;` | Document-level | RFC 4180 Escaped CSV |
| `edrm-xml` | `.xml` | XML Tags | N/A | `<Value>` Elements | Full Tag & File Map | EDRM Schema v1.2 XML |
| `concordance` | `.dat` | ASCII 20 (`\x14`) | ASCII 254 (`þ`) | `;` | Document-level | Quote-wrapped Database Import |

---

## 3. Common Use Case Recipes

### Recipe A: Synthetic Production Export for Review Ingestion Testing
Generate a 50,000-document legal production with Bates prefixes `CASE2026`, extracted text, and volume directories:

```bash
zipper --production-set --bates-prefix "CASE2026" --count 50000 --output-path ./prod_export --with-text --volume-size 5000
```

### Recipe B: Ingestion Anomaly & Error Resiliency Testing
Inject 5% deliberate structural anomalies into a 100,000-record DAT Load File to test ingestion parser error handling:

```bash
zipper --loadfile-only --count 100000 --output-path ./chaos_ingest --chaos-mode --chaos-amount "5%" --seed 42
```

### Recipe C: Email & Attachment Family Simulation
Generate 10,000 **Email** Native Files with a 30% **Attachment Rate** and parent-child **Attachment** relationship **Metadata** columns (`BEGATTACH`, `ENDATTACH`, `PARENTDOCID`):

```bash
zipper --type eml --count 10000 --output-path ./email_families --attachment-rate 30 --with-families --with-metadata
```

### Recipe D: File Type Mix Archive Export
Generate an **Archive** with a **File Type Mix** (60% PDF, 20% Email, 10% TIFF, 10% XLSX) of **Native Files**, with no `--with-metadata` — the **Metadata** columns present are the Email-intrinsic ones, because the mix includes **Email** (see REQ-001):

```bash
zipper --types "pdf:60,eml:20,tiff:10,xlsx:10" --count 20000 --output-path ./mixed_archive
```

### Recipe E: Single-File-Type Column Profile Generation
Generate an **Archive** of single-File-Type **Native Files** (PDF) with a litigation **Column Profile** and extracted text **Metadata**:

```bash
zipper --type pdf --count 20000 --output-path ./litigation_archive --column-profile litigation --with-text
```

---

## 4. Custom Column Profile Authoring Guide

You can define custom JSON **Column Profiles** to generate domain-specific **Metadata** with up to 200 columns. Custom profiles must be saved within your working directory.

### Example Custom Profile (`custom-profile.json`)

```json
{
  "name": "custom-ediscovery",
  "description": "Custom review metadata profile with tailored date ranges and custodians",
  "version": "1.0",
  "fieldNamingConvention": "UPPERCASE",
  "settings": {
    "emptyValuePercentage": 0,
    "dateFormat": "yyyy-MM-dd"
  },
  "dataSources": {
    "custodians": {
      "count": 10,
      "distribution": "uniform",
      "prefix": "Custodian_"
    },
    "confidentiality": {
      "values": [
        "Public",
        "Confidential",
        "Highly Confidential",
        "Restricted"
      ]
    }
  },
  "columns": [
    {
      "name": "CONTROL_NUMBER",
      "type": "identifier",
      "required": true
    },
    {
      "name": "CUSTODIAN",
      "type": "text",
      "dataSource": "custodians"
    },
    {
      "name": "DOCUMENT_DATE",
      "type": "date",
      "dateRange": {
        "min": "2020-01-01",
        "max": "2026-12-31"
      }
    },
    {
      "name": "CONFIDENTIALITY",
      "type": "coded",
      "dataSource": "confidentiality"
    },
    {
      "name": "FILE_SIZE_BYTES",
      "type": "number",
      "range": {
        "min": 1024,
        "max": 10485760
      }
    },
    {
      "name": "REVIEW_NOTES",
      "type": "longtext"
    }
  ]
}
```

### Usage:
```bash
zipper --type pdf --count 1000 --output-path ./custom_output --column-profile ./custom-profile.json
```

---

## 5. Advanced CLI Options

### Loadfile-Only Mode

Generate standalone Load Files directly to disk without creating Archives or Native Files.

```bash
# Generate standalone DAT Load File
zipper --loadfile-only --count 100000 --output-path ./dat_only

# Generate standalone OPT Load File in Opticon format
zipper --loadfile-only --loadfile-format opt --count 50000 --output-path ./opt_only
```

- `--loadfile-only`: Enables standalone Load File generation. Conflicts with `--target-zip-size` and `--include-load-file`.
- `--eol <CRLF|LF|CR>`: Set line endings for Loadfile-Only and Production Set modes (defaults to `CRLF`).

---

### Delimiter Configuration & Modes

Zipper supports presets, old-style delimiter flags, and strict-prefix delimiter flags.

| Delimiter Type | Flag Example | Notes |
|----------------|--------------|-------|
| Delimiter Preset | `--dat-delimiters standard` (or `csv`) | DAT-only |
| Old-Style Flags | `--delimiter-column 20` | DAT-only |
| Strict-Prefix Flags | `--col-delim ascii:20`, `--quote-delim char:"`, `--quote-delim none` | Works in all modes; overrides presets/old-style flags |

Example custom delimiters:
```bash
zipper --loadfile-only --count 10000 --output-path ./custom_delims \
    --col-delim "char:|" --quote-delim "char:\"" --eol LF
```

---

### Column Profiles

Generate rich, configurable metadata schemas with up to 200 columns using built-in profiles or custom JSON configurations.

| Profile | Column Count | Use Case |
|---------|--------------|----------|
| `minimal` | 5 | Basic document tracking (DOCID, FILEPATH, CUSTODIAN, DATECREATED, FILESIZE) |
| `standard` | 24 | Standard e-discovery review fields |
| `litigation` | 48 | Litigation support with privilege, responsiveness, and hashes |
| `full` | 138 | Maximum metadata coverage |

Example usage:
```bash
zipper --type pdf --count 5000 --output-path ./litigation_data --column-profile litigation --with-text --seed 12345
```

---

### Archive Compression

`--compression` selects the ZIP compression method for every **Archive** the run produces — Standard mode, `--include-load-file`, and `--production-zip`. It defaults to `deflate`.

| Method | Status | Notes |
| --- | --- | --- |
| `store` | Supported | Method 0, no compression. Pairs with `--target-zip-size`: size pre-checks and padding use an uncompressed ratio of 1.0 rather than the default 50% (REQ-224). |
| `deflate` | Supported (default) | Method 8, standard DEFLATE. |
| `deflate64` | Not yet supported | Recognized, then rejected as lacking codec support (REQ-223). |
| `bzip2` | Supported | ZIP method 12. Use a reader with BZip2 support such as 7-Zip. |

Method names are matched case-insensitively. An unrecognized method fails validation with a non-zero exit code reporting the invalid value and listing the supported names (`store, deflate, bzip2`).

```bash
# Uncompressed Archive — Native Files are stored, not deflated
zipper --type pdf --count 1000 --output-path ./stored_archive --compression store

# Pair with a Target Zip Size; padding assumes a 1.0 ratio because nothing compresses
zipper --type pdf --count 1000 --output-path ./sized_archive \
    --compression store --target-zip-size 10MB

# Default is deflate, so this is equivalent to omitting the flag
zipper --type pdf --count 1000 --output-path ./deflated_archive --compression deflate

# Rejected: recognized but not yet supported
zipper --type pdf --count 1000 --output-path ./bad --compression deflate64
```

The Compression Method **Metadata** column (rendered as a `CompressionMethod` tag in EDRM-XML) reports the `--compression` setting. The setting itself is Archive-wide and is not gated on `--with-metadata`; whether the column is **included** follows REQ-001 — it is Email-intrinsic, so it appears whenever the **Archive** contains an **Email**, and for every other **File Type** only when `--with-metadata` is specified.

Two modes write no **Archive** at all, so the column there reports the requested setting rather than an applied one: **Loadfile-Only Mode**, and **Production Set** without `--production-zip`. In every mode that does write an Archive, the value is the method that was used.

---

### Chaos Engine

Inject deliberate structural and encoding anomalies into Load Files for ingestion testing. Single-format scenarios require `--loadfile-only` and a supported Load File Format. The coordinated `cross-format-desync` and `broken-families` scenarios work in Loadfile-Only Mode with both DAT and OPT selected, or in Production Set mode. Additional explicitly selected Load File Formats are generated normally without cross-format anomalies.

Each format has its own anomaly catalog — no format silently inherits the DAT arms. CSV uses RFC 4180 escaping lies (`csv-quote-escape`, `csv-embedded-newline`, `csv-bom`); Concordance uses its own delimiter conventions (`concordance-delimiter`, `concordance-quote-escape`); EDRM-XML gets structural document damage (`xml-unclosed-tag`, `xml-bad-entity`, `xml-encoding-lie`) applied inside the documented `XmlLoadFileWriter` carve-out rather than through the emitter.

DAT also supports `path-pointer`, `field-length`, `date-format`, `null-byte`, and `trailing-empties` for documented platform import failures. These record-level types are opt-in to preserve existing default output. `path-pointer` and `date-format` target the resolved DAT Columns; all five record-level types are audited with their affected Column. Use `realistic-import-failures` to enable them together.

OPT supports `opt-encoding`, which inserts UTF-8 BOM bytes at a record boundary; ANSI/Windows-1252 readers render them as mojibake. It is opt-in to preserve existing OPT chaos output and is enabled by the `full-chaos` scenario.

```bash
# Inject anomalies into 5% of records
zipper --loadfile-only --count 100000 --output-path ./chaos_test \
    --chaos-mode --chaos-amount "5%" --seed 42

# Exercise the OPT ANSI/UTF-8 encoding seam
zipper --loadfile-only --loadfile-format opt --encoding ANSI --count 100000 --output-path ./opt_encoding_test \
    --chaos-mode --chaos-types opt-encoding --chaos-amount "5%" --seed 42

# Predefined chaos scenario
zipper --loadfile-only --count 100000 --output-path ./platform_test \
    --chaos-mode --chaos-scenario structured-import-failures
# Documented platform import failures
zipper --loadfile-only --count 100000 --output-path ./realistic_import_failures \
    --chaos-mode --chaos-scenario realistic-import-failures --seed 42
# Parser-valid adversarial values and a header-only edge case
zipper --loadfile-only --count 100 --output-path ./adversarial-values \
    --chaos-mode --chaos-scenario adversarial-values --seed 42
zipper --loadfile-only --count 0 --output-path ./adversarial-values-header \
    --chaos-mode --chaos-scenario adversarial-values --seed 42
# RFC 4180 CSV escaping failures
zipper --loadfile-only --loadfile-format csv --count 100000 --output-path ./csv_escaping_failures \
    --chaos-mode --chaos-scenario csv-escaping-failures --seed 42
# Concordance delimiter and quote corruption
zipper --loadfile-only --loadfile-format concordance --count 100000 --output-path ./concordance_failures \
    --chaos-mode --chaos-scenario concordance-import-failures --seed 42
# EDRM-XML structural failures (inside the XmlLoadFileWriter carve-out)
zipper --loadfile-only --loadfile-format edrm-xml --count 10000 --output-path ./xml_failures \
    --chaos-mode --chaos-scenario edrm-xml-structural-failures --seed 42

# Realistic TIFF Native Files with a burned-in Bates endorsement band
zipper --type tiff --count 10 --tiff-pages 1-5 --with-tiff-realism \
    --bates-prefix PROD --output-path ./realistic_tiff

# Coordinate DAT and OPT anomalies in a Production Set
zipper --production-set --type tiff --tiff-pages 2-3 --count 1000 --output-path ./cross_format \
    --bates-prefix TEST --chaos-mode --chaos-scenario cross-format-desync --seed 42

# Exercise broken Document Family relationships
zipper --production-set --type eml --count 1000 --output-path ./broken_families \
    --bates-prefix TEST --with-families --attachment-rate 100 \
    --chaos-mode --chaos-scenario broken-families --seed 42
```

List available scenarios: `zipper --chaos-list`

---

### Production Set Comparison

Compare Production Set manifests (`_manifest.json`) across runs to audit replacements, supplementals, or reproductions.

```bash
zipper --compare-production-manifests "/path/to/prior/_manifest.json,/path/to/new/_manifest.json" \
    --comparison-mode replacement \
    --comparison-output "/path/to/report.json"
```

**Manifest order is positional (REQ-157/REQ-176):** entries are processed in supplied order after trimming and empty-entry removal; the **last** resolved manifest is the new Production Manifest, every preceding resolved manifest is prior input, and the Comparison Report's `manifests` array preserves the supplied order. Comparing two priors against one new set:

```bash
zipper --compare-production-manifests "/path/to/prior1/_manifest.json,/path/to/prior2/_manifest.json,/path/to/new/_manifest.json" \
    --comparison-mode replacement \
    --comparison-output "/path/to/report.json"
```

### Partial-Import Retry Fixture

`src/Zipper.Tests/ProductionSetPartialImportRetryTests.cs` is an offline, synthetic fixture for consumer-side retry behavior after an interrupted Production Set import. It generates a seeded five-document Production Set through `Program.Main` in an owned temporary directory, reads document identities (`DOCID`/Bates) and Native File SHA-256 evidence from the generated DAT, and presents the unchanged delivery twice to the local `PartialImportRetryReceiver` stub in `src/Zipper.Tests/TestHelpers/PartialImportRetryReceiver.cs`:

1. **First attempt:** commit the first two documents, then stop.
2. **Retry:** present the entire unchanged delivery to the same receiver state.

The selected policy is **skip-existing**: a document already committed keeps its identity and payload evidence, and documents not yet committed are accepted exactly once. The fixture reports missing, duplicated, and changed identities separately. Negative stubs show that an append-duplicates receiver fails with a duplicate identity finding and a replace-payload receiver fails with a preservation finding. All artifacts stay under the test's owned temporary directory; no network or credentials are required. Vendor-specific APIs and other legitimate retry policies are outside this pilot.

---

## 6. Audit & Manifest File Schemas

### `_properties.json` (Audit File)

Written with every generated Load File in every generation mode (a sidecar on disk, or an entry inside the Archive with `--include-load-file`) using `camelCase` schema:

```json
{
  "fileName": "load.dat",
  "format": "DAT (Metadata)",
  "totalRecords": 200,
  "properties": {
    "encoding": "UTF-8",
    "lineEnding": "LF",
    "delimiters": {
      "column": "ascii:20",
      "quote": "ascii:254",
      "newline": "ascii:174",
      "multiValue": "none",
      "nestedValue": "none"
    }
  },
  "chaosMode": {
    "enabled": true,
    "targetAmount": "5%",
    "totalAnomalies": 10,
    "injectedAnomalies": [
      {
        "lineNumber": "14",
        "recordID": "DOC00000014",
        "column": "Column 3",
        "errorType": "quotes",
        "description": "Omitted closing character."
      }
    ]
  }
}
```

### `_chaos_expectations.json` (Chaos Expectation Sidecar)

Written next to each Audit File for a Chaos run that injects Anomalies (not for `adversarial-values` or non-Chaos runs). It is purely additive: the Audit File schema and bytes are unchanged. Each entry records the outcome a consumer should observe, and `ChaosExpectationValidator` checks these invariants against the produced Load File at the end of the same run. `camelCase` schema:

```json
{
  "schemaVersion": 1,
  "loadFile": "loadfile.dat",
  "loadFileFormat": "dat",
  "totalAnomalies": 2,
  "invariants": {
    "expectedDataRecords": 200,
    "remainingRecordsParseCleanly": true
  },
  "anomalies": [
    {
      "errorType": "columns",
      "outcomeClass": "parse-fails",
      "lineNumber": "14",
      "recordID": "DOC00000014",
      "columns": []
    },
    {
      "errorType": "path-pointer",
      "outcomeClass": "parse-succeeds-with-loss",
      "lineNumber": "27",
      "recordID": "DOC00000027",
      "columns": ["FILEPATH"]
    }
  ]
}
```

`outcomeClass` is one of `parse-fails`, `parse-succeeds-with-loss`, or `silent-pass`. `expectedDataRecords` is the produced data-record count; record-splitting anomalies (`eol`, `csv-embedded-newline`) add physical rows, which the verifier accounts for. Byte-injection anomalies (`encoding`, `opt-encoding`, `csv-bom`) record `Boundary N-N+1`; when N is the final line, their trailing bytes decode as a non-record fragment, which the verifier excludes from the row count rather than calling it a record. The record-count invariant is checked even when a damaged line-1 header removes the column-count oracle, and EDRM-XML runs are verified by `<Document>` element count instead of physical rows. The validator also cross-checks the sidecar against the Audit File so a sidecar cannot drift from the run that produced it, and a syntactically valid sidecar with wrong-typed fields becomes a finding instead of aborting generation.

### `_manifest.json` (Production Set Manifest)

Written at the root of Production Sets. Records Bates ranges, volume layout, load file paths, document counts (`nativeFileCount`, `parentNativeFileCount`, `attachmentNativeFileCount`), configuration parameters, and the Azure-safe Production Metadata block (`metadata`):

```json
{
  "productionDate": "2026-09-28T12:00:00Z",
  "productionId": "PROD_20260928_120000",
  "rollingSequenceNumber": 1,
  "batesNumberStart": "CLIENT00100000001",
  "batesNumberEnd": "CLIENT00100005000",
  "batesRangeMode": "continuous",
  "batesRange": {
    "start": "CLIENT00100000001",
    "end": "CLIENT00100005000",
    "prefix": "CLIENT001",
    "digits": 8
  },
  "nativeFileCount": 5000,
  "parentNativeFileCount": null,
  "attachmentNativeFileCount": null,
  "fileType": "pdf",
  "volumeCount": 1,
  "volumeSize": 5000,
  "directories": {
    "data": "DATA",
    "natives": "NATIVES",
    "text": "TEXT",
    "images": "IMAGES",
    "redacted": null,
    "originals": null
  },
  "loadFiles": {
    "dat": "DATA/loadfile.dat",
    "opt": "DATA/loadfile.opt"
  },
  "settings": {
    "encoding": "UTF-8",
    "columnDelimiter": "ascii:20",
    "quoteDelimiter": "ascii:254",
    "columnProfile": null,
    "seed": 42
  },
  "generationTime": "3.5s",
  "validationReport": "_validation_report.json",
  "metadata": {
    "production_id": "PROD_20260928_120000",
    "bates_number_start": "CLIENT00100000001",
    "bates_number_end": "CLIENT00100005000",
    "volume_count": "1"
  }
}
```

### `_validation_report.json` (Production Set Validation Report)

Written at the root of Production Sets by `ProductionSetPostValidator`. Records overall validation status, error and warning counts, checked file counts, checked row counts, and structural findings:

```json
{
  "status": "passed",
  "errorCount": 0,
  "warningCount": 0,
  "checkedFileCounts": {
    "native": 5000,
    "text": 5000,
    "image": 10000,
    "dat": 1,
    "opt": 1
  },
  "checkedLoadFileRowCounts": {
    "DATA/loadfile.dat": 5001,
    "DATA/loadfile.opt": 5000
  },
  "findings": []
}
```

Finding records report issues using standard codes:
- `PathExistence` — Referenced native, image, text, or load file is missing from disk.
- `PathReconciliation` — Image path mismatch between DAT and OPT, non-volume-relative form, or directory traversal segments.
- `BatesConsistency` — Bates number continuity breach, out-of-order sequence, or sort order misalignment between DAT and OPT.
- `OptBoundary` — Invalid Opticon document break (`Y`), missing page marker, cross-format document omission, or page count mismatch.
- `ColumnCount` — DAT row field count does not match the header definition.
- `UniqueId` — Duplicate Bates number, Control Number, or OPT image key detected within the production.
- `InvalidValue` — Field value fails domain validation (e.g. non-numeric size or invalid date).
- `ManifestSyntax` — Missing or unparseable `_manifest.json` file.
- `MetadataAzureConstraint` — Production Manifest `metadata` block violates Azure Blob naming constraints, printable ASCII character set, or 8,192-byte combined budget.

#### DAT↔OPT Cross-Format Reconciliation

Production Set post-validation performs an automated reconciliation pass across the produced `loadfile.dat` and `loadfile.opt` load files, mirroring published industry ingestion validation specifications such as [DISCO's load-file ingest validation report table](https://support.csdisco.com/hc/en-us/articles/360033243672-Load-file-ingest-validation-report-messages) and [Logikcull's sort-order alignment requirements](https://docs.revealdata.com/logikcull/docs/logikcull-production-upload-requirements):
- **Page count reconciliation**: Requires a positive OPT page count on each document-break row, reconciles the count of OPT page rows against that value and the DAT page-count column (when present), and rejects page counts on continuation rows (`OptBoundary`).
- **Image path reconciliation & volume-relative form**: Requires non-empty image paths in both DAT and OPT under `IMAGES/<Volume>/`. When the DAT `VOLUME` column is present, its value must be non-empty and match the path's Volume; any non-empty OPT `Volume` value must also match, while the OPT `Volume` field may be blank. Rooted paths and directory traversal segments like `..` are reported as `PathReconciliation`. The primary DAT image reference must align with OPT page 1, and continuation keys and image paths must follow the document's page sequence.
- **Bi-directional cross-reference & sort order**: Verifies that every DAT document exists in OPT and every OPT document exists in DAT (`OptBoundary`), using DAT `BATES_NUMBER` as the primary key and `DOCID` when Bates is empty. It enforces strict document sort-order alignment on that key between the metadata Load File and the image Load File (`BatesConsistency`).
- **Key uniqueness**: Enforces uniqueness across document IDs, Bates numbers, and OPT image keys (`UniqueId`).

### `report.json` (Comparison Report)

Written by `--compare-production-manifests` to `--comparison-output`. Records comparison mode, record counts, volume analysis, detailed diffs, and Bates Number range analysis (`batesAnalysis`). The `batesAnalysis.totalSkippedBates` property is represented as a 64-bit integer, supporting exact positive totals exceeding `Int32.MaxValue` for large or aggregate gaps.

```json
{
  "comparisonMode": "replacement",
  "manifests": [
    "/path/to/prior/_manifest.json",
    "/path/to/new/_manifest.json"
  ],
  "summary": {
    "totalPriorRecords": 1000,
    "totalNewRecords": 1000,
    "addedCount": 0,
    "removedCount": 0,
    "unchangedCount": 1000,
    "changedCount": 0,
    "replacedCount": 0,
    "duplicateCount": 0
  },
  "batesAnalysis": {
    "priorRange": "PROD001 - PROD1000",
    "newRange": "PROD001 - PROD1000",
    "gaps": [],
    "overlaps": [],
    "totalSkippedBates": 0,
    "priorRangesByProductionSet": {}
  },
  "volumeAnalysis": [],
  "details": {
    "added": [],
    "removed": [],
    "unchanged": [],
    "changed": [],
    "replaced": [],
    "duplicates": [],
    "skipped": []
  }
}
```

---

## 7. Argument Interactions Reference

`--conformance-suite` accepts `smoke`, `metamorphic`, `paradox`, `containers`, `rsmf`, `cloud`, or `genai` and requires a new `--output-path`. Only `--seed` and `--conformance-cases` may accompany those flags; do not supply `--count` or other generation options. Metamorphic pairs change one delivery representation while preserving the logical documents. Paradox cases preserve conflicting timestamps or encoding boundaries for inspection rather than correcting them. Container cases pair nested Document Families with DAT rows and a synthetic Password Bank. Their offline verifier requires 7-Zip.

> [!IMPORTANT]
> Some arguments have dependencies or conflicts. Review these rules when combining options.

| Interaction | Behavior |
|-------------|----------|
| `--capture-shape` / `--regenerate-from-shape` | **Closed flag sets**, not generation modes. Capture accepts only `--capture-shape` and `--shape-output`. Regeneration accepts only `--regenerate-from-shape`, `--seed`, `--output-path`, `--shape-reviewed`, and `--record-indexes`. Mutually exclusive with Source-Driven Generation, `--column-profile`, `--answer-key`, Archive Test, comparison, and ordinary generation. Capture prints a Shape Review reminder; regeneration requires that review. Default output is unchanged when the flags are off. |
| `--column-profile` + `--with-metadata` | Column profile takes precedence; `--with-metadata` is ignored with a warning |
| `--column-profile` + `--production-set` | **Conflict**: `--column-profile` is not supported with `--production-set` |
| `--column-profile` + `--with-collection-metadata` | Collection metadata columns are merged into the profile; profile values take precedence with synthetic fallback |
| `--with-collection-metadata` + `--with-metadata` | Both add their own disjoint column sets; no conflict |
| `--with-collection-metadata` + Production Set | Silently ignored (no columns added) |
| `--with-collection-metadata` + `--loadfile-only` (no `--column-profile`) | Silently ignored (no columns added) |
| `--with-collection-metadata` + OPT or EDRM-XML | Silently ignored (not applicable to these formats) |
| `--target-zip-size` | Requires `--count` or source input (`--input-csv` / `--directory-template`) |
| `--types` | Mutually exclusive with `--type`, `--loadfile-only`, and `--column-profile`. Weights must be positive integers (max 1,000,000 each). When `jpg` or `tiff` participate, DAT+OPT are the default formats. Standard-mode Load Files gain a File Type column; Production Set DAT writes FILE_TYPE per record. Email Metadata columns apply only to Email records; Page Count applies only to TIFF records |
| `--input-csv` / `--directory-template` | Mutually exclusive with each other and with `--type` and `--types`. Satisfies the `--type` requirement; `--count` becomes optional but must match the Source Record count when given. Multiple source File Types behave like a File Type Mix (File Type column, per-record Email Metadata and Page Count gating, DAT+OPT default when `jpg`/`tiff` participate). `ControlNumber`/`BatesNumber` columns override per-record identity (BatesNumber requires `--bates-prefix`); extra columns map through `--column-profile` (DAT, Standard and Loadfile-Only modes). With `--production-set`, the `BatesNumber` column is rejected, identity stays Bates-based, and `--source-path-mode` controls Native File placement. In Standard mode `--folders` and `--distribution` are ignored (source paths define the structure). Source Record paths share a combined entry namespace with derived Attachments, Extracted Text, and included Load Files/Audit Files; collisions (case-insensitive) fail descriptively without altering supplied paths or dropping files |
| `--source-path-mode` | Requires `--production-set` and source input (`--input-csv` / `--directory-template`) |
| `--attachment-rate` | Only meaningful when `--type eml` (Email File Type) or when `eml` participates in `--types` |
| `--with-families` | Only meaningful when `--type eml` (or `eml` participates in `--types`) and `--attachment-rate > 0` (emits a soft warning to stderr otherwise) |
| `--with-threading` | Only meaningful when `--type eml` (or `eml` participates in `--types`); otherwise emits a warning and continues. Adds RFC 5322 threading headers to generated Emails and thread metadata Columns to DAT, CSV, and Concordance Load Files. With `--column-profile`, the headers are still added to Emails, but the profile defines the DAT Columns and no thread metadata Columns are added. |
| `--tiff-pages` | Only meaningful when `--type tiff` or when `tiff` participates in `--types`. In Loadfile-Only mode with `--type tiff`, controls page counts in companion OPT and profile-driven DAT `PAGECOUNT` columns. |
| `--tiff-realism`, `--with-tiff-realism`, `--realistic-tiff`, `--tiff-compression` | Opt-in realistic TIFF emission (REQ-238) for `--type tiff` and Production Set page images. `--with-tiff-realism` and `--realistic-tiff` are aliases for `--tiff-realism standard`, which an explicit `--tiff-realism` value overrides in either flag order. `--tiff-compression` requires realism, and a `--tiff-realism` value of `group4` or `uncompressed` conflicts with the other compression value. Realism flags do not change `--loadfile-only` output, which emits no native files. Omitting `--tiff-realism` (or passing `none`) keeps byte-identical placeholder TIFF output. |
| `--bates-start`, `--bates-digits` | Only meaningful when `--bates-prefix` is specified |
| `--bates-page-suffix` | Requires `--bates-prefix`. Adds a `_NNN` page suffix to every document's OPT records and page images, including one-page documents (REQ-239). DAT, CSV, Concordance, and EDRM-XML Bates numbers stay document-level. |
| `--bates-prefix`, `--bates-digits`, `--bates-page-suffix`, `--count` | Values beyond the Everlaw prefix (36 characters) or Bates number (16 characters) limit, or a Bates range over 30,000 numbers (DISCO), print a `Warning:` and still generate (REQ-240). |
| `--date-format`, `--empty-percentage`, `--custodian-count` | Only meaningful when `--column-profile` is specified |
| `--load-file-formats` vs `--load-file-format` | Multi-format list takes precedence over single format |
| `--include-load-file` + `--load-file-formats` | All specified formats are included in the ZIP |
| `--delimiter-*` + `--dat-delimiters` | Specific delimiter flags override the preset for that delimiter only |
| Strict-prefix `--col-delim`/`--quote-delim`/etc. + old-style flags or preset | Strict-prefix arguments win per delimiter; full chain: defaults → `--dat-delimiters` preset → `--delimiter-*` → strict-prefix. Preset and old-style flags are DAT-only; strict-prefix work in all generation modes but affect only DAT output |
| `--load-file-format csv` vs `--dat-delimiters csv` | Distinct: former selects a true `.csv` (RFC 4180) writer; latter only swaps a `.dat` file's delimiters to comma/quote |
| `--hash-algorithms` | Requires `--hash-mode` to be `actual` or `simulated` |
| `--hash-mode actual` + `--loadfile-only` | **Conflict**: cannot compute actual hashes without generated Native Files |
| `--loadfile-only` + `--target-zip-size` | **Conflict**: cannot use both |
| `--loadfile-only` + `--include-load-file` | **Conflict**: cannot use both |
| `--col-delim`, `--quote-delim`, etc. | Use `ascii:N` or `char:C` prefix (works in all modes) |
| `--chaos-mode` | Requires `--loadfile-only`, a cross-format scenario with `--production-set`, or `eml` / `tiff` generation, including in a File Type Mix |
| `--chaos-mode` + `--production-set` | Permitted with cross-format scenarios (`cross-format-desync`, `broken-families`) or when generating `eml` (email anomalies) or `tiff` (TIFF anomalies) |
| `--chaos-amount`, `--chaos-types` | Require `--chaos-mode` |
| `--chaos-scenario` | Requires `--chaos-mode`; conflicts with `--chaos-types` |
| `--chaos-scenario` + format | Some scenarios require specific `--loadfile-format` (e.g., `broken-boundaries` requires `opt`, `realistic-import-failures` requires `dat`, `csv-escaping-failures` requires `csv`, `concordance-import-failures` requires `concordance`, `edrm-xml-structural-failures` requires `edrm-xml`, while `cross-format-desync` and `broken-families` require `--load-file-formats dat,opt` or `--production-set`) |
| `--production-set` | Requires `--bates-prefix`; conflicts with `--loadfile-only` |
| `--redacted-production` | Requires `--production-set`; conflicts with `--loadfile-only`. Redacted text files are only written when `--with-text` is enabled; without it, `REDACTED_TEXT_PATH` is empty in the Load File. |
| `--withheld-native-policy` | Requires `--redacted-production` |
| `--production-set` + `--load-file-format / --load-file-formats` | Ignored. Production Set always generates DAT+OPT regardless. |
| `--production-zip`, `--volume-size` | Require `--production-set` |
| `--supplemental-production` | Requires `--production-set` and `--prior-manifest` |
| `--prior-manifest`, `--supplemental-gap-policy` | Require `--supplemental-production` |
| `--rolling-count`, `--rolling-bates-mode`, `--production-id` | Require `--production-set`. `--bates-prefix` is limited to 200 UTF-8 bytes per element, and `--production-id` is limited to 250 UTF-8 bytes per generated element after rolling Production ID derivation. A `--production-id` value must be non-empty, and every supplied or derived element must be a **Safe Path Segment** — no path separators, dot segments, control characters, trailing space or dot, Windows-reserved characters, or reserved DOS device names — because each element names one directory. When a value breaks several rules at once they are reported in a fixed order: empty value, byte limit, missing `--production-set`, Safe Path Segment, entry count, duplicates, empty list entry. All are validated before output generation. |
| `--compare-production-manifests` | Requires `--comparison-mode` and `--comparison-output`. Bypasses normal file generation and validation (REQ-179): other registered generation/Production arguments are consumed but their values are never parsed or validated — invalid values (e.g. `--count not-a-number`) neither fail the run nor have any effect. Unknown flags still fail, and the three comparison flags remain strictly validated. |
| `--comparison-mode`, `--comparison-output` | Require `--compare-production-manifests` |
| `--archive-test-suite` | Exclusive workflow: may only combine with `--archive-test-cases`, `--output-path` (required, new directory), and `--seed` (non-negative integer, defaults to 42). Every other flag — including `--benchmark` and `--chaos-list` — is rejected, even at its default value. See [Archive Test Suites](archive-test-suites.md) and ADR-0008. |
| `--overlay-sequence` | Exclusive workflow: may only combine with `--seed` (required, non-negative integer) and `--output-path` (required, new directory). Relativity Desktop Client Append / Overlay / Append/Overlay correction files plus `expected-end-states.json`. `--answer-key` and `--bates-prefix` are rejected. Not a generation mode. See ADR-0010. |
| `--compression` | Applies to every output Archive the run produces: Standard mode, `--include-load-file`, and `--production-zip`. Defaults to `deflate`. The setting itself is not gated on `--with-metadata`; whether the Compression Method **Metadata** column is included follows REQ-001 — always when the Archive contains an **Email**, and for every other **File Type** only with `--with-metadata`. With `--target-zip-size`, `--compression store` makes size pre-checks and padding use an uncompressed ratio of 1.0 instead of the default 50% (REQ-224). `deflate64` is recognized but rejected as not yet supported (REQ-223); an unrecognized method fails validation listing the supported values. |
| `--answer-key` | Requires `--seed`. Turns on Extracted Text. Standard mode with File Types `eml` and `pdf` only. **Conflict** with `--production-set` (unless `--round-trip-identity`), `--loadfile-only`, `--with-threading`, `--thread-realism`, `--mime-realism`, `--chaos-mode`, `--input-csv`, `--directory-template`, `--target-zip-size`, `--column-profile`, `--hash-mode simulated`, EDRM-XML Load Files, `--overlay-sequence`, and every other File Type. With `--with-collection-metadata`, `Dedupe Group ID` holds the true group identifier (blank for unique records). |
| `--round-trip-identity` | Requires `--answer-key`, `--seed`, and `--production-set`. Stamps Round-Trip Identity on Native Files, Extracted Text, and page images. Lifts only the `--production-set` conflict with `--answer-key`. |
| `--check-export` | Standalone Round-Trip Check. Compares a platform export (or Zipper delivery) with a regeneration from Seed + identity. Unread identity is `unverified` and fails. Optional `--seed`, `--count`, `--duplicate-rate`, `--attachment-rate`, `--type`, `--output`, `--oracle-report`. Conflicts with `--explain-request` and `--benchmark`. |
| `--score-answer-key` | Standalone scorer for review, search, or AI predictions (`--results <path>`) against an Answer Key JSON sidecar. Emits unified Oracle Report JSON (`schemaVersion: 1`) with precision, recall, F1, elusion rate, near-miss false positives, and duplicate-group split checks (expected splits from phrase-breaking copies are informational). Optional `--search-term`, `--redaction-key` + `--export-dir` (Rule 502(b) leak/spill scan), and `--output`. Conflicts with `--explain-request`. |
| `--duplicate-rate` | Percentage of extra copies beyond the originals (0-100, default 0). Used with `--answer-key`. |
| `--time-zone-spread` | Compatible with `--answer-key`: copies share the original's instant and zone; the one-second near miss still differs by one second; duplicate groups are unchanged. Without the flag, all dates stay `+00:00`. |
| `--with-families` + non-dat format | Supported. Generates parent-child columns/relationships in CSV, Concordance, and EDRM-XML. |

---

## Raw Collection examples

The [Raw Collection guide](raw-collections/guide.md) covers the options. This section shows what comes out. All names are fictional.

### Directory tree

```sh
zipper --raw-matter corporate-discovery --count 14 --custodian-count 3 --seed 42 \
  --types eml:6,docx:4,xlsx:2,pptx:1,pdf:1 --attachment-rate 100 --output-path intake
```

```text
raw_corporate-discovery_42.zip
├── maya.chen@halvard.example/
│   ├── Documents/  (2 .docx, 1 .xlsx)
│   └── Mail/       Brackenmoor forecast draft.eml, Re_ Brackenmoor renewal draft.eml
├── omar.bell@halvard.example/
│   ├── Documents/  (1 .docx, 1 .xlsx, 1 .pptx)
│   └── Mail/       Brackenmoor forecast draft.eml, Re_ Brackenmoor renewal draft.eml
└── priya.nair@halvard.example/
    ├── Documents/  (1 .docx, 1 .pdf)
    └── Mail/       Brackenmoor renewal draft.eml, Re_ Brackenmoor renewal draft.eml
```

This request is too small for the whole story, and the run names the evidence it left out.

### Duplicates

* **Exact duplicate.** A sent message and the received copies share one `Message-ID`. An attachment has the same bytes as the loose file it came from. Here the `.docx` attached to `Brackenmoor renewal draft.eml` equals Maya's loose `Brackenmoor renewal, Amendment No. 3.docx`. A processor that removes duplicates publishes fewer items than the ZIP holds.
* **Near duplicate.** A revision is a new file with different content. The two renewal amendments differ only in the notice period, 90 days against 60.

### One create, send, revise, approve chain

Maya drafts the amendment at 12% and mails it. Omar checks the figures and sends a forecast workbook. Priya approves 8%. Later records carry the approved net of USD 92,000, while earlier copies keep the draft figure of USD 88,000.

### Sizes

| Request | Result |
|---|---|
| `--count 1` | One EML for one Custodian |
| `--count 101 --custodian-count 101` | One file in each of 101 folders, no PST |
| `--count 1000000 --custodian-count 1000` | 1,000 PST files (500 messages each) and 129,000 RSMF Bundles (50 events each) |

Check a large request with `--explain-request` before you run it. Measured time, memory and archive size are in the [guide](raw-collections/guide.md#large-runs).

### Replay

Keep the Seed that the run prints. The same Seed, options and Zipper version give the same files. `--explain-request` also prints the content revision of the Raw Matter; a different revision can give different files.

### When a request fails

| Message is about | What to do |
|---|---|
| `doc`, `xls` or `ppt` | Install LibreOffice, or remove those types |
| Existing archive | Use another `--output-path`; nothing is overwritten |
| Not enough files for the period | Raise `--count`, shorten the period or lower the gap percentage |
| Disk space | Free space for the whole archive |

No external processing platform, desktop mail client, Windows or macOS host has opened these collections. Upload paths into a processing platform are therefore untested.
