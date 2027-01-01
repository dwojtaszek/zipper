# Zipper: Test Data Generation Tool

Zipper is a high-performance .NET CLI for generating synthetic e-discovery Archives (`.zip`), Production Sets, and Load Files (`.dat`, `.opt`, `.csv`, `.xml`). It runs cross-platform on **Windows**, **macOS**, and **Linux**.

## Quick Start

### Prerequisites & Build

- [.NET 11.0 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/11.0) at the version in `global.json`
- [.NET 10.0 runtime](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) for local tests and framework-dependent builds
- Cross-platform: Windows, macOS, and Linux (`x64`/`arm64`)

```bash
git clone https://github.com/dwojtaszek/zipper.git
cd zipper
dotnet publish -c Release
```

The executable is written to `src/bin/Release/net10.0/<platform>/publish/` (`zipper.exe` on Windows, `zipper` on Linux/macOS).

### Core Use Cases

**Archive with Native Files & DAT Load File:**
```bash
zipper --type pdf --count 10000 --output-path ./output --folders 5 --with-metadata
```

**File Type Mix (70% PDF, 20% EML, 10% TIFF):**
```bash
zipper --types "pdf:70,eml:20,tiff:10" --count 10000 --output-path ./mixed_output
```

**Email Threading & MIME Realism:**
```bash
zipper --type eml --count 10000 --output-path ./threaded_emails --with-threading --seed 42
zipper --type eml --count 1000 --output-path ./mime_realism --mime-realism full --attachment-rate 50 --seed 42
```

**Legal Production Set:**
```bash
zipper --production-set --bates-prefix "CLIENT001" --count 5000 --output-path ./prod_set --with-text
```

**Standalone Load File (no Native Files):**
```bash
zipper --loadfile-only --count 100000 --output-path ./loadfile_data
```

**Source-Driven Generation:**
```bash
zipper --input-csv ./source.csv --output-path ./source_output --bates-prefix ABC
```

**Chaos Engine (Load File, cross-format, Email/TIFF, or parser-valid edge cases):**
```bash
# Load File import failures (writes _chaos_expectations.json beside _properties.json)
zipper --loadfile-only --count 100000 --output-path ./import-failures \
    --chaos-mode --chaos-scenario realistic-import-failures --seed 42

# Coordinated DAT/OPT anomalies (Loadfile-Only with --load-file-formats dat,opt, or Production Set)
zipper --production-set --type eml --count 1000 --output-path ./family-failures --bates-prefix TEST \
    --with-families --attachment-rate 100 --chaos-mode --chaos-scenario broken-families --seed 42

# Native Email or TIFF anomalies (Standard or Production Set)
zipper --types "eml:50,tiff:50" --count 500 --output-path ./mixed-native-failures \
    --chaos-mode --chaos-types mime-boundary,tiff-strip-offset --seed 42

# Parser-valid adversarial DAT values (supports --count 0 for header + 2 empty rows)
zipper --loadfile-only --count 100 --output-path ./adversarial-values \
    --chaos-mode --chaos-scenario adversarial-values --seed 42
```
Each Load File gets its own `_properties.json` Audit File. Chaos runs that inject Anomalies also emit a `_chaos_expectations.json` sidecar verified before completion. See [Advanced Guide](docs/advanced-guide.md#chaos-engine) for format-specific scenarios (`csv-escaping-failures`, `concordance-import-failures`, `edrm-xml-structural-failures`, `cross-format-desync`) and `--tiff-byte-order mm`.

**Archive Test Fixtures & Overlay Sequences:**
```bash
# Publish frozen smoke suite (<fixtureId>.zip + <fixtureId>.json pairs)
zipper --archive-test-suite smoke --seed 42 --output-path ./archive-cases

# Filter specific Case Keys from a suite
zipper --archive-test-suite malformed --archive-test-cases stored-payload-bitflip,crc-both-mismatch-deflate --seed 42 --output-path ./payload-corruption

# Overlay Sequence Load Files + independent SQLite oracle
zipper --overlay-sequence --seed 42 --output-path ./overlay-sequence
python3 tests/verify_overlay_oracle.py ./overlay-sequence
```
Both workflows are closed flag sets (not generation modes). See [Archive Test Suites](docs/archive-test-suites.md) for all Case Keys, compatibility controls, opaque nested ZIPs, directory workloads, and Reader Adapter Profiles.

**Archive Compression Method:**
```bash
zipper --type pdf --count 1000 --output-path ./stored_archive --compression store
```
`--compression` defaults to `deflate` (see [REQ_E-014](Requirements.md#fr_e-003-archive-creation)). `store` writes uncompressed entries (ratio 1.0 with `--target-zip-size`); `bzip2` uses ZIP method 12 and requires a compatible reader such as 7-Zip; `deflate64` is recognized but rejected. See [Archive Compression](docs/advanced-guide.md#archive-compression).

## Raw Collections

A synthetic, unprocessed intake ZIP with native files in one folder per Custodian, for testing a Processing pipeline. See the [Raw Collection Guide](docs/raw-collections/guide.md).

```bash
zipper --raw-matter corporate-discovery --count 4 --custodian-count 2 --types eml:1,xlsx:1 --attachment-rate 100 --seed 42 --output-path intake
```

## Features & Supported Formats

- **Native File Types:** PDF, JPG, TIFF, EML, DOCX, XLSX.
- **Load File Formats:** DAT (Concordance), OPT (Opticon), CSV (RFC 4180), EDRM-XML (v1.2), Concordance (quote-wrapped).
- **Generation Modes:**
  - **Standard Mode:** Zip Archive + Load File + `_properties.json` Audit File.
  - **Production Set Mode:** Volume-structured tree (`DATA/`, `IMAGES/`, `NATIVES/`, `TEXT/`), `_manifest.json` (with Azure-safe `metadata` block within the 8,192-byte budget), `_validation_report.json` (DAT/OPT cross-checks per REQ-233, `checks` status map, and `aggregateCounts`), and `_properties.json` Audit Files.
  - **Loadfile-Only Mode:** Standalone Load File + `_properties.json` Audit File.
- **Advanced Features:** Email attachments (`--attachment-rate`), Document Families (`--with-families`), Email Threading (`--with-threading`), MIME realism (`--mime-realism`), redacted productions (`--redacted-production`, `--real-redaction`), and Chaos Engine (`--chaos-mode`).
- **Output Safety:** Incremental base naming (`_1`, `_2`, …) and `FileMode.CreateNew` prevent overwrites. Standard mode fails on entry path collisions. Production Set mode rejects existing output directories upfront and cleans up only artifacts created by a failed run.

> [!NOTE]
> The [100-million Native File capacity target](docs/cicd.md#native-file-capacity) is unverified. Loadfile-Only stress checks measure rows without generating Native Files.

## Usage & Arguments Quick Reference

Run `zipper` with no arguments for full usage on stderr (exits `1`). Unknown options, missing required arguments, or invalid combinations print a focused diagnostic and exit `1`.

| Argument | Default | Accepted Values / Range | Description |
|----------|---------|-------------------------|-------------|
| `--type` | Required in Standard unless `--types` or source input | `pdf`, `jpg`, `tiff`, `eml`, `docx`, `xlsx` | File Type to generate (Production Set / Loadfile-Only fall back to `pdf`) |
| `--types` | none | comma-separated `type:weight` | File Type Mix weights (e.g. `pdf:70,eml:30`) |
| `--input-csv` | none | file path | Source-Driven Generation from CSV |
| `--directory-template` | none | directory path | Source-Driven Generation mirroring a directory |
| `--count` | **required** | positive integer (`0` allowed for `adversarial-values`) | Total files/records to generate |
| `--output-path` | **required** | directory path | Target output directory |
| `--folders` | `1` | `1` to `100` | Subfolder count for Archive distribution |
| `--encoding` | `UTF-8` (`ANSI` for OPT) | `UTF-8`, `UTF-16` (`UTF-16LE`, `UNICODE`), `ANSI` (`WINDOWS-1252`, `WESTERN EUROPEAN (WINDOWS)`), `ASCII` | Load File encoding |
| `--distribution` | `proportional` | `proportional`, `gaussian`, `exponential` | Folder distribution algorithm |
| `--with-metadata` | `false` | flag | Include standard metadata columns (incl. Compression Method) |
| `--with-collection-metadata` | `false` | flag | Include collection metadata columns (seeded replay uses 2025-01-01 anchor) |
| `--with-text` | `false` | flag | Generate companion Extracted Text files |
| `--attachment-rate` | `0` | `0` to `100` | Percentage of Emails with Attachments |
| `--target-zip-size` | none | e.g. `500MB`, `10GB` | Target padded Archive size |
| `--include-load-file` | `false` | flag | Include Load File inside ZIP Archive |
| `--compression` | `deflate` | `store`, `deflate`, `bzip2` (`deflate64` planned — currently rejected) | ZIP compression method for output Archives |
| `--load-file-format` | `dat` | `dat`, `opt`, `csv`, `edrm-xml`, `xml`, `concordance` | Single Load File Format |
| `--load-file-formats` | none | comma-separated list | Multiple Load File Formats (Concordance uses `.concordance.dat` alongside DAT) |
| `--loadfile-format` | `dat` | `dat`, `opt`, `csv`, `edrm-xml`, `xml`, `concordance` | Alias for `--load-file-format` in Loadfile-Only mode |
| `--dat-delimiters` | `standard` | `standard`, `csv` | Preset delimiter style for DAT format |
| `--delimiter-column` | ASCII 20 | ASCII code or single char | Custom column delimiter |
| `--delimiter-quote` | ASCII 254 | ASCII code or single char | Custom quote delimiter |
| `--delimiter-newline` | ASCII 174 | ASCII code or single char | Custom newline replacement |
| `--bates-prefix` | none | string (or comma-separated list, max 200 UTF-8 bytes each) | Bates Number prefix |
| `--bates-start` | `1` | non-negative integer | Starting Bates number |
| `--bates-digits` | `8` | `1` to `20` | Bates number digit padding width |
| `--bates-page-suffix` | off | flag (requires `--bates-prefix`) | Page-level Bates numbers (`{Bates}_NNN`) in OPT/images |
| `--tiff-pages` | `1-1` | min-max range (e.g. `1-20`) | Page count range for TIFF files |
| `--tiff-realism` | `none` | `none`, `standard`, `group4`, `uncompressed` | Realistic TIFF emission with Bates endorsement band (aliases: `--with-tiff-realism`, `--realistic-tiff`) |
| `--with-tiff-realism` | `false` | flag | Enable standard Group 4 realistic TIFF emission |
| `--tiff-compression` | `group4` (`uncompressed` under `--tiff-realism uncompressed`) | `group4`, `uncompressed` | Realistic TIFF compression (requires realism) |
| `--tiff-byte-order` | `ii` | `ii` (little-endian), `mm` (big-endian) | Realistic TIFF byte order (requires realism) |
| `--column-profile` | none | `minimal`, `standard`, `litigation`, `full`, or file path | Metadata Column Profile |
| `--seed` | none (`42` for Archive Test) | integer (non-negative for Archive Test / Overlay Sequence) | Random seed for reproducible runs |
| `--answer-key` | `false` | flag (requires `--seed`) | Opt-in Answer Key sidecar (`<archive>_answer_key.json`); `eml`/`pdf` only; enables Extracted Text |
| `--round-trip-identity` | `false` | flag (requires `--answer-key`, `--seed`, `--production-set`) | Stamp per-document identity on Native Files, Extracted Text, and page images |
| `--duplicate-rate` | `0` | `0` to `100` | Extra duplicate percentage in Answer Key mode |
| `--time-zone-spread` | `false` | flag | Deterministic UTC offsets across ≥12 zones for Email dates |
| `--date-format` | `yyyy-MM-dd` | format string | Override date format string |
| `--empty-percentage` | `15` | `0` to `100` | Empty value percentage for optional fields |
| `--custodian-count` | `10` | `1` to `1000` | Number of custodians in data pool |
| `--with-families` | `false` | flag | Emit one child record per Email Attachment |
| `--thread-realism` | `default` | `default`, `forks` | Fork-inclusive Email Threading (requires `--with-threading`) |
| `--with-threading` | `false` | flag | RFC 5322 threading headers and thread columns (alias `--with-email-threading`) |
| `--mime-realism` | none | `standard`, `full`, or comma-separated tokens | MIME realism emission modes (alias `--email-mime-realism`; `--with-mime-realism` picks `standard`) |
| `--loadfile-only` | `false` | flag | Standalone Load File generation (no Archive) |
| `--eol` | `CRLF` | `CRLF`, `LF`, `CR` | Line Ending for Loadfile-Only or Production Set |
| `--col-delim` | ASCII 20 | `ascii:N` or `char:C` | Column delimiter (strict-prefix format) |
| `--quote-delim` | ASCII 254 | `ascii:N`, `char:C`, or `none` | Quote delimiter (`none` omits quotes in DAT/Concordance) |
| `--newline-delim` | ASCII 174 | `ascii:N` or `char:C` | Newline replacement (strict-prefix format) |
| `--multi-delim` | `;` | `ascii:N` or `char:C` | Multi-value separator |
| `--nested-delim` | `\` | `ascii:N` or `char:C` | Nested value separator |
| `--chaos-mode` | `false` | flag | Enable Chaos Engine anomaly injection or `adversarial-values` |
| `--chaos-amount` | `1%` | count `N` or percentage `N%` | Chaos target count/percentage |
| `--chaos-types` | format defaults | comma-separated list | Filter Anomaly Types for the selected format/artifact (see [Advanced Guide](docs/advanced-guide.md#chaos-engine)) |
| `--chaos-cluster` | `uniform` | `uniform`, `tail:<1-100>`, `custodian:<n>`, `volume:<n>` | Cluster Chaos anomalies (`volume:<n>` requires `--production-set`) |
| `--chaos-scenario` | none | scenario name | Predefined Chaos Scenario (conflicts with `--chaos-types`) |
| `--chaos-list` | `false` | flag | Print available Chaos Scenarios and exit |
| `--production-set` | `false` | flag | Structured Production Set output |
| `--volume-size` | `5000` | positive integer | Maximum documents per Volume |
| `--production-id` | auto | string (max 250 UTF-8 bytes, safe path segment) | Production ID (requires `--production-set`) |
| `--rolling-count` | `1` | positive integer | Generate multiple Rolling Production Sets |
| `--rolling-bates-mode` | `continuous` | `continuous`, `restart` | Bates sequence across Rolling Production Sets |
| `--source-path-mode` | `bates` | `bates`, `preserve`, `originals` | Source path placement policy |
| `--production-zip` | `false` | flag | Wrap Production Set output in a ZIP Archive |
| `--redacted-production` | `false` | flag | Redacted production placeholders |
| `--real-redaction` | `false` | flag (requires `--redacted-production`) | Remove per-document secret tokens from redacted text/images |
| `--plant-redaction-leaks` | `false` | flag (requires `--real-redaction`) | Plant three known redaction leak kinds with an external answer-key sidecar |
| `--withheld-native-policy` | `keep-native` | `keep-native`, `omit-native-path`, `replace-with-placeholder` | Redacted Production native path handling policy |
| `--supplemental-production` | `false` | flag | Supplemental Production Set generation |
| `--prior-manifest` | none | comma-separated paths | Prior `_manifest.json` files |
| `--supplemental-gap-policy` | `reject` | `reject`, `allow` | Gap validation policy for Supplemental Productions |
| `--compare-production-manifests` | none | comma-separated paths | Compare Production Manifests (last path is new) |
| `--comparison-mode` | none | `replacement`, `supplemental`, `reproduction` | Comparison ruleset |
| `--comparison-output` | none | file path | Comparison report JSON path |
| `--hash-mode` | none | `actual`, `simulated`, `none` | Document hash computation mode |
| `--hash-algorithms` | `md5` (when enabled) | `md5`, `sha1`, `sha256` | Comma-separated hash algorithms |
| `--benchmark` | `false` | flag | Run performance benchmark suite and exit |
| `--zip-workload` | — | standalone command | Generate a deterministic ZIP workload and exit |
| `--conformance-suite` | — | `smoke`, `metamorphic`, `paradox`, `containers`, `rsmf`, `cloud`, `genai` | Publish Conformance Fixtures (closed flag set with `--conformance-cases`, `--seed`, `--output-path`) |
| `--conformance-cases` | all in suite | comma-separated Case Keys | Filter Conformance Suite cases |
| `--bisect-cmd` | — | shell command | Run deterministic `ddmin` failure bisection via `ZIPPER_BISECT_PATH` |
| `--bisect-timeout` | `30` | positive integer (≤ 2147483) | Per-probe timeout in seconds |
| `--bisect-max-steps` | `64` | positive integer | Maximum probe steps for `--bisect-cmd` |
| `--record-indexes` | all records | comma-separated 1-based indexes | Emit named original records without compacting identities |
| `--esi-protocol` | — | `sec-2026`, `doj-atr` | Apply declarative ESI protocol defaults/constraints |
| `--esi-protocol-file` | — | file path | Load a custom ESI protocol JSON contract |
| `--audit-production` | — | directory path | Standalone pre-dispatch auditor emitting Validation Report v2 JSON |
| `--check-export` | — | directory path | Standalone Round-Trip Check against Seed + identity |
| `--score-answer-key` | — | Answer Key JSON path | Standalone scorer emitting Oracle Report JSON (`schemaVersion: 1`) |
| `--explain-request` | off | flag | Validate and explain a generation request without writing files |
| `--archive-test-suite` | none | `smoke`, `compatibility`, `malformed`, `security`, `encoding`, `directory-workload`, `all` | Publish an Archive Test Fixture suite (closed flag set; see [Archive Test Suites](docs/archive-test-suites.md)) |
| `--archive-test-cases` | none | comma-separated Case Keys | Filter Archive Test Suite cases |
| `--overlay-sequence` | `false` | flag (requires `--seed` and new `--output-path`) | Publish Concordance DAT Append/Overlay sequence + `expected-end-states.json` (closed flag set) |
| `--capture-shape` | none | file or directory path | Write a value-free Shape File from a failing delivery (closed flag set with `--shape-output`) |
| `--shape-output` | `<stem>.shape.json` | file path in working directory | Destination Shape File (never overwrites) |
| `--regenerate-from-shape` | none | Shape File path | Regenerate a synthetic delivery from a reviewed Shape File (closed flag set with `--seed`, `--output-path`, `--shape-reviewed`, `--record-indexes`) |
| `--shape-reviewed` | `false` | flag | Attest Shape Review is complete |
| `--version` | `false` | flag | Print embedded version string and exit |

Key constraints (full matrix in [§7 Argument Interactions Reference](docs/advanced-guide.md#7-argument-interactions-reference)):
- **Chaos scoping:** Single-format Load File chaos requires `--loadfile-only`; `cross-format-desync` and `broken-families` also support `--production-set`; Email/TIFF native chaos requires `eml`/`tiff` outside Loadfile-Only mode.
- **Email flags:** `--with-threading` and `--mime-realism` warn when `eml` is absent. `--with-families` emits one child per Attachment; `--with-text` creates a sidecar per Attachment.
- **Bates limits:** `--bates-page-suffix` requires `--bates-prefix`. Prefixes > 36 chars, numbers > 16 chars (Everlaw), or ranges > 30,000 (DISCO) print a warning and still generate.
- **Closed workflows:** `--conformance-suite`, `--archive-test-suite`, `--overlay-sequence`, and `--capture-shape`/`--regenerate-from-shape` reject unrelated generation flags.

### Standard Load File Columns

Without a custom `--column-profile`, columns appear in a fixed order based on active flags:

| Column (DAT) | Column (CSV) | Column (Concordance) | Trigger |
|---|---|---|---|
| — | — | `BEGATTY`, `ENDATTY` | Fixed leading columns in Concordance |
| `Control Number` | `CONTROL NUMBER` | `CONTROLNUMBER` | Always |
| `File Path` | `FILE PATH` | `PATH` | Always |
| `File Type` | `FILE TYPE` | `FILE_TYPE` | `--types` |
| `Custodian`, `Date Sent`, `Author`, `File Size`, `Compression Method` | `CUSTODIAN`, `DATE SENT`, `AUTHOR`, `FILE SIZE`, `COMPRESSION METHOD` | `CUSTODIAN`, `DATESENT`, `AUTHOR`, `FILESIZE`, `COMPRESSION_METHOD` | `--with-metadata` or `eml` in mix |
| `To`, `From`, `CC`, `Subject`, `Sent Date`, `Attachment` | `TO`, `FROM`, `CC`, `SUBJECT`, `SENT DATE`, `ATTACHMENT` | `TO`, `FROM`, `SUBJECT`, `SENTDATE`, `ATTACHMENT` | `eml` in mix |
| `Data Source`, `Collection Date`, `De-Nisted`, `Dedupe Group ID`, `Processing Status` | `DATA_SOURCE`, `COLLECTION_DATE`, `DENISTED`, `DEDUPE_GROUP_ID`, `PROCESSING_STATUS` | `DATA_SOURCE`, `COLLECTION_DATE`, `DENISTED`, `DEDUPE_GROUP_ID`, `PROCESSING_STATUS` | `--with-collection-metadata` |
| `Bates Number` | `BATES NUMBER` | `BATES` | `--bates-prefix` |
| `Page Count` | `PAGE COUNT` | `PAGECOUNT` | `tiff` in mix + `--tiff-pages` |
| `Extracted Text` | `EXTRACTED TEXT` | `TEXT_PATH` | `--with-text` |
| `BEGATTACH`, `ENDATTACH`, `PARENTDOCID` | `BEGATTACH`, `ENDATTACH`, `PARENTDOCID` | `BEGATTACH`, `ENDATTACH`, `PARENTDOCID` | `--with-families` |
| `Thread ID`, `Inclusive`, `Thread Parent` | `THREAD ID`, `INCLUSIVE`, `THREAD PARENT` | `THREAD_ID`, `INCLUSIVE`, `THREAD_PARENT` | `--with-threading` |
| `MD5HASH`, `SHA1HASH`, `SHA256HASH` | `MD5HASH`, `SHA1HASH`, `SHA256HASH` | `MD5HASH`, `SHA1HASH`, `SHA256HASH` | `--hash-mode actual\|simulated` |

## Performance & Benchmarks

| File Count | Typical Time | Files / Second |
|------------|--------------|----------------|
| 1,000      | 1–2 sec      | 500 – 1,500    |
| 10,000     | 5–10 sec     | 1,000 – 3,000  |
| 100,000    | 30–60 sec    | 1,500 – 4,000  |

Run the built-in micro-benchmark (`0.25` minimum throughput ratio):
```bash
zipper --benchmark
```

Generate a deterministic flat ZIP workload (`count:bytes:pattern:method`, patterns `binary`/`repeat`, methods `store`/`deflate`; exits `1` on error, `130` on cancel):
```bash
zipper --zip-workload workload.zip 42 2:65537:binary:store 1:3:repeat:deflate 1:0:repeat:store
```

## Contributing & Developer Setup

Explore the [software and quality knowledge graph](docs/knowledge.md) with `python3 tools/knowledge.py src/LoadFiles/LoadFileEmitter.cs`.

See the [Contributing Guide](docs/contributing.md) for environment setup, unit/analyzer/E2E testing, and `AGENTS.md` invariants.

## Documentation Index

- [Contributing Guide](docs/contributing.md) — Build, test, and developer workflow (Windows, macOS, Linux)
- [Repository checks](docs/repository-checks.md) — Automated rules and decisions that need review
- [Agent Workflow](docs/agent-workflow.md) — Testing, runtime commands, stuck protocol, and project structure
- [Issue Workflow](docs/issue-workflow.md) — Per-issue PR flow, release notes, and review gates
- [Issue Selection & Triage](docs/issue-selection.md) — Queue ranking, wave prioritization, and blocker checks
- [Agent Review Standards](docs/agent-review-standards.md) — Code style, test naming, and review responsibilities
- [Code Review Guidelines](docs/code-review-guidelines.md) — Deliberate project patterns and review guardrails
- [Property-Based Testing](docs/property-based-testing.md) — FsCheck properties, generators, and behavioral coverage
- [Runner Operations](docs/runner-operations.md) — Preflight checks, controlled trials, and runner diagnostics
- [Advanced CLI & Reference Guide](docs/advanced-guide.md) — Complete flag reference, Chaos Engine, delimiter tuning, and schemas
- [Raw Collection Guide](docs/raw-collections/guide.md) — Synthetic native-file intake ZIPs (`--raw-matter`)
- [Raw Intake Compatibility](docs/raw-intake-compatibility.md) — What has and has not opened a Raw Collection
- [Archive Test Suites](docs/archive-test-suites.md) — Extractor-test fixture pairs with paired unique IDs (`--archive-test-suite`, ADR-0008)
- [Architecture Specifications](docs/architecture.md) — Core system design, seams, and pipeline architecture
- [Software and quality knowledge graph](docs/knowledge.md) — Find related components, tests, requirements and CI checks
- [Architecture Decision Records](docs/adr/README.md) — Index of recorded architecture decisions
- [Requirements & Specifications](Requirements.md) — Immutable functional requirement definitions (`REQ-XXX`)
- [Ubiquitous Language](UBIQUITOUS_LANGUAGE.md) — Domain language definitions
- [CI/CD & Testing Guide](docs/cicd.md) — Pipeline map, local hooks, and CI gates
- [External Checks & Dependency Policy](CI.md) — SonarCloud, CodeRabbit, CodeQL, golden baselines, and dependency updates
