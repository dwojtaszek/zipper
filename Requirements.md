# Zipper Application Requirements

> [!CAUTION]
> **Requirement numbers (REQ-XXX, FR-XXX) are IMMUTABLE.** Once a requirement is assigned a number, that number must NEVER be changed, reassigned, or renumbered. New requirements must use the next available number. If a requirement is deprecated, it should be marked as deprecated but its number must remain reserved.

> [!NOTE]
> **Identifier conventions:** This document uses two numbering sequences. The original prototype used the `_E` suffix (e.g., `REQ_E-008`, `FR_E-002`) for requirements defined in the initial "E-Discovery" spec. When the requirements were reorganized into the modern `REQ-NNN` / `FR-NNN` sequence, numbers already occupied by `_E` counterparts were intentionally skipped to avoid collisions — these reserved gaps are marked with HTML comments at their skip points. New requirements always use the next available number in the modern sequence. The `_E` IDs are immutable and will not be renumbered.

> [!IMPORTANT]
> **Documentation Sync Required**: When adding or modifying CLI arguments in this document, you MUST also update `README.md` to reflect the changes. The README contains an "Arguments Quick Reference" table and "Argument Interactions" section that must stay in sync with this specification.

## 1. Core Purpose

The `zipper` application is a .NET Core command-line tool designed to generate large, highly compressed Archives containing a specified number of Native Files. It also generates a corresponding Load File compatible with import specifications.

The application operates in three distinct generation modes:
- **Standard Mode** (default): Generates Native Files within a compressed Archive alongside a Load File.
- **Loadfile-Only Mode** (`--loadfile-only`): Bypasses Native File generation to quickly generate mock Load Files directly to disk.
- **Production Set Mode** (`--production-set`): Generates a fully structured E-Discovery production volume with nested `DATA`, `IMAGES`, `NATIVES`, and `TEXT` directories instead of a flat Archive.

## 2. Features

### FR_E-002: Core File Generation
- **REQ_E-008**: The application must generate a user-specified number of Native Files.
- **REQ_E-009**: The application must support generating up to 100 million Native Files. This capacity target remains unverified pending the [opt-in Native File capacity check](docs/cicd.md#native-file-capacity).
- **REQ_E-010**: The application must support generating Native Files of type `pdf`, `jpg`, `tiff`, `eml`, `docx`, or `xlsx`.
- **REQ_E-011**: Default synthetic PDF, JPG, TIFF, DOCX and XLSX Native Files reuse a minimal valid placeholder per type to maximize compression. Generated Email headers vary by message, so Email payloads can differ.
- **REQ_E-012**: The application will provide placeholder content internally, without requiring user-supplied template files. (Amended for Source-Driven Generation, §20: a user may supply a Source CSV or Directory Template to define record paths and File Types, but source file bytes are never copied — all generated content remains internal placeholder content.)

### FR_E-003: Archive Creation
- **REQ_E-013**: The application must output a single Archive.
- **REQ_E-014**: The default ZIP compression method shall be DEFLATE (method 8). For a single entry named `repeat.txt` containing exactly 65,536 ASCII `A` bytes, the complete Archive shall be strictly smaller in bytes than an otherwise identical Archive written with Store (method 0). Both entries shall decompress to the original bytes. No particular DEFLATE compression level is required.
- **REQ_E-015**: The system must support Archives exceeding 4GB and 65,535 Native Files (Zip64).

### FR_E-004: Load File Generation
- **REQ_E-016**: The application must generate a single `.dat` Load File corresponding to the Archive.
- **REQ_E-017**: The Load File must use ASCII character 20 as the column delimiter.
- **REQ_E-018**: The Load File must use ASCII character 254 as the quote/text qualifier.
- **REQ_E-019**: The Load File must be saved with a user-specifiable encoding (`UTF-8`, `UTF-16` or aliases `UTF-16LE` and `UNICODE`, `ANSI` or aliases `WINDOWS-1252` and `WESTERN EUROPEAN (WINDOWS)`, or seven-bit `ASCII`), defaulting to `UTF-8` for DAT. OPT defaults to `ANSI` when omitted (REQ-051, REQ-059). Note: `UTF-8` output includes a byte-order mark (BOM); some e-discovery loaders expect UTF-8 without a BOM (see Section 8.2) and may require the BOM to be stripped on import.
- **REQ_E-020**: The Load File must contain a unique `Control Number` column for each Native File.
- **REQ_E-021**: The Load File must contain a `File Path` column pointing to the Native File's relative location within the Archive.

### FR-000: Automatic Metadata Generation
- **REQ-000**: A new optional command-line argument `--with-metadata` shall be introduced.
- **REQ-001**: When `--with-metadata` is specified, the output `.dat` file must include the additional columns: `Custodian`, `Date Sent`, `Author`, `File Size`, and `Compression Method` (the Archive-wide `--compression` setting: `Store`, `Deflate`, `Deflate64`, or `BZip2`). This applies to the Standard and Loadfile-Only DAT, which carry the Metadata column set; the OPT format carries no Metadata columns and the Production Set DAT uses its own fixed schema, so neither includes `Compression Method` under any flag. Note: For the Email File Type, email-specific metadata columns are always included regardless of this flag, as these are intrinsic to Emails. `Compression Method` is **Email-intrinsic**: it is part of Email Metadata, so an Archive containing at least one Email includes the column whether or not `--with-metadata` is specified, subject to the format exclusions above. For every other File Type the column is strictly gated on `--with-metadata`.
- **REQ-002**: In the default (standard Archive) generation mode, the `Custodian` field shall be linked to the Folder structure. The tool will generate a unique custodian name for each Folder (e.g., "Custodian 1"). All Native Files within a given Folder will be assigned that Folder's custodian. If no Folders are specified, a single default custodian name will be assigned to all Native Files. This applies to both non-Email and Email standard output (via the built-in `LegacyWithMetadata`/`LegacyEml` profiles). The following modes use a **different** custodian model and are NOT folder-linked:
  - `--production-set`: custodians are drawn randomly from a pool of size `--custodian-count` (default 10, max 1000), independent of Folders.
  - `--loadfile-only` (DAT): custodians use an index-based assignment (`Custodian {(index % 10) + 1}`).
  - An explicit `--column-profile`: custodians come from the profile's `custodians` data source and its distribution (see REQ-076; the profile takes precedence over `--with-metadata`).
- **REQ-003**: The `Author`, `Date Sent`, and `File Size` fields will be auto-generated with plausible random data without requiring user input.

### FR-001: Integrated Extracted Text
- **REQ-004**: A new optional command-line argument `--with-text` shall be introduced.
- **REQ-005**: When specified, the tool will generate a matching `.txt` file for every document within the Archive.
- **REQ-006**: The content for each `.txt` file will be a fixed, non-configurable, standard block of internal placeholder text to ensure maximum compressibility.
- **REQ-007**: The `.dat` Load File must be updated to include a column `Extracted Text` pointing to the relative path of the corresponding `.txt` file.

### FR-002: Basic Email Generation
- **REQ-008**: The `--type` argument shall be expanded to accept `eml` as a valid file type.
- **REQ-009**: When `--type eml` is specified, the tool will generate Email Native Files with basic, valid headers (To, From, Subject, Sent-Date) and a simple, repetitive text body.
- **REQ-010**: The associated `.dat` Load File will contain columns corresponding to the email headers, populated with auto-generated data. For Emails, metadata columns (To, From, Subject, Sent Date, Attachment) are always included regardless of the `--with-metadata` flag, as these are intrinsic to Emails.
- **REQ-011**: A new optional argument `--attachment-rate <percentage>` will control what percentage of generated Emails have at least one placeholder Native File (one of `jpg`, `tiff`, or `pdf` drawn from the internal attachment pool) included as a random Attachment. MIME Realism's `multi-attachment` capability may add more placeholder Attachments to an Email selected by this rate. Attachments use internal placeholder content (consistent with REQ_E-012) rather than references to the `--count` generated Native Files, to preserve the streaming, no-intermediate-storage generation design. Defaults to 0.
<!-- REQ-012 through REQ-020: Reserved — functional areas covered by legacy REQ_E-008 through REQ_E-028. Skipped to avoid collisions when the modern sequence was introduced. -->

### FR_E-005: File Distribution Patterns
- **REQ_E-022**: A new optional command-line argument `--distribution` shall be introduced.
- **REQ_E-023**: The tool shall support three distribution patterns: `proportional`, `gaussian`, and `exponential`.
- **REQ_E-024**: `proportional` shall be the default distribution pattern.
- **REQ_E-025**: `proportional` distribution shall assign Native Files to Folders in a round-robin fashion.
- **REQ_E-026**: `gaussian` distribution shall assign Native Files in a bell-curve pattern, with most Native Files concentrated in the middle Folders.
- **REQ_E-027**: `exponential` distribution shall assign Native Files in an exponential decay pattern, with most Native Files concentrated in the first few Folders.
- **REQ_E-028**: The application must support distributing Native Files into a user-specified number of Folders (from 1 to 100), defaulting to 1.
<!-- FR-003, FR-004: Reserved — functional areas covered by legacy FR_E-003 (Archive Creation) and FR_E-004 (Load File Generation). Skipped to avoid collisions when the modern sequence was introduced. -->

### FR-005: Target Zip Size via In-File Padding
- **REQ-021**: A new optional command-line argument `--target-zip-size <size>` shall be introduced.
- **REQ-022**: The application must exit with a validation error if `--target-zip-size` is specified without the `--count` argument. (Amended for Source-Driven Generation, §20: with `--input-csv`/`--directory-template`, the Source Record count satisfies this requirement; padding is distributed across the source File Types.)
- **REQ-023**: When both `--target-zip-size` and `--count` are used, the tool must calculate the amount of uncompressible padding needed for each Native File to meet the final compressed --target-zip-size.
- **REQ-024**: The tool must append the calculated amount of random (non-compressible) data to each of the count Native Files' content before they are added to the Archive for compression.
- **REQ-025**: The final generated Archive size must fall within a +/- 10% tolerance of the --target-zip-size. This is the final success criterion for the operation. After generation, the tool verifies the final archive size against the target: within tolerance it reports success, and outside tolerance it emits a warning to stderr with the actual size and deviation (it does not hard-fail, since compression variance can legitimately exceed the tolerance).
- **REQ-026**: The application must perform a pre-check to estimate the minimum possible compressed size of the requested files. If this estimated minimum size already exceeds the --target-zip-size, the tool must exit immediately with a clear error message to prevent an impossible task from running.

### FR-006: Inclusive Load File
- **REQ-027**: A new optional command-line argument `--include-load-file` shall be introduced.
- **REQ-028**: When this flag is specified, the generated Load File must be included in the root of the output Archive.
- **REQ-029**: When this flag is specified, the Load File must not be created as a separate file in the output directory.

### FR-007: Multiple Load File Formats
- **REQ-036**: A new optional command-line argument `--load-file-format <format>` shall be introduced.
- **REQ-037**: The tool shall support multiple Load File formats as specified in Section 8: `dat` (default), `opt`, `csv`, `edrm-xml`, and `concordance`. Note: `concordance` is a **distinct** format (every field quote-wrapped, ASCII 20-delimited database-import variant with BEGATTY/ENDATTY/CONTROLNUMBER/PATH columns), NOT an alias of `dat`. See Section 8.7.
- **REQ-038**: Each format shall conform to industry-standard specifications defined in Section 8 (Load File Format Standards).

### FR-008: Bates Numbering System
- **REQ-039**: New optional command-line arguments for Bates numbering shall be introduced:
  - `--bates-prefix <prefix>`: Prefix for Bates numbering (e.g., "CLIENT001"), maximum 200 UTF-8 bytes per element
  - `--bates-start <number>`: Starting number for Bates numbering. Must be non-negative (>= 0). Defaults to 1
  - `--bates-digits <number>`: Number of digits for Bates numbering. Must be between 1 and 20. Defaults to 8
- **REQ-040**: When Bates numbering is enabled, the Load File must include a `Bates Number` column.
- **REQ-041**: Bates numbers shall be formatted as `{PREFIX}{PADDED_NUMBER}` where the number is zero-padded to the specified digit count.
- **REQ-042**: Bates numbers must increment sequentially for each Native File generated.
- **REQ-239**: An opt-in page-level Bates mode shall be introduced via `--bates-page-suffix`. The flag takes no value, requires `--bates-prefix` (otherwise validation fails with `--bates-page-suffix requires --bates-prefix.`), and is off by default, leaving default Bates numbering unchanged. When enabled, every Native File, including a one-page document, emits page-level Bates numbers `{PREFIX}{PADDED_NUMBER}_{NNN}` (for example `ABC00000001_001`, `ABC00000001_002`), so platforms group them as pages of one document:
  - OPT Load Files (Standard, Loadfile-Only, and Production Set) emit one record per page keyed by the page-level Bates number, with the document break and page count on the first page.
  - Production Set page images are written one per page as `{page-level Bates number}.tif` (for example `IMAGES/VOL001/ABC00000001_001.tif`), so each image name matches its OPT image key.
  - Realistic TIFF endorsement bands show the page-level Bates number for one-page documents (REQ-238).
  - DAT, CSV, Concordance, and EDRM-XML Bates numbers, Production Manifest Bates ranges, Attachment child Bates numbers, and REDACTED image names stay document-level.
- **REQ-240**: Bates configuration that exceeds a documented review platform limit shall print a `Warning:` line to stderr before generation starts, once the document count is known (so a source-driven run is checked against its Source Record count). It shall not fail validation or change any generated value. A run that fails another configuration check prints no platform warning. The checked limits are:
  - Everlaw prefix: a prefix longer than 36 characters. Each prefix a run numbers with is checked: the primary prefix for a Standard run, and each **Rolling Production Set** prefix (from a comma-separated `--bates-prefix` list) for a Production Set.
  - Everlaw Bates number: a Bates number longer than 16 characters, excluding the prefix. The width is the larger of `--bates-digits` and the widest generated number of each run, plus the `_NNN` suffix when `--bates-page-suffix` is set. The suffix is an underscore plus at least three digits, with more digits when the largest page count in `--tiff-pages` reaches 1,000 (four characters through page 999, five at page 1,000, the largest `--tiff-pages` value). The page count applies only where page-level Bates numbers reach output: a Standard run whose TIFF output is allocated (a `--types` mix that allocates no TIFF document has none) and that writes an OPT Load File or realistic TIFF endorsements (REQ-238); a Production Set whose TIFF output is allocated, which always writes an OPT Load File; and a Loadfile-Only run that writes an OPT Load File, whether synthetic or source-driven with TIFF output (their OPT rows number pages from `--tiff-pages`; a source-driven PDF run keeps one page). Other runs, including a plain TIFF run with DAT, CSV, or Concordance Load Files, have one page per document. Without `--tiff-pages`, a TIFF document has one page, and a Loadfile-Only run's synthetic pages (1 to 10) never widen the suffix.
  - DISCO range: a Bates range spanning more than 30,000 Bates numbers, from the first through the last Bates number of a run (one Bates number per document). A Standard run covers `--bates-start` through the `--count` documents; each generated **Rolling Production Set** is checked separately. The range check counts document-level Bates numbers, not pages.
  - Configurations without Bates flags print no platform warnings.

### FR-009: Multipage TIFF Support
- **REQ-043**: A new optional command-line argument `--tiff-pages <min-max>` shall be introduced.
- **REQ-044**: The argument accepts a range specification (e.g., "1-20") to define the minimum and maximum page count.
- **REQ-045**: When `--type tiff` is specified with `--tiff-pages`, each TIFF Native File shall have a random page count within the specified range.
- **REQ-046**: When `--tiff-pages` is specified (with `--type tiff`), the Load File must include a `Page Count` column indicating the number of pages in each TIFF file. When `--tiff-pages` is omitted, no `Page Count` column is emitted, preserving backward-compatible output (see REQ-047).
- **REQ-047**: The default page range shall be "1-1" (single page) for backward compatibility. Note: this default applies to Standard mode only. Loadfile-Only OPT defaults to random 1-10 per document when --tiff-pages is omitted.
- **REQ-238**: An opt-in realistic TIFF emission mode shall be introduced via `--tiff-realism <mode>` (with values `none`, `standard`, `group4`, or `uncompressed`) and convenience flags `--with-tiff-realism` and `--realistic-tiff` (aliases for `--tiff-realism standard`; an explicit `--tiff-realism` value takes precedence over them regardless of flag order), optionally accompanied by `--tiff-compression <group4|uncompressed>`. `--tiff-compression` shall be rejected when realism is not enabled, and `--tiff-compression` shall be rejected when it differs from an explicit `--tiff-realism` value of `group4` or `uncompressed` (`--tiff-realism standard` accepts either compression):
  - When realism is enabled, TIFF files and Production Set page images shall be emitted as valid bitonal (1-bit monochrome min-is-white) TIFF files conforming to baseline TIFF and ITU-T T.6 (CCITT Group 4 Fax) specifications at 300 DPI (2550 x 3300 US Letter standard), with compliant IFD tags (`ImageWidth=2550`, `ImageLength=3300`, `BitsPerSample=1`, `Compression=4` or `1`, `PhotometricInterpretation=0`, `StripOffsets`, `SamplesPerPixel=1`, `RowsPerStrip=3300`, `StripByteCounts`, `XResolution=300/1`, `YResolution=300/1`, `ResolutionUnit=2`, `PageNumber`, `Software="Zipper"`).
  - Each page raster carries a burned-in Bates endorsement band in the bottom margin rendering the page's Bates number (or Control Number) via an embedded deterministic 5x7 glyph set. When a label is too wide for the band at full glyph size, the glyphs are scaled down so labels up to 400 characters are not clipped and consecutive page labels stay visually distinct. The glyph set covers printable ASCII only; other characters burn in as `?`.
  - Multi-page documents emit distinct single-page TIFF files per page in Production Sets (e.g., `DOC001_001.tif`, `DOC001_002.tif`), each bearing its distinct page-specific Bates number (`DOC001_001`, `DOC001_002`), or chained IFDs in multi-page TIFF native files.
  - Standard image viewers (including libtiff-based decoders) open and decode the images without errors or line-length desynchronization.
  - Realism flags do not change `--loadfile-only` output, because Loadfile-Only generation emits no native files.
  - When `--tiff-realism` is omitted or set to `none`, TIFF generation maintains 100% byte-identical output parity to legacy precomputed placeholder blobs (`PlaceholderFiles.GetContent("tiff")`), satisfying Critical Rule 6.

## 3. Technical Requirements

- **Framework**: .NET 10.
- **Interface**: Command-line application.
- **Dependencies**:
  - `System.Text.Encoding.CodePages` - For ANSI encoding support
  - `SixLabors.ImageSharp` - For TIFF image generation
  - `ClosedXML` - For XLSX spreadsheet generation
  - `DocumentFormat.OpenXml` - For DOCX document generation
  - `System.Drawing.Common` - For image processing
- **Performance**: The application must be designed to stream data directly to the Archive without storing intermediate files on disk, minimizing memory and disk space usage.
- **Parallel Processing**: The application must support parallel file generation with configurable worker pools to optimize performance on multi-core systems.
- **Memory Management**: The application must implement object pooling and buffered I/O to reduce garbage collection pressure and improve throughput.
- **Performance Monitoring**: The application must provide real-time progress tracking, performance metrics, and ETA calculations during file generation.

## 4. Command-Line Arguments

> [!NOTE]
> Additional arguments for Load File formats, column profiles, Loadfile-Only Mode, Chaos Engine, benchmarking, and production sets are defined in Sections 9 through 16.

- `--type <pdf|jpg|tiff|eml|docx|xlsx>`: (Required unless `--loadfile-only`, `--production-set`, `--types`, `--input-csv`, `--directory-template`, `--compare-production-manifests`, `--archive-test-suite`, `--overlay-sequence`, `--capture-shape`, or `--regenerate-from-shape`) The type of Native File to generate. Defaults to `pdf` when optional.
- `--count <number>`: (Required unless `--input-csv`, `--directory-template`, `--compare-production-manifests`, `--archive-test-suite`, `--overlay-sequence`, `--capture-shape`, or `--regenerate-from-shape`) The total number of Native Files to generate (`0` is allowed only with `--chaos-scenario adversarial-values`).
- `--output-path <directory>`: (Required for generation, `--archive-test-suite`, `--overlay-sequence`, and `--regenerate-from-shape`; unused by `--compare-production-manifests`, `--capture-shape`, `--benchmark`, `--zip-workload`, `--chaos-list`, and `--version`) The directory where the output Archive and Load File will be saved.
- `--folders <number>`: (Optional) The number of Folders to distribute Native Files into. Defaults to 1. Must be between 1 and 100.
- `--encoding <UTF-8|UTF-16|ANSI>`: (Optional) The text encoding for the Load File. Defaults to UTF-8. `ANSI` corresponds to the Windows-1252 code page.
- `--explain-request`: Validate an ordinary Generation Request and print its Generation Mode, File Type or File Type Mix, Load File formats, output encoding, and Metadata Columns setting with their origins. Exit before generating files. Do not print source paths or Source Metadata.
- `--distribution <proportional|gaussian|exponential>`: (Optional) The distribution pattern for Native Files across Folders. Defaults to `proportional`.
- `--with-metadata`: (Optional) Generates a Load File with additional metadata columns (Custodian, Date Sent, Author, File Size, Compression Method). Compression Method is additionally Email-intrinsic and appears for Email records without this flag; see REQ-001 for the per-format exclusions.
- `--with-text`: (Optional) Generates a corresponding extracted text file for each document and adds the path to the Load File.
- `--attachment-rate <number>`: (Optional) When type is `eml`, specifies the percentage of Emails (0-100) that will receive a random Native File as an Attachment. Defaults to 0.
- `--target-zip-size <size>`: (Optional, Requires --count) Specifies a target size for the final Archive (e.g., 500MB, 10GB).
- `--include-load-file`: (Optional) Includes the generated Load File in the root of the output Archive.
- `--load-file-format <dat|opt|csv|edrm-xml|xml|concordance>`: (Optional) The format of the Load File. Defaults to `dat`. See [Section 8](#8-load-file-format-standards-e-discovery-industry-specifications) for format specifications and [Section 9](#9-updated-command-line-arguments) for format aliases. Note: `concordance` is a distinct database-import variant, NOT an alias of `dat` (see [Section 8.7](#87-concordance-database-import-format-specification)).
- `--bates-prefix <prefix>`: (Optional) Prefix for Bates numbering, maximum 200 UTF-8 bytes per element.
- `--bates-start <number>`: (Optional) Starting number for Bates numbering. Defaults to 1.
- `--bates-digits <number>`: (Optional) Number of digits for Bates numbering. Defaults to 8.
- `--bates-page-suffix`: (Optional) Page-level Bates numbers (`{Bates}_NNN`) for every document, including one-page documents (REQ-239). Requires `--bates-prefix`; takes no value.
- `--tiff-pages <min-max>`: (Optional) Page count range for TIFF files (e.g., "1-20"). Defaults to "1-1".
- `--tiff-realism <none|standard|group4|uncompressed>`: (Optional) Opt-in realism mode for TIFF emission (REQ-238). Defaults to `none`.
- `--with-tiff-realism`: (Optional) Convenience flag to enable standard realistic TIFF emission (alias for `--tiff-realism standard`).
- `--realistic-tiff`: (Optional) Alias for `--with-tiff-realism`.
- `--tiff-compression <group4|uncompressed>`: (Optional) Compression scheme for realistic TIFFs (REQ-238). Defaults to `group4`, or `uncompressed` under `--tiff-realism uncompressed`.
- `--tiff-byte-order <ii|mm>`: (Optional) Byte order of realistic TIFFs (REQ-241): `ii` (little-endian) or `mm` (big-endian). Defaults to `ii`. Requires realism.
- `--compression <store|deflate|bzip2>`: (Optional) The compression method for output Archives. Defaults to `deflate`. `store` writes uncompressed entries. `bzip2` writes method 12 entries. `deflate64` is recognized but unsupported.
- `--archive-test-suite <smoke|compatibility|malformed|security|encoding|directory-workload|all>`: (Optional) Predefined Archive Test Fixture suite to generate. Requires `--output-path` pointing to a non-existent directory. Accepts only `--archive-test-suite`, `--archive-test-cases`, `--seed`, `--output-path`; all other generation flags rejected.
- `--archive-test-cases <key,key,...>`: (Optional) Comma-separated list of Archive Test Case keys to filter fixture generation.
- `--overlay-sequence`: (Optional) Publish a first Concordance DAT Load File plus Relativity Desktop Client Append, Overlay, and Append/Overlay corrections with `expected-end-states.json`. Requires `--seed` and `--output-path` pointing to a non-existent directory. Accepts only `--overlay-sequence`, `--seed`, `--output-path`; all other generation flags rejected.

## 5. Testing

A test suite is provided to ensure that all command-line options function correctly. The following requirements apply to the test suite:

-   **Cross-Platform Compatibility**: The test suite must be runnable on Windows, macOS, and Linux.
-   **Test Coverage**: The test suite must cover all "sunny day" scenarios for each command-line switch.
-   **Output Verification**: Tests must not only execute the command but also verify the integrity and correctness of the output files (e.g., checking file counts, load file headers, and content structure).
-   **Pre-Commit Check**: The test suite must be run and pass before any code is committed to the repository.
-   **CI/CD Integration**: The test suite will be automatically run by a GitHub Actions workflow on every push and pull request to the `main` branch.

## 6. Pre-Commit Hook

To enforce the pre-commit testing requirement, the repository will include a script to set up a pre-commit hook.

-   **Setup Script**: The repository must include a script (`setup-hook.sh` for Linux/macOS, `setup-hook.bat` for Windows) that installs the pre-commit hook.
-   **Hook Logic**: The pre-commit hook will execute the test suite and abort the commit if any tests fail.

## 7. Versioning

### FR-024: Semantic Versioning and Release Automation
- **REQ-030**: The application's version will follow Semantic Versioning in the format `MAJOR.MINOR.PATCH`.
- **REQ-031**: Version numbers are managed through Git tags (e.g., `v1.2.3`). When a PR is merged to `main`, the CI/CD pipeline automatically reserves the next available patch version once for that source SHA. Recovery reuses that reservation, never allocates another version to the same source.
- **REQ-032**: Manual version control is supported by pushing specific stable tags (e.g., `git tag v1.1.0 && git push origin v1.1.0`). The tag pipeline tests and publishes that exact version and source SHA without incrementing it.
- **REQ-033**: On every push to the `main` branch, the CI/CD pipeline will build the application, embedding a development version (next patch from the latest tag with a `-dev` suffix) into the assembly as the `InformationalVersion`. On tag pushes (`v*`), the pipeline embeds the exact tag version.
- **REQ-034**: The application must display its full version string when invoked with `--version` (or equivalent version flag), and must embed it as the assembly `InformationalVersion` so it appears in diagnostic output. Assembly/File versions use its numeric `MAJOR.MINOR.PATCH.0`; CI also embeds the source SHA as assembly `SourceRevisionId` metadata without changing the displayed version. It need not print a startup banner on normal invocations.
- **REQ-035**: The CI/CD pipeline will automatically create a new GitHub Release for each successful, current `main` branch build. The release tag and title will be named according to the reserved stable version (e.g., `v1.2.3`). Main's development build remains distinct from the stable release candidate. A durable draft intent records source SHA, version, accepted artifact identities, original artifact run, and completion state. Only native, self-contained binaries that pass version/metadata, invalid-invocation, Standard, Loadfile-Only, and Production Set acceptance may be uploaded. All three remote assets must match the accepted SHA-256 hashes before the release becomes public. Interrupted publication resumes the same intent; completed retries are no-ops. Recovering an older main SHA must not promote it as the newest release.

---

## 8. Load File Format Standards (E-Discovery Industry Specifications)

This section documents industry-standard Load File formats used by major e-discovery platforms. These specifications inform the implementation of the `--load-file-format` feature and ensure broad platform compatibility.

### 8.1 Overview of Load File Types

| Format | Extension | Primary Purpose |
|--------|-----------|----------------|
| Concordance DAT | `.dat` | Metadata and document data |
| Opticon | `.opt` | Image cross-references (page-level) |
| EDRM XML | `.xml` | Vendor-neutral data interchange |
| Concordance (DB import) | `.dat` | Fully quote-wrapped database-import variant (`--load-file-format concordance`), distinct from `dat`. See Section 8.7. |
| CSV | `.csv` | RFC 4180 comma-separated values (`--load-file-format csv`). See Section 8.8. |

### 8.2 Concordance DAT Format Specification

**Loadfile-Only identity with Bates numbering.** For generated parent documents, join on the document Bates Number. The legacy DAT Control Number and EDRM-XML DocID carry this value. CSV and Concordance retain their synthetic DOC Control Number and expose the join key in BATES NUMBER and BATES. Group OPT pages by document break and remove only the final page suffix when present to recover the key. For a profile, use its selected Bates field when present. A custom schema omitting the key cannot guarantee this join.

The no-profile DAT is a compatibility exception to REQ-040 and REQ-046. It has no separate Bates Number or Page Count and retains a synthetic PDF File Path even for TIFF. Profile DAT includes PAGECOUNT only when selected. The built-in full profile uses the requested extension and a synthetic NATIVES path. CSV, Concordance and EDRM-XML use a separate synthetic folder path, identify the type through its extension and carry the TIFF page count with explicit `--tiff-pages`. These paths describe no delivered Native Files. See the REQ-058 table for OPT expansion and non-TIFF behavior.

The Concordance DAT format is the most widely used Load File format in e-discovery. It is a delimited text file containing metadata and document information.

#### Structure
- **Encoding**: UTF-8 (preferred), UTF-8 without BOM, ASCII (Windows-1252), or UTF-16. Note: Zipper's `UTF-8` output emits a BOM; loaders requiring "UTF-8 without BOM" must strip it on import (see REQ_E-019).
- **Header Row**: First line contains field names (strongly recommended)
- **Records**: Each subsequent line represents a single document
- **Text Qualifier**: Used to enclose field values containing delimiters

#### Standard Delimiters (ASCII Characters)

| Purpose | ASCII Code (Decimal) | Character | Symbol |
|---------|---------------------|-----------|--------|
| Field Separator | 20 | DC4 | (non-printable; shown as ¶ in many e-discovery tools) |
| Quote/Text Qualifier | 254 | Latin Small Letter Thorn | þ |
| Newline within field | 174 | Registered Trademark | ® |
| Multi-Value Separator | 59 | Semicolon | ; |
| Nested Value Separator | 92 | Backslash | \ |

> [!NOTE]
> While these are the standard defaults, some platforms allow custom delimiters. When generating DAT files, use the standard delimiters for maximum compatibility.

#### Required Fields
- **Unique Identifier**: Every Load File must have a unique document identifier (e.g., `Control Number`, `DOCID`, `Bates Number`)
- **File Path**: Relative path to the Native File within the Archive/production

#### Common Metadata Fields

| Field Name | Purpose | Example |
|------------|---------|---------|
| `DOCID` | Unique document identifier | `ABC001_00001` |
| `BEGBATES` or `BegDoc` | Beginning Bates number | `ABC001_00001` |
| `ENDBATES` or `EndDoc` | Ending Bates number | `ABC001_00005` |
| `BEGATTACH` | Beginning of attachment range | `ABC001_00001` |
| `ENDATTACH` | End of attachment range | `ABC001_00010` |
| `PARENT_DOCID` | Parent document ID (for families) | `ABC001_00001` |
| `ITEMPATH` or `File Path` | Relative path to native file | `NATIVES\DOC001.pdf` |
| `TEXTPATH` | Relative path to extracted text | `TEXT\DOC001.txt` |
| `Custodian` | Document custodian | `John Smith` |
| `DateSent` | Email sent date | `2024-01-15` |
| `Author` | Document author | `Jane Doe` |
| `From` | Email sender | `sender@example.com` |
| `To` | Email recipients | `recipient@example.com` |
| `CC` | Email CC recipients | `cc@example.com` |
| `BCC` | Email BCC recipients | `bcc@example.com` |
| `Subject` | Email subject | `Re: Project Update` |

#### Platform Compatibility Notes

- Header rows strongly recommended but not always mandatory
- Field order is generally flexible
- An identifier field is required for each Load
- Column headers in ALL CAPITAL LETTERS recommended for maximum compatibility
- `DOCID` column required with unique values
- Native File path column should be named `ITEMPATH`
- `PARENT_DOCID` required for family relationships
- Date formats may need configuration during import
- Prefer ASCII or UTF-8 encoding
- All paths should be relative to production root

#### Conditional Column Ordering
**Non-EML Output:**
- **Standard mode:** Control Number, File Path, [if `--types` mix] File Type, [if metadata] Custodian, Date Sent, Author, File Size, Compression Method, [if `--with-collection-metadata`] Data Source, Collection Date, De-Nisted, Dedupe Group ID, Processing Status, [if `--bates-prefix`] Bates Number, [if type=tiff + `--tiff-pages`] Page Count, [if `--with-text`] Extracted Text, [if `--with-families`] BEGATTACH, ENDATTACH, PARENTDOCID, [if `--with-threading`] Thread ID, Inclusive, Thread Parent, [if `--hash-mode`] MD5HASH / SHA1HASH / SHA256HASH
- **Production Set mode:** DOCID, BATES_NUMBER, VOLUME, NATIVE_PATH, TEXT_PATH, IMAGE_PATH, CUSTODIAN, DATE_CREATED, FILE_SIZE, FILE_TYPE, [if `--redacted-production`] REDACTED_IMAGE_PATH, REDACTED_TEXT_PATH, NATIVE_WITHHELD, REDACTION_REASON, [if `--with-families`] BEGATTACH, ENDATTACH, PARENTDOCID, [if `--with-threading`] Thread ID, Inclusive, Thread Parent, [if `--hash-mode`] MD5HASH / SHA1HASH / SHA256HASH
- **Loadfile-Only (no profile):** Control Number, File Path, Custodian, Date Sent, Author, File Size, [if metadata] Compression Method, EmailSubject, EmailFrom, EmailTo, EmailCC, EmailSentDate, ExtractedText, [if `--with-families`] BEGATTACH, ENDATTACH, PARENTDOCID, [if `--with-threading`] Thread ID, Inclusive, Thread Parent, [if `--hash-mode simulated`] MD5HASH / SHA1HASH / SHA256HASH

**EML Output (`--type eml`):**
- **Standard mode:** Control Number, File Path, [if `--types` mix] File Type, Custodian, Date Sent, Author, File Size, Compression Method, To, From, CC, Subject, Sent Date, Attachment, [if `--with-collection-metadata`] Data Source, Collection Date, De-Nisted, Dedupe Group ID, Processing Status, [if `--bates-prefix`] Bates Number, [if tiff in mix + `--tiff-pages`] Page Count, [if `--with-text`] Extracted Text, [if `--with-families`] BEGATTACH, ENDATTACH, PARENTDOCID, [if `--with-threading`] Thread ID, Inclusive, Thread Parent, [if `--hash-mode`] MD5HASH / SHA1HASH / SHA256HASH
- **Production Set mode:** DOCID, BATES_NUMBER, VOLUME, NATIVE_PATH, TEXT_PATH, IMAGE_PATH, CUSTODIAN, DATE_CREATED, FILE_SIZE, FILE_TYPE, [if `--redacted-production`] REDACTED_IMAGE_PATH, REDACTED_TEXT_PATH, NATIVE_WITHHELD, REDACTION_REASON, Attachment, EmailSubject, EmailFrom, EmailTo, EmailCC, EmailSentDate, [if `--with-families`] BEGATTACH, ENDATTACH, PARENTDOCID, [if `--with-threading`] Thread ID, Inclusive, Thread Parent, [if `--hash-mode`] MD5HASH / SHA1HASH / SHA256HASH
- **Loadfile-Only (no profile):** Control Number, File Path, Custodian, Date Sent, Author, File Size, Compression Method, EmailSubject, EmailFrom, EmailTo, EmailCC, EmailSentDate, ExtractedText, [if `--with-families`] BEGATTACH, ENDATTACH, PARENTDOCID, [if `--with-threading`] Thread ID, Inclusive, Thread Parent, [if `--hash-mode simulated`] MD5HASH / SHA1HASH / SHA256HASH

> [!NOTE]
> When `--column-profile` is specified on a Standard or Loadfile-Only DAT run (`--production-set` rejects `--column-profile` per `§10`), the profile defines the emitted DAT Columns; hash Columns appear only when the profile declares them. Without a Column Profile, Loadfile-Only child Attachment rows emit empty hash values because no Native File bytes exist for them.

### 8.3 Opticon (OPT) Format Specification

The Opticon format is a page-level Load File that links Bates numbers to image file locations, defining document boundaries.

#### Structure
- **Encoding**: ANSI/Western European (Windows-1252) — Unicode NOT supported in most platforms
- **Header Row**: None (no header row)
- **Delimiter**: Comma (`,`) or Tab
- **Records**: One line per image page

#### Column Structure (7 Columns - Fixed Layout)

Note: OPT format uses a 7-column fixed layout (no header): Bates, Volume, ImagePath, DocBreak, empty, empty, PageCount.

| Column | Name | Description | Example |
|--------|------|-------------|---------|
| 1 | Image Key | Page identifier/Bates number | `ABC001_00001` |
| 2 | Volume | Volume identifier (often blank) | `VOL001` or empty |
| 3 | Image Path | Full or relative path to image | `IMAGES\001\ABC001_00001.tif` |
| 4 | Document Break | "Y" if first page of document | `Y` or empty |
| 5 | Folder Break | Usually blank | empty |
| 6 | Box Break | Usually blank | empty |
| 7 | Page Count | Pages in document (first page only) | `5` or empty |

#### Example OPT File
```text
ABC001_00001,VOL001,IMAGES\001\ABC001_00001.tif,Y,,,5
ABC001_00002,VOL001,IMAGES\001\ABC001_00002.tif,,,,
ABC001_00003,VOL001,IMAGES\001\ABC001_00003.tif,,,,
ABC001_00004,VOL001,IMAGES\001\ABC001_00004.tif,,,,
ABC001_00005,VOL001,IMAGES\001\ABC001_00005.tif,,,,
ABC001_00006,VOL001,IMAGES\001\ABC001_00006.tif,Y,,,1
```

> [!IMPORTANT]
> The Document Break marker ("Y" in column 4) is critical for defining document boundaries. Incorrect marking will cause document grouping errors during import.

#### Image Format Requirements

- Single-page Group IV TIFF (most widely supported)
- Single-page JPG
- Multi-page PDF (supported by most modern platforms)
- Single-page TIFF preferred for maximum compatibility

### 8.4 EDRM XML Format Specification

The EDRM (Electronic Discovery Reference Model) XML format is a vendor-neutral standard for e-discovery data interchange.

#### Structure
- **Encoding**: UTF-8 (Unicode support)
- **Format**: XML with defined schema (XSD)
- **Current Version**: 1.2 (with v2.0 in development)

#### Key Elements

| Element | Purpose |
|---------|---------|
| `Root` | Document root element |
| `Batch` | Container for a batch of documents |
| `Document` | Individual document record |
| `File` | File reference with type (Native, Image, Text, Redacted) |
| `ExternalFile` | Reference to external file with path, size, hash |
| `InlineContent` | Embedded content within XML |
| `Tags` | Metadata tags container |
| `Tag` | Tagging/coding information |

#### Example EDRM XML
```xml
<?xml version="1.0" encoding="utf-8" standalone="yes"?>
<Root DataInterchangeType="Export" MajorVersion="1" MinorVersion="2">
  <Batch>
    <Document DocID="DOC00000001">
      <Files>
        <File FileType="Native">
          <ExternalFile FilePath="NATIVES/DOC001.pdf" FileName="DOC001.pdf" FileSize="125678" Hash="abc123..."/>
        </File>
        <File FileType="Text">
          <ExternalFile FilePath="TEXT/DOC001.txt" FileName="DOC001.txt" FileSize="123" Hash="def456..."/>
        </File>
      </Files>
      <Tags>
        <Tag TagName="Custodian" TagValue="John Smith"/>
        <Tag TagName="Author" TagValue="Jane Doe"/>
        <Tag TagName="DateSent" TagValue="2024-01-15T10:30:00Z"/>
      </Tags>
    </Document>
  </Batch>
</Root>
```

> [!TIP]
> EDRM XML is self-describing, flexible, and extensible, making it ideal for complex data transfers where maximum interoperability is required.

### 8.5 Format Support Summary

| Feature | Support Level |
|---------|---------------|
| DAT Import | Universal |
| OPT Import | Universal |
| EDRM XML | Widely supported |
| UTF-8 DAT | Universal |
| UTF-8 OPT | Limited (ANSI preferred) |
| Multi-page TIFF | Limited |
| Multi-page PDF | Widely supported |

### 8.6 Implementation Requirements for Zipper

Based on the above research, the following requirements apply to the Zipper Load File generation feature:

#### FR-010: Extended Load File Format Support

- **REQ-048**: The `--load-file-format` argument shall support the following formats: `dat`, `opt`, `csv`, `edrm-xml`, `concordance`.
- **REQ-049**: DAT format shall use standard Concordance delimiters (ASCII 20, 254, 174) by default.
- **REQ-050**: A new argument `--dat-delimiters <standard|csv>` shall allow switching between standard Concordance delimiters and standard CSV format. Delimiter precedence, lowest to highest: Concordance defaults (ASCII 20/254/174) → `--dat-delimiters` preset (column/quote/newline only) → old-style `--delimiter-*` flags (per delimiter) → strict-prefix arguments (REQ-093). Per REQ-083, the preset and old-style flags apply only when the Load File Format is DAT; strict-prefix arguments are supported in all generation modes (REQ-093) but likewise only affect DAT-family output (OPT and CSV writers use fixed formats).
- **REQ-051**: OPT format shall use comma delimiters and ANSI encoding by default.
- **REQ-052**: EDRM-XML format shall generate well-formed XML conforming to EDRM schema version 1.2.
- **REQ-053**: **DEPRECATED** — Original requirement for CSV delimiter customization. Superseded by REQ-124.
- **REQ-054**: **DEPRECATED** — Original requirement for OPT encoding override. Superseded by REQ-059.
- **REQ-101**: `edrm-xml` and `xml` shall be treated as aliases: `xml` maps to the same EDRM XML v1.2 output as `edrm-xml`. `concordance` is NOT an alias of `dat`; it is a distinct format with its own writer producing database-import output with a different column set. It defaults to fully quote-wrapped fields and ASCII 20 delimiters (see Section 8.7).
- **REQ-124**: The `csv` format shall respect the `--encoding` argument for its output encoding, defaulting to UTF-8.

#### FR-011: Multi-Format Output

- **REQ-055**: A new argument `--load-file-formats <format1,format2,...>` (plural) shall allow generating multiple Load File formats simultaneously.
- **REQ-056**: When `--load-file-formats` is specified, all distinct requested formats shall be generated to the output directory, or into the Archive when `--include-load-file` is enabled in Standard Mode. In Standard Mode, when both DAT and Concordance are selected, Concordance uses `.concordance.dat`.

#### FR-012: OPT File Generation

- **REQ-057**: When `--type tiff` or `--type jpg` is used **and no Load File format is explicitly selected** (neither `--load-file-format` nor `--load-file-formats` is passed), the tool shall automatically generate both a DAT and an OPT file. If an explicit format is selected, only that format is produced and auto-OPT generation is suppressed (e.g. `--type tiff --load-file-format edrm-xml` yields EDRM-XML only). Note: PDF Native Files do NOT trigger automatic OPT generation as they are treated as Native Files, not page-level images.
- **REQ-058**: The OPT file shall correctly mark document breaks for multi-page documents (when `--tiff-pages` is used). For multi-page TIFFs, page-level Bates numbers shall use suffixes (e.g., `ABC001_00001_001`, `ABC001_00001_002`). Note: in `--loadfile-only` OPT mode there are no real Native Files, so page counts are synthetic — when `--tiff-pages` is supplied the page count is drawn from that range, otherwise it defaults to a synthetic multi-page distribution (random 1–10 pages per document), independent of the REQ-047 `1-1` Native-File default. Similarly, in `--loadfile-only` mode with an explicit `--column-profile` containing a `PAGECOUNT` column, when `--type tiff` and `--tiff-pages` are specified, page counts are drawn from the configured `--tiff-pages` range (matching companion OPT output); when `--tiff-pages` is omitted or `--type` is non-TIFF, page counts default to random 1–10 pages per document.

| Mode | Format | `--tiff-pages` Default | `--tiff-pages` Configured |
|------|--------|------------------------|---------------------------|
| Standard | OPT | `1-1` (single page) | Configured range |
| Standard | DAT | No PAGECOUNT column | Configured range (`Page Count` column) |
| Loadfile-Only | OPT | Random `1-10` | Configured range |
| Loadfile-Only | DAT | No PAGECOUNT column | No PAGECOUNT column (profile required) |
| Loadfile-Only (Profile) | DAT | Random `1-10` (if column exists) | Configured range (if column exists and `--type tiff`) |
- **REQ-059**: OPT files shall default to ANSI (Windows-1252) encoding for maximum platform compatibility. An explicit `--encoding` argument overrides this default (e.g. to UTF-8 or UTF-16), consistent with REQ-051's "by default" wording; note that UTF-8/UTF-16 OPT has limited platform support (Section 8.5).

#### FR-013: Family Relationship Support

- **REQ-060**: A new argument `--with-families` shall generate parent-child document relationships.
- **REQ-061**: When `--with-families` is specified, the Load File shall include `BEGATTACH`, `ENDATTACH`, and `PARENTDOCID` columns (or corresponding relationships). Note: the industry-reference table in Section 8.2 spells this `PARENT_DOCID`, but Zipper emits `PARENTDOCID` (no underscore) to match its built-in column profiles. Family columns/relationships are supported in DAT, CSV, Concordance, and EDRM-XML formats across Standard, Production Set, and Loadfile-Only modes.
- **REQ-062**: When `--with-families` is specified, every emitted Email Attachment shall be linked as a child of its parent Email document. This includes multiple placeholder Attachments and nested `message/rfc822` Attachments emitted by MIME Realism. Each child shall have a unique sequential family identifier, and Archive/Production Set child files, Load File records or EDRM-XML relationships, audit counts, and Production Manifest counts shall include every child. When `--with-text` is also specified, each Attachment shall have a unique Extracted Text companion path.
- **REQ-122**: When `--with-families` is specified without `--type eml` or with `--attachment-rate 0`, a soft warning shall be emitted to stderr, but the execution shall not be rejected.

#### FR-014: Column Profile System

- **REQ-063**: A new argument `--column-profile <name|path>` shall be introduced to specify metadata columns.
- **REQ-064**: The argument shall accept either a built-in profile name or a path to a custom JSON profile file.
- **REQ-065**: Column profiles shall be embedded in the application binary as resources.
- **REQ-066**: If `--column-profile` is not specified, only base columns (Control Number, File Path) shall be included in the Load File. The `--with-metadata` flag adds its columns independently.
- **REQ-067**: **DEPRECATED** — Original requirement for custom field naming. Superseded by REQ-121.
- **REQ-076**: When both `--column-profile` and `--with-metadata` are specified, the profile columns take precedence, and `--with-metadata` is ignored with a warning.
- **REQ-077**: When `--type eml` is specified (or `eml` participates in `--types`), email-intrinsic columns (`To`, `From`, `CC`, `Subject`, `Sent Date`, `Attachment` in Standard/CSV/Concordance/EDRM-XML; `Attachment`, `EmailSubject`, `EmailFrom`, `EmailTo`, `EmailCC`, `EmailSentDate` in Production Set DAT; `EmailSubject`, `EmailFrom`, `EmailTo`, `EmailCC`, `EmailSentDate` in non-profile Loadfile-Only DAT) are included regardless of `--with-metadata`, and in CSV/Concordance/EDRM-XML regardless of `--column-profile`. When an explicit `--column-profile` is used with DAT output, the profile defines the emitted DAT columns.
- **REQ-078**: Custom profiles shall have a maximum of 200 columns. Profiles exceeding this limit shall produce a validation error.
- **REQ-079**: Custom profile JSON shall be validated on load. Invalid JSON or missing required fields shall produce a descriptive error message.
- **REQ-080**: The following built-in profiles shall be provided:

| Profile Name | Column Count | Description |
|-------------|--------------|-------------|
| `minimal` | 5 | Basic fields: DOCID, FILEPATH, CUSTODIAN, DATECREATED, FILESIZE |
| `standard` | 24 | Common e-discovery fields |
| `litigation` | 48 | Full litigation support |
| `full` | 138 | Maximum field coverage |


- **REQ-121**: The column profile system shall support a `fieldNamingConvention` property (UPPERCASE, PascalCase, lowercase, snake_case) to control the casing of headers in the generated Load Files. If not specified, the original names defined in the profile or internal defaults shall be preserved.

```json
{
  "name": "profile-name",
  "description": "Profile description",
  "version": "1.0",
  "fieldNamingConvention": "UPPERCASE|PascalCase|lowercase|snake_case",
  "settings": {
    "emptyValuePercentage": 15,
    "multiValueDelimiter": ";",
    "dateFormat": "yyyy-MM-dd"
  },
  "dataSources": {
    "custodians": { "count": 25, "distribution": "pareto" },
    "departments": ["Legal", "Finance", "HR"]
  },
  "columns": [
    {
      "name": "FIELDNAME",
      "type": "text|longtext|date|datetime|number|boolean|coded|email|identifier",
      "required": false,
      "emptyPercentage": 10,
      "multiValue": false,
      "dataSource": "custodians",
      "range": { "min": 0, "max": 100 },
      "distribution": "uniform|gaussian|exponential|pareto|weighted"
    }
  ]
}
```

#### FR-015: Data Generation with Distribution Patterns

- **REQ-068**: The application shall support the following distribution patterns for data generation:
  - `uniform`: Equal probability for all values
  - `gaussian`: Bell curve distribution (most values in middle)
  - `exponential`: Most values at low end, few at high end
  - `pareto`: 80/20 rule (few values dominate)
  - `weighted`: Custom weights per value

- **REQ-069**: Data sources (e.g., custodians) shall be pre-generated and reused across documents following the specified distribution pattern.
- **REQ-070**: A new argument `--seed <number>` shall allow reproducible random data generation. This applies both to Load File content and EML pipeline generation.
- **REQ-071**: Per-column empty value percentages shall control the frequency of null/empty values.
- **REQ-072**: Multi-value fields shall support configurable value counts with `multiValueCount` range.

#### FR-016: Supported Column Types

- **REQ-073**: The following column types shall be supported:

| Type | Description | Generator |
|------|-------------|-----------|
| `identifier` | Unique document ID | Sequential with prefix |
| `text` | Short text (< 255 chars) | From data source or random |
| `longtext` | Long text (paragraphs) | Lorem-style generation |
| `date` | Date only | Random within range |
| `datetime` | Date and time | Random within range |
| `number` | Numeric value | Random within range |
| `boolean` | True/False value | Based on true percentage |
| `coded` | Value from list | From data source with weights |
| `email` | Email address | Generated pattern |

- **REQ-074**: Boolean fields shall support format options: `YN`, `TrueFalse`, `10`.
- **REQ-075**: Date fields shall support configurable format strings (e.g., `yyyy-MM-dd`, `MM/dd/yyyy`).

#### FR-017: Flexible DAT Delimiters

- **REQ-081**: New optional command-line arguments for custom DAT delimiters shall be introduced:
  - `--delimiter-column <char|code>`: Column/field delimiter (default: ASCII 20)
  - `--delimiter-quote <char|code>`: Quote/text qualifier (default: ASCII 254)
  - `--delimiter-newline <char|code>`: Newline replacement character (default: ASCII 174)
- **REQ-082**: Delimiter arguments shall accept:
  - Single characters (e.g., `,`, `|`, `^`)
  - ASCII decimal codes (e.g., `20`, `254`, `174`)
  - Escaped characters (e.g., `\t`, `\n`)
- **REQ-083**: Custom delimiters shall apply **only** when `--load-file-format dat` is specified.
- **REQ-084**: Custom delimiter flags shall override the `--dat-delimiters` preset if both are specified.
- **REQ-085**: Default delimiter values for DAT format are:
  - Column delimiter: ASCII 20 (Concordance standard)
  - Quote delimiter: ASCII 254 (Concordance standard)
  - Newline delimiter: ASCII 174 (Concordance standard)
- **REQ-086**: The application shall replace any newline characters (`\n`, `\r`, `\r\n`) within field values with the configured newline delimiter character to prevent Load File corruption in DAT format (`dat`). In Concordance format (`concordance`), fields are fully quote-wrapped by default and embedded newlines (`\r`, `\n`, `\r\n`) are preserved intact within field values without newline replacement.

### 8.7 Concordance (Database Import) Format Specification

The `concordance` format (`--load-file-format concordance`) is a **distinct** database-import variant, NOT an alias of `dat` (see REQ-101). It targets legacy Concordance database loaders that expect every field quote-wrapped and a fixed leading attachment-range column pair.

#### Structure
- **Extension**: `.dat` when selected without DAT in Standard Mode and `.concordance.dat` in Loadfile-Only Mode or when paired with DAT in Standard Mode
- **Encoding**: Same as `--encoding` (UTF-8 default)
- **Field Delimiter**: Configured column delimiter, default ASCII 20 (DC4)
- **Quote/Text Qualifier**: Defaults to ASCII 254 (þ), applied to every field. Use `--quote-delim none` to omit qualifiers. Use values without embedded line breaks and choose a column delimiter absent from headers and values when writing unquoted fields.
- **Header Row**: Present; field names UPPERCASE, no spaces, quote-wrapped when qualifiers are enabled
- **In-field quote escaping**: Embedded quote characters are doubled (DAT-style escaping)
- **Embedded Newlines**: Preserved intact within quote-wrapped field values (`\r`, `\n`, `\r\n` are not replaced with a newline delimiter; Concordance loaders support multiline fields within text qualifiers)

#### Conditional Column Ordering
**Concordance Standard mode:** BEGATTY, ENDATTY, CONTROLNUMBER, PATH, [if `--types` mix] FILE_TYPE, [if metadata/eml] CUSTODIAN, DATESENT, AUTHOR, FILESIZE, COMPRESSION_METHOD, [if eml] TO, FROM, CC, SUBJECT, SENTDATE, ATTACHMENT, [if `--with-collection-metadata`] DATA_SOURCE, COLLECTION_DATE, DENISTED, DEDUPE_GROUP_ID, PROCESSING_STATUS, [if --bates-prefix] BATES, [if type=tiff + --tiff-pages] PAGECOUNT, [if --with-text] TEXT_PATH, [if `--with-families`] BEGATTACH, ENDATTACH, PARENTDOCID, [if `--with-threading`] THREAD_ID, INCLUSIVE, THREAD_PARENT, [if `--hash-mode`] MD5HASH / SHA1HASH / SHA256HASH

Leading columns (always present):

| Column | Notes |
|--------|-------|
| `BEGATTY` | Beginning attachment Bates. Populated with `BegAttach` when `--with-families` is enabled; emitted empty otherwise. |
| `ENDATTY` | Ending attachment Bates. Populated with `EndAttach` when `--with-families` is enabled; emitted empty otherwise. |
| `CONTROLNUMBER` | Unique document identifier. |
| `PATH` | Relative Native File path within the Archive. |

Conditional columns append in this order when their feature is active: `FILE_TYPE` (`--types` mix), metadata (`CUSTODIAN`, `DATESENT`, `AUTHOR`, `FILESIZE`, `COMPRESSION_METHOD`), email (`TO`, `FROM`, `CC`, `SUBJECT`, `SENTDATE`, `ATTACHMENT`), collection metadata (`DATA_SOURCE`, `COLLECTION_DATE`, `DENISTED`, `DEDUPE_GROUP_ID`, `PROCESSING_STATUS`), `BATES`, `PAGECOUNT`, `TEXT_PATH`, families (`BEGATTACH`, `ENDATTACH`, `PARENTDOCID`), threading (`THREAD_ID`, `INCLUSIVE`, `THREAD_PARENT`), and hashes (`MD5HASH`, `SHA1HASH`, `SHA256HASH`).

> [!NOTE]
> `BEGATTY`/`ENDATTY` are structurally required by the format and are emitted empty unless `--with-families` is enabled.

### 8.8 CSV Format Specification

The `csv` format (`--load-file-format csv`) produces a standard RFC 4180 comma-separated values file with a `.csv` extension. It is intended for spreadsheet tools and generic importers, NOT for Concordance-style e-discovery loaders (use `dat` or `concordance` for those).

#### Structure
- **Extension**: `.csv`
- **Encoding**: Same as `--encoding` (UTF-8 default)
- **Field Delimiter**: Comma (`,`)
- **Text Qualifier**: Double quote (`"`)
- **Header Row**: Present, comma-joined. Headers default to **UPPERCASE** (e.g. `CONTROL NUMBER`, `FILE PATH`) for e-discovery platform compatibility (Section 8.2). A `--column-profile` with an explicit `fieldNamingConvention` overrides this default.
- **Line Terminator**: Platform newline in Standard mode; `--eol` in Loadfile-Only mode

#### RFC 4180 Escaping
- A field is quoted **only** if it contains a comma, a double quote, CR, or LF.
- Embedded double quotes are escaped by doubling (`"` → `""`).
- Empty values are emitted as an empty field (no quotes).

#### Conditional Column Ordering
**CSV Standard mode:** CONTROL NUMBER, FILE PATH, [if `--types` mix] FILE TYPE, [if metadata/eml] CUSTODIAN, DATE SENT, AUTHOR, FILE SIZE, COMPRESSION METHOD, [if eml] TO, FROM, CC, SUBJECT, SENT DATE, ATTACHMENT, [if `--with-collection-metadata`] DATA_SOURCE, COLLECTION_DATE, DENISTED, DEDUPE_GROUP_ID, PROCESSING_STATUS, [if --bates-prefix] BATES NUMBER, [if type=tiff + --tiff-pages] PAGE COUNT, [if --with-text] EXTRACTED TEXT, [if `--with-families`] BEGATTACH, ENDATTACH, PARENTDOCID, [if `--with-threading`] THREAD ID, INCLUSIVE, THREAD PARENT, [if `--hash-mode`] MD5HASH / SHA1HASH / SHA256HASH

#### `--load-file-format csv` vs `--dat-delimiters csv`

These are **distinct** and must not be confused (REQ-050 / REQ-037):

| | `--load-file-format csv` | `--dat-delimiters csv` |
|---|---|---|
| Writer | `CsvWriter` (RFC 4180) | DAT writer with CSV-style delimiters |
| Extension | `.csv` | `.dat` |
| Column delimiter | `,` | `,` |
| Quote | `"` (selective, RFC 4180) | `"` |
| In-field newline | preserved inside quotes | replaced with space |
| Header names | UPPERCASE by default | DAT header convention |

In short: `--load-file-format csv` selects a true CSV file; `--dat-delimiters csv` only swaps the delimiter preset of a `.dat` file and has no effect unless `--load-file-format dat` (REQ-083).

---

## 9. Updated Command-Line Arguments

The following arguments are added or modified by the Load File and column profile features:

### Load File Arguments

- `--load-file-format <dat|opt|csv|edrm-xml|xml|concordance>`: (Optional) Output format for the Load File. Defaults to `dat`. Accepts `xml` as an alias for `edrm-xml`. Note: `concordance` is a distinct database-import variant, NOT an alias of `dat` (see [Section 8.7](#87-concordance-database-import-format-specification)).
- `--load-file-formats <format1,format2,...>`: (Optional) Generate multiple Load File formats simultaneously.
- `--dat-delimiters <standard|csv>`: (Optional) Delimiter style for DAT files. Defaults to `standard` (ASCII 20/254/174).
- `--delimiter-column <char|code>`: (Optional) Custom column delimiter for DAT files. Overrides `--dat-delimiters` preset.
- `--delimiter-quote <char|code>`: (Optional) Custom quote delimiter for DAT files. Overrides `--dat-delimiters` preset.
- `--delimiter-newline <char|code>`: (Optional) Custom newline replacement for DAT files. Overrides `--dat-delimiters` preset.

> [!NOTE]
> When `--load-file-formats` is used with `--include-load-file`, all specified formats are included in the Archive.

### Column Profile Arguments

- `--column-profile <name|path>`: (Optional) Built-in profile name or path to custom JSON profile.
- `--seed <number>`: (Optional) Random seed for reproducible data generation. For Archive Test workflows, the value must be a non-negative integer and defaults to 42.
- `--date-format <format>`: (Optional) Override the date format from the profile.
- `--empty-percentage <0-100>`: (Optional) Override the global empty value percentage.
- `--custodian-count <number>`: (Optional) Override the number of custodians to generate. Maximum: 1000.

### Family Support Arguments

- `--with-families`: (Optional) Generate parent-child document relationships with appropriate columns.

---

## 10. Argument Interaction Rules

This section clarifies behavior when multiple arguments interact:

| Combination | Behavior |
|-------------|----------|
| `--with-metadata` + `--column-profile` | Profile takes precedence; `--with-metadata` ignored with warning |
| `--type eml` + any profile | Email columns (From, To, CC, Subject, Sent Date) always added |
| `--load-file-formats` + `--include-load-file` | All specified formats are included in the Archive |
| `--distribution` (folder) + profile distribution | These are independent: `--distribution` controls Folders, profile controls data values |
| `--encoding` + profile `dateFormat` | Independent: `--encoding` is file encoding, `dateFormat` is value formatting |
| `--delimiter-*` + `--dat-delimiters` | Specific delimiter flags override the preset for that delimiter only |
| `--tiff-pages` + `--column-profile` | In `--loadfile-only` mode with `--type tiff`, `--tiff-pages` controls the `PAGECOUNT` profile column values to match companion OPT output; when omitted or with non-TIFF output, defaults to random 1–10. Gated on TIFF output. |
| `--loadfile-only` + `--target-zip-size` | **Conflict**: cannot use both |
| `--loadfile-only` + `--include-load-file` | **Conflict**: cannot use both |
| `--loadfile-only` + `--production-set` | **Conflict**: cannot use both |
| `--production-set` + `--column-profile` | **Conflict**: `--column-profile` is not supported with `--production-set` |
| `--load-file-format` + `--production-set` | **Ignored**: See REQ-117. |
| `--production-set` + `--bates-prefix` | **Required**: `--bates-prefix` is mandatory when `--production-set` is used |
| `--production-zip` + `--production-set` | **Requires**: `--production-zip` cannot be used without `--production-set` |
| `--volume-size` + `--production-set` | **Requires**: `--volume-size` cannot be used without `--production-set` |
| `--col-delim`, `--quote-delim`, etc. | Supported in all modes; use `ascii:N` or `char:C` prefix |
| `--chaos-mode` | Requires `--loadfile-only`, `--production-set` with a cross-format scenario, or generating `--type eml` or `--type tiff` (REQ-094, REQ-237, REQ-241) |
| `--chaos-mode` + `--production-set` | Permitted only with cross-format scenarios (`cross-format-desync`, `broken-families`) or when generating `eml` (email anomalies) or `tiff` (TIFF anomalies); single-format Load File chaos is rejected because `--production-set` conflicts with `--loadfile-only` |
| `--chaos-mode` + `--type eml` (no `--loadfile-only`) | Permitted; on a run that generates Emails but no TIFFs, `--chaos-types` selects email types only (`mime-boundary`, `encoded-word`, `header-fold`, `rf822-depth`); `--chaos-scenario` is rejected except for Production Set cross-format scenarios (REQ-237) |
| `--chaos-mode` + `--type tiff` (no `--loadfile-only`) | Permitted; on a run that generates TIFFs but no Emails, `--chaos-types` selects TIFF types only (`tiff-dimension-lie`, `tiff-truncated-ifd`, `tiff-tag-count-lie`, `tiff-strip-offset`); `--chaos-scenario` is rejected except for Production Set cross-format scenarios (REQ-241) |
| `--chaos-mode` + EML/TIFF File Type mix (without `--loadfile-only`) | Permitted; `--chaos-types` may combine Email and TIFF types; each native handler retains only its own family; `--chaos-scenario` remains limited to Production Set cross-format runs (REQ-237, REQ-241) |
| `--tiff-byte-order` | Requires realism (`--tiff-realism`, `--with-tiff-realism`, or `--realistic-tiff`); accepts `ii` or `mm` (REQ-241) |
| `--chaos-amount`, `--chaos-types` | Require `--chaos-mode` |
| `--chaos-scenario` | Requires `--chaos-mode`; conflicts with `--chaos-types` |
| `--chaos-scenario` + format | Some scenarios require specific `--loadfile-format` |
| `--benchmark` | **Early exit**: bypasses all file generation and argument validation; runs benchmarks and exits |
| `--chaos-list` | **Early exit**: bypasses all file generation and argument validation; prints scenarios and exits |
| `--redacted-production` | Requires `--production-set`; conflicts with `--loadfile-only` |
| `--withheld-native-policy` | Requires `--redacted-production`; values: `keep-native`, `omit-native-path`, `replace-with-placeholder` |
| `--compression store` + `--target-zip-size` | Uncompressed ratio of 1.0 used for size pre-checks and padding calculations rather than default 50% (REQ-224) |
| `--compression` + `--with-metadata` / Email | Compression Method column included when `--with-metadata` is set, or automatically when Email participates (REQ-001) |
| `--archive-test-suite` / `--archive-test-cases` | **Closed flag set**: requires `--output-path` (pointing to a new directory); accepts only `--archive-test-suite`, `--archive-test-cases`, `--seed`, `--output-path`; all other generation flags, `--benchmark`, and `--chaos-list` are rejected |
| `--overlay-sequence` | **Closed flag set**: requires `--seed` and `--output-path` (pointing to a new directory); accepts only `--overlay-sequence`, `--seed`, `--output-path`; all other generation flags, `--answer-key`, `--bates-prefix`, `--benchmark`, and `--chaos-list` are rejected (REQ-289) |
| `--capture-shape` / `--shape-output` | **Closed flag set**: accepts only `--capture-shape` and `--shape-output`; mutually exclusive with `--regenerate-from-shape`, Source-Driven Generation, `--column-profile`, `--answer-key`, generation modes, Archive Test, comparison, and `--benchmark` / `--chaos-list`. Prints a Shape Review reminder. |
| `--regenerate-from-shape` | **Closed flag set**: requires `--seed` and `--output-path` (new directory); accepts only `--regenerate-from-shape`, `--seed`, `--output-path`, `--shape-reviewed`, and `--record-indexes`. Shape Review must be attested (`--shape-reviewed` or `reviewed: true` in the Shape File). |
| `--compare-production-manifests` | **Short-circuit**: bypasses normal file generation, post-generation validation, and generation flag validation (REQ-179); requires `--comparison-mode` and `--comparison-output` |
| `--production-id` + `--production-set` | **Requires**: `--production-id` cannot be used without `--production-set`; each element must be a Safe Path Segment ≤ 250 UTF-8 bytes (REQ-170) |
| `--bates-prefix` cap | Maximum 200 UTF-8 bytes per prefix element (REQ-225) |
| `--bates-page-suffix` + `--bates-prefix` | **Requires**: `--bates-prefix`; the flag takes no value and is off by default (REQ-239) |
| `--bates-prefix` / `--bates-digits` / `--count` + platform limits | Values beyond the Everlaw prefix (36 characters) or Bates number (16 characters) limit, or a Bates range over 30,000 numbers (DISCO), print a `Warning:` and still generate (REQ-240) |

---

## 11. Loadfile-Only Mode

### FR-018: Standalone Load File Generation

- **REQ-087**: A new optional command-line argument `--loadfile-only` shall be introduced.
- **REQ-088**: When `--loadfile-only` is specified, the application shall generate Load Files directly to disk without creating Archives or Native Files. The supported Load File formats are `dat`, `opt`, `csv`, `concordance`, and `edrm-xml` (alias `xml`). If an unknown format is requested, the application must explicitly reject it with a validation error.
- **REQ-089**: When `--loadfile-only` or `--production-set` is specified, the `--type` argument becomes optional and defaults to `pdf` for schema purposes.
- **REQ-090**: Every generation mode shall generate a companion `_properties.json` audit file with each generated Load File, containing format details, the encoding, delimiters, and line ending used by the Load File, and a `totalRecords` count of data records (excluding the header row). The OPT Audit File records the configured Line Ending. In Standard mode the physical OPT uses the platform newline, which may differ. Multi-format Loadfile-Only output names each Audit File and any Chaos Expectation Sidecar distinctly. When the Chaos Engine injects anomalies, the audit file also records the chaos anomaly manifest (REQ-094, REQ-099).
- **REQ-091**: The `--loadfile-only` flag shall conflict with `--target-zip-size` and `--include-load-file`. The application must reject these combinations with a clear error message.
- **REQ-092**: A new optional argument `--eol <CRLF|LF|CR>` shall control the line ending format. Defaults to `CRLF`. Only Loadfile-Only and Production Set modes accept the option. Standard mode uses the platform newline and rejects an explicit `--eol`.
- **REQ-123**: A new optional argument `--loadfile-format <dat|opt|csv|concordance|edrm-xml>` shall be introduced as an alias for `--load-file-format` specifically for use in loadfile-only mode. `xml` is accepted as an alias for `edrm-xml`. Defaults to `dat`.
- **REQ-093**: New strict-prefix delimiter arguments shall be introduced (supported in all modes (standard, loadfile-only, production-set)):
  - `--col-delim <ascii:N|char:C>`: Column delimiter
  - `--quote-delim <ascii:N|char:C|none>`: Quote delimiter (supports `none` to omit quotes)
  - `--newline-delim <ascii:N|char:C>`: In-field newline replacement
  - `--multi-delim <ascii:N|char:C>`: Multi-value separator
  - `--nested-delim <ascii:N|char:C>`: Nested value separator

> [!NOTE]
> The strict `ascii:`/`char:` prefix format is distinct from the existing `--delimiter-column`/`--delimiter-quote`/`--delimiter-newline` arguments which accept bare values. When several styles are given, strict-prefix arguments take precedence over both the `--dat-delimiters` preset (REQ-050) and the old-style flags, per delimiter.

---

## 12. Chaos Engine

### FR-019: Deliberate Anomaly Injection

- **REQ-094**: A new optional command-line argument `--chaos-mode` shall be introduced. Requires `--loadfile-only`, `--production-set` (when targeting coordinated cross-format scenarios or generating **Emails** or **TIFF** natives), or Standard Mode when generating **Emails** or **TIFF** natives (`--type eml` or `--type tiff`, or `eml` or `tiff` in a File Type mix). Supported for the `dat`, `opt`, `csv`, `concordance`, and `edrm-xml` Load File formats, each with its own anomaly catalog, coordinated cross-format scenarios spanning DAT and OPT, **Email** MIME anomalies (REQ-237), and **TIFF** structural anomalies (REQ-241).
- **REQ-095**: A new optional argument `--chaos-amount <N|N%>` shall specify the number or percentage of records to corrupt. Requires `--chaos-mode`. Defaults to 1%.
- **REQ-096**: A new optional argument `--chaos-types <type1,type2,...>` shall filter specific anomaly types. Requires `--chaos-mode`. When not specified, the original DAT types, all existing OPT types except `opt-encoding`, and every type in the selected CSV, Concordance, or EDRM-XML catalog are enabled; the new DAT record-level types are opt-in to preserve existing output. `full-chaos` enables every type for the selected format.
- **REQ-097**: The following DAT chaos anomaly types shall be supported:
  - `mixed-delimiters`: Replace one column delimiter with an alternative character
  - `quotes`: Omit a closing quote delimiter to create an unclosed field
  - `columns`: Add or remove a column delimiter to break expected column count
  - `eol`: Inject a raw unescaped newline within a data field
  - `encoding`: Insert invalid byte sequences between lines for the configured encoding
  - `path-pointer`: Replace a File Path value with a plausible path that does not resolve; validate and audit the mismatch with `PathReconciliationValidator`, using an empty path if bounded collision retries cannot find a non-resolving candidate
  - `field-length`: Replace a field value with a value longer than common platform limits
  - `date-format`: Replace a date value with a documented malformed value
  - `null-byte`: Insert a NULL byte and unsupported control character into a field
  - `trailing-empties`: Append a long run of empty delimited columns
- **REQ-098**: The following OPT chaos anomaly types shall be supported:
  - `opt-boundary`: Flip the document break flag (Y ↔ blank) in column 4
  - `opt-columns`: Add or remove a comma to break the 7-column format
  - `opt-pagecount`: Replace the page count integer with an invalid value
  - `opt-path`: Corrupt the image path in column 3 with an invalid traversal path
  - `opt-batesnumber`: Remove the Bates Number from column 1
  - `opt-encoding`: Inject a UTF-8 BOM between OPT records; ANSI/Windows-1252 readers render it as mojibake. This type is opt-in to preserve existing OPT chaos output, and `full-chaos` enables it.
- **REQ-227**: The following CSV chaos anomaly types shall be supported, using RFC 4180 conventions (comma column delimiter, doubled-quote escaping) rather than the DAT delimiter set:
  - `csv-quote-escape`: Break the doubled-quote escape in a quoted field, leaving an unbalanced quote
  - `csv-embedded-newline`: Inject a raw newline inside a quoted field
  - `csv-bom`: Insert a UTF-8 BOM in the middle of the file
- **REQ-228**: The following Concordance chaos anomaly types shall be supported, using the Concordance delimiter conventions (including ASCII 20/254) rather than inheriting the generic DAT arms silently:
  - `concordance-delimiter`: Replace a configured column or quote delimiter with a character Concordance readers do not expect
  - `concordance-quote-escape`: Break a quote-wrapped field's escaping
- **REQ-229**: The following EDRM-XML chaos anomaly types shall be supported inside the documented `XmlLoadFileWriter` carve-out, without routing XML through the composer → serializer → emitter seam:
  - `xml-unclosed-tag`: Omit a closing element tag
  - `xml-bad-entity`: Insert an undefined entity reference
  - `xml-encoding-lie`: Declare an encoding in the XML declaration that does not match the emitted bytes
- **REQ-099**: All injected anomalies shall be tracked and documented in the `_properties.json` audit file, including line number, record ID, affected column, error type, and description. The `totalRecords` count in the audit file must reflect only the data records, not including the header.
- **REQ-100**: The Chaos Engine shall use the `--seed` argument (when provided) for deterministic, reproducible anomaly injection.

---

## 13. Performance Benchmarking

### FR-020: Built-in Benchmark Suite

- **REQ-102**: A new command-line argument `--benchmark` shall be introduced.
- **REQ-103**: When `--benchmark` is specified, the application shall run a built-in performance benchmark suite and exit, bypassing normal file generation.
- **REQ-104**: The benchmark suite shall measure: parallel vs sequential generation throughput, memory pool effectiveness, scalability across file counts, and allocation overhead. The scalability verdict shall fail when the worst later-vs-prior-peak throughput ratio across strictly increasing file counts falls below 0.25; steps with non-positive, non-finite, or zero-duration measurements are invalid and fail.
- **REQ-105**: Benchmark results shall be printed to stdout with pass/fail indicators, including the measured throughput ratio and threshold for the scalability verdict.

The benchmark tooling also accepts standalone `--zip-workload <archive.zip> <seed> <count:bytes:pattern:method> [...]`.
Groups specify positive counts, non-negative uncompressed byte lengths, `binary` or `repeat` payloads,
and `store` or `deflate` compression (empty entries are Stored). The tool uses a fixed-size payload
buffer, checked 64-bit totals, and consecutive flat entry names across groups. It publishes to a
new Archive path in an existing directory and reports the recipe, seed, entry count, uncompressed
byte count, and Archive size. The Archive Test workflow retains its own budgets.

---

## 14. Security

### FR-021: Path Traversal Prevention

- **REQ-106**: The application shall validate the `--output-path` argument to prevent directory traversal attacks. Paths containing `..` components that resolve outside the intended base directory shall be rejected with a clear error message.
- **REQ-164**: The application shall validate custom file paths passed to `--column-profile` to prevent directory traversal attacks. Profile paths resolving outside the working directory (or allowed base directory) shall be rejected with a clear error message.

---

## 15. Chaos Scenarios

### FR-022: Predefined Chaos Scenarios

- **REQ-107**: A new optional command-line argument `--chaos-scenario <name>` shall be introduced. Requires `--chaos-mode`.
- **REQ-108**: When `--chaos-scenario` is specified, the application shall resolve the named scenario to predefined `ChaosTypes` and a default `ChaosAmount`, which are passed to the Chaos Engine.
- **REQ-109**: `--chaos-scenario` shall conflict with `--chaos-types`. The application must reject this combination with a clear error message.
- **REQ-110**: `--chaos-amount` shall override the scenario's default amount when both are specified.
- **REQ-111**: Each scenario may specify a required `LoadFileFormat`. If the scenario's required format does not match the current `--loadfile-format`, the application must exit with a clear error message.
- **REQ-112**: A new command-line argument `--chaos-list` shall be introduced. When specified, the application shall print all available chaos scenarios with their descriptions and exit.
- **REQ-113**: The following built-in chaos scenarios shall be provided:

| Scenario Name | Description | Chaos Types | Default Amount | Required Format |
|---|---|---|---|---|
| `structured-import-failures` | Common platform ingestion failures | `mixed-delimiters`, `quotes`, `columns` | 3% | DAT |
| `encoding-nightmare` | Multi-encoding source data | `encoding`, `mixed-delimiters` | 5% | DAT |
| `broken-boundaries` | OPT document boundary corruption | `opt-boundary`, `opt-pagecount`, `opt-path` | 8% | OPT |
| `field-overflow` | Unescaped newlines and extra columns | `eol`, `columns` | 2% | DAT |
| `full-chaos` | All anomaly types at high density | all types enabled | 10% | Any |
| `transfer-encoding-failures` | Cross-platform transfer errors | `mixed-delimiters`, `encoding`, `quotes` | 4% | DAT |
| `realistic-import-failures` | Documented DAT ingest failures | `path-pointer`, `field-length`, `date-format`, `null-byte`, `trailing-empties` | 5% | DAT |
| `csv-escaping-failures` | RFC 4180 CSV escaping failures | `csv-quote-escape`, `csv-embedded-newline`, `csv-bom` | 5% | CSV |
| `concordance-import-failures` | Concordance delimiter and quote-wrapper corruption | `concordance-delimiter`, `concordance-quote-escape` | 5% | Concordance |
| `edrm-xml-structural-failures` | EDRM-XML structural failures | `xml-unclosed-tag`, `xml-bad-entity`, `xml-encoding-lie` | 5% | EDRM-XML |
| `adversarial-values` | Parser-valid DAT edge-case values and trailing empty rows | `quotes`, `mixed-delimiters`, `eol` (metadata only; no anomalies injected) | 100% | DAT |
| `cross-format-desync` | Coordinated DAT↔OPT page-count and sort order desynchronization | `desync-pagecount`, `desync-order`, `desync-path` | 5% | DAT, OPT |
| `broken-families` | Coordinated family relationship anomalies (orphaned attachments, missing children, broken parent pointers) | `orphan-attachment`, `missing-child`, `broken-parent` | 5% | DAT, OPT |

- **REQ-232**: The built-in DAT `adversarial-values` Chaos Scenario shall generate parser-valid DAT records through the existing DAT composer, serializer, and emitter path, without applying Chaos Engine anomalies. It shall reject any effective Load File format other than DAT, including OPT output otherwise added implicitly for TIFF or JPG File Types. An explicit Column Profile shall contain an eligible text or long-text column that is not mapped to Source Metadata; if no such column exists, validation shall fail rather than overwrite a Source Metadata value. For Source-Driven Generation without an explicit Column Profile, `--with-metadata` shall enable the eligible metadata column unless Email File Types already provide it. `--chaos-amount` shall select the records receiving scenario values; the first selected record shall contain a scenario-generated value of exactly 32,768 characters whose contents include a correctly quoted column delimiter, an escaped quote delimiter, and the literal `Ã¾` lookalike. Source Metadata values shall remain intact; a supplied value may independently have the same length. The Load File shall end with two empty rows. `--count 0` shall be accepted only with this scenario and shall produce a header-only Load File followed by the same two empty rows. The scenario shall reject delimiters or encodings that disable quoting, split physical records, allow encoding replacement to corrupt DAT syntax, or cannot round-trip its delimiters and generated values. The generated Load File shall pass existing Load File validators.
- **REQ-234**: Zipper shall support coordinated cross-format Chaos Engine scenarios (`cross-format-desync` and `broken-families`) spanning DAT and OPT Load Files in a Production Set or multi-format Load File run (`--load-file-formats dat,opt`). Cross-format scenarios replace the single-format REQ-111 required-format matching check: they are permitted when both DAT and OPT formats are present (via `--load-file-formats dat,opt` or `--production-set`), while rejecting runs where only a single format is selected. Cross-format scenarios shall inject coordinated anomalies across rendered DAT and OPT line buffers, breaking cross-file invariants: page count consistency (`desync-pagecount`), document sort order (`desync-order`), volume-relative image path alignment (`desync-path`), orphaned attachments (`orphan-attachment`), missing children (`missing-child`), and broken parent-document pointers (`broken-parent`). CLI validation shall permit `--chaos-mode` with `--production-set` only when a cross-format scenario is targeted or the run generates Email or TIFF Native Files. In Loadfile-Only Mode, both DAT and OPT formats shall be selected, and any additional selected formats shall be generated normally without cross-format anomalies; Production Set mode always generates both. Coordinated anomalies shall record reciprocal audit peer references (`ChaosAnomalyPeer`) in companion Audit Files, capturing the affected file, line number, record ID, and column for both DAT and OPT.

---

## 16. Production Sets

### FR-023: Production Set Generator

- **REQ-114**: A new command-line argument `--production-set` shall be introduced to generate structured production deliveries instead of flat mock files.
- **REQ-115**: When `--production-set` is specified, the application shall create a root production directory (e.g., `PRODUCTION_YYYYMMDD_HHMMSS`) and distribute generated Native Files into `DATA`, `IMAGES`, `NATIVES`, and `TEXT` subdirectories.
- **REQ-116**: A new command-line argument `--volume-size <number>` shall control the maximum number of Native Files per Volume (e.g., `VOL001`, `VOL002`) within the output directories, counting materialized parent and Email Attachment Native Files. Document Families that fit within `--volume-size` stay together in one Volume (rolling over to the next Volume when adding the family would exceed the limit); an oversized Document Family whose total Native File count exceeds `--volume-size` starts on a fresh Volume and splits its child Attachments across consecutive Volumes so no Volume ever exceeds `--volume-size` while preserving Parent IDs, attachment links, and Bates ordering. Defaults to 5,000.
- **REQ-117**: The generator shall always create both a standard DAT Load File and an OPT Load File within the DATA directory. The --load-file-format and --load-file-formats flags do not affect Production Set output format. For column ordering, see Section 8.2 conditional column ordering for Production Sets.
- **REQ-118**: A `_manifest.json` file shall be generated at the root of the production folder containing top-level properties like volume structure, document counts, and the Bates numbering range.
- **REQ-119**: A new command-line argument `--production-zip` shall be introduced. When specified alongside `--production-set`, the application shall compress the entire production set directory structure into a single Archive named after the production root directory.
- **REQ-120**: `--production-set` requires `--bates-prefix` to be specified and conflicts with `--loadfile-only`.
- **REQ-125**: Any unknown CLI argument or unconsumed value shall cause the parsing phase to fail immediately with a clear error message and a non-zero exit code, except that the `--benchmark` and `--chaos-list` early-exit flags bypass parsing validation.
- **REQ-126**: The `--eol` argument is supported in both `--loadfile-only` and `--production-set` modes, controlling the line ending of the generated load files (DAT and OPT) and matching the LineEnding value in their companion property audit files.
- **REQ-127**: The `totalRecords` field in the OPT audit file must reflect the actual count of page-level/emitted OPT records rather than the parent document count.
- **REQ-128**: The `_manifest.json` file in a Production Set must report document counts matching actual generated files on disk, counting parent and attachment files in total as `nativeFileCount`, and reporting them separately via `parentNativeFileCount` and `attachmentNativeFileCount`.
- **REQ-129**: Zipper shall support generating multiple rolling Production Sets from one Generation Request.
- **REQ-130**: A Production Set shall support a configurable production ID used in output names, Production Manifest Metadata, and report identifiers.
- **REQ-131**: Rolling Production Sets shall support continuous Bates Number ranges across all generated Production Sets.
- **REQ-132**: Rolling Production Sets shall support restarted Bates Number ranges per Production Set when configured.
- **REQ-133**: Each generated Production Manifest shall include production ID, rolling sequence number, Bates Number start, Bates Number end, Native File count, Volume count, and Bates range mode.
- **REQ-134**: Invalid rolling configurations shall fail before output generation, including duplicate production IDs, non-positive rolling counts, and Bates Number settings that would create duplicate ranges in continuous mode.
- **REQ-135**: Zipper shall support supplemental Production Set generation using one or more prior Production Manifest paths.
- **REQ-136**: Supplemental generation shall parse prior Production Manifests and determine existing Bates Number ranges.
- **REQ-137**: Supplemental generation shall reject duplicate Bates Numbers that overlap prior Production Manifests.
- **REQ-138**: Supplemental generation shall detect skipped Bates Numbers when continuous supplemental mode is requested.
- **REQ-139**: Supplemental Production Manifests shall record references to all prior Production Manifests used for validation.
- **REQ-140**: Supplemental validation shall report duplicate ranges, skipped ranges, expected next Bates Number, and actual starting Bates Number.
- **REQ-141**: Supplemental validation shall fail before writing output when prior Production Manifest input is missing, malformed, or incompatible with current Bates Prefix and Bates Digits.
- **REQ-142**: Zipper shall support redacted Production mode for Production Set generation via `--redacted-production`.
- **REQ-143**: Redacted Production mode shall generate redacted image paths in the Load File under `REDACTED/IMAGES/`.
- **REQ-144**: Redacted Production mode shall generate redacted Text Paths in the Load File under `REDACTED/TEXT/` when Extracted Text is enabled.
- **REQ-145**: Redacted Production mode shall support withheld Native File handling via `--withheld-native-policy` with values `keep-native`, `omit-native-path`, or `replace-with-placeholder`. For affected records, this policy simulates withholding in delivery metadata, including the DAT path, Native Withheld flag and Production Manifest count. Attachment child rows retain their native path and NO flag. The original synthetic Native File remains under NATIVES (ORIGINALS for source-driven `--source-path-mode originals`, REQ-205) even when the path is omitted or references PLACEHOLDER. No physical replacement or redaction is performed.
- **REQ-146**: Redacted Production mode shall add redaction reason Metadata to the Load File via `REDACTION_REASON` column.
- **REQ-147**: Redacted Production mode shall record redaction counts, withheld Native File counts, and reason distributions in the Production Manifest.
- **REQ-148**: Post-generation validation shall verify that redacted image and text references point to existing files on disk, and that `NATIVE_WITHHELD` values are `YES` or `NO`.
- **REQ-149**: The Production Set Validation Report's `checkedFileCounts.image` shall count non-empty image path references checked in both DAT and OPT Load Files, including references to the same image in both files. Redacted image paths are not included in this count.

  The Validation Report shall also expose check dispositions and aggregate counts separately from the existing counters. Report expected and observed DAT parent and Attachment child records, OPT page rows, and applicable Native File paths and inventory. Report unavailable counts as `null`, and separate withheld omissions from placeholder paths. Compare DAT Native File references and the delivered Native File inventory in both directions, accounting for the Source Path Mode, Attachment child records, and the withheld policy (REQ-145).
- **REQ-233**: Production Set post-generation validation shall reconcile DAT and OPT Load Files. It shall match OPT document-break keys to DAT `BATES_NUMBER` values when populated, otherwise `DOCID`, and require matching document order. Every OPT record shall have exactly seven columns and a unique image key; document-break rows shall contain a positive page count equal to the number of page rows, while continuation rows shall have no page count. When DAT has a recognized page-count column, every non-empty value shall be positive and equal the matching OPT document's page count. DAT `IMAGE_PATH` and OPT page-one image paths shall identify the same image (allowing the DAT filename to omit OPT's `_001` suffix); continuation keys and paths shall follow page sequence. Image paths shall be non-empty, relative, volume-relative under `IMAGES/<Volume>/`, free of rooted or parent-directory segments, and resolve to existing image files. A present DAT `VOLUME` column shall contain the path's Volume; an OPT Volume may be blank but, if provided, shall match the path. Violations shall add error findings and set the Production Set Validation Report status to `failed`, including malformed page counts injected by the `opt-pagecount` Chaos anomaly.
<!-- REQ-150 through REQ-156: Reserved for future Production Set requirements. -->

### FR-035: Production Manifest Comparison

- **REQ-157**: Zipper shall support comparing two or more Production Manifests. With three or more manifests, the final resolved Production Manifest is the new Production Manifest and every preceding resolved Production Manifest is prior input; the Comparison Report preserves the supplied manifest order.
- **REQ-158**: Comparison reports shall support replacement workflows. Matching and classification are positional-mode-independent for replacement and reproduction (REQ-160): new-side records match prior-side records by Bates Number (case-insensitive), then by Control Number (case-insensitive). A Bates match with equal case-insensitive path, equal case-insensitive Control Number, and no conflicting non-empty hash is `unchanged`; a Bates match with a differing path, Control Number, or non-empty hash is `changed`; a Control-Number-only match is `replaced`; records present only on the new side are `added`; records present only on the prior side are `removed`. Empty hash values never block an `unchanged` classification. Duplicate Bates/Control Numbers within one side are reported as `duplicated` (REQ-161) without affecting per-record classification.
- **REQ-159**: Comparison reports shall support supplemental workflows.
- **REQ-160**: Comparison reports shall support reproduction workflows. Reproduction reuses the replacement matching and classification rules (REQ-158) and differs only in workflow intent and the reported Comparison Mode; no reproduction-specific classification branch exists.
- **REQ-161**: Comparison reports shall identify added, removed, unchanged, replaced, duplicated, skipped, and changed records where data is available.
- **REQ-162**: The Comparison Report shall include Bates Number range analysis by Production Set and Volume, with skipped Bates totals (`totalSkippedBates`) supporting 64-bit non-negative integer values above `Int32.MaxValue` and checked arithmetic. A Volume present only in the New Production Manifest has status `added`; a Volume present only in a Prior Production Manifest has status `removed`. A same-named Volume has status `changed` when its Bates Number membership, Bates Number range, record count, matched Native File path, or conflicting non-empty hash differs; otherwise it has status `unchanged`. Volume names, Bates Numbers, Native File paths, and hashes are compared case-insensitively; input order alone and an empty hash on either side do not mark a Volume as changed.
- **REQ-163**: Comparison reports shall be written in a machine-readable format (JSON) and include a human-readable summary. The JSON report shall emit exact positive totals for `totalSkippedBates` exceeding `Int32.MaxValue` and define descriptive overflow behavior if the aggregate exceeds the 64-bit representation.

### FR-036: Hash Generation

- **REQ-165**: Zipper shall support `--hash-mode <actual|simulated|none>` to control cryptographic hash generation for Native Files. `actual` computes real hashes from emitted Native File content bytes; `simulated` generates deterministic seeded pseudo-hashes; `none` disables hash generation (default). `--hash-mode actual` is not supported with `--loadfile-only` mode and shall fail validation if combined.
- **REQ-166**: Zipper shall support `--hash-algorithms <md5|sha1|sha256>` as a comma-separated list of algorithms to compute and emit in Load Files when `--hash-mode` is `actual` or `simulated`. When omitted, if `--hash-mode` is set to `actual` or `simulated`, the default algorithm shall be `md5`.
- **REQ-167**: When `--hash-mode` is enabled (`actual` or `simulated`), generated Load Files (DAT, CSV, Concordance, EDRM-XML) shall include corresponding hash columns (`MD5HASH`, `SHA1HASH`, `SHA256HASH`) for each specified algorithm. When `--column-profile` is specified on a Standard or Loadfile-Only DAT run (`--production-set` rejects `--column-profile` per `§10`), the profile defines the emitted DAT Columns and hash Columns appear only when the profile declares them.
- **REQ-168**: Invalid `--hash-mode` values (values other than `actual`, `simulated`, or `none`, case-insensitive) or invalid `--hash-algorithms` values (unrecognized algorithm names or empty selections) shall fail validation immediately with a clear error message and non-zero exit code.
- **REQ-169**: Specifying `--hash-algorithms` when `--hash-mode` is `none` or omitted shall fail validation with a clear error message.

### FR-031: Production Manifest Azure-Safe Metadata Block (REQ-225 and REQ-226)

- **REQ-225**: The Production Manifest shall carry a `metadata` block of string key/value pairs describing the Azure Blob custom metadata an upload client maps onto `x-ms-meta-<key>` headers. The generator shall emit a deterministic derived block (`production_id`, `bates_number_start`, `bates_number_end`, `volume_count`) whose values are Azure-safe by construction: keys match the Azure C#-identifier rule (start with a letter or underscore, then ASCII letters, digits, or underscores), and value characters are limited to tab (0x09) or printable ASCII (0x20–0x7E). The generator normalizes CR (0x0D) and LF (0x0A) to a space, preserves tab, and maps every other disallowed character, including C0 controls other than CR/LF (including NUL 0x00), DEL 0x7F, and non-ASCII characters, to `_`. The combined key/value size is guaranteed to stay within the 8,192-byte Azure metadata budget by construction at the CLI input seam: the CLI rejects any parsed `--bates-prefix` element longer than 200 UTF-8 bytes and any `--production-id` element longer than 250 UTF-8 bytes; the comma-joined flag value itself may be longer when every element is within its cap. These limits are measured in UTF-8 bytes because Native File names carry the Bates Number prefix, while the Production ID names both a Production Set directory and the base of its sibling `<id>.zip` Archive; filesystem path components are limited to 255 bytes on Linux and macOS filesystems, and reserving four bytes for `.zip` keeps the Production ID at 250 bytes (`250 + 4 = 254 ≤ 255`). The worst-case derived Production Metadata block is 759 bytes (59 bytes of keys + `volume_count` ≤10 bytes + two Bates Number values ≤2×(200+20) bytes + a Production ID value ≤250 bytes), below Azure's 8,192-byte budget. The block is additionally guarded at write time: the Production Manifest writer measures the combined key/value size using the same accounting as REQ-226 and refuses to serialize a block exceeding 8,192 bytes, measuring before serialization so no partial manifest is written; REQ-226 guards hand-edited or pipeline-produced artifacts.
- **REQ-226**: Post-generation validation shall enforce the Azure Blob metadata constraints (REQ-225) on the Production Manifest's `metadata` block: a key violating the Azure naming rule, a non-string value, a value containing a character outside tab or 0x20–0x7E (which subsumes non-ASCII characters and CR/LF), or a combined key/value size exceeding 8,192 bytes shall each produce an error finding (`MetadataAzureConstraint`) that fails the validation report. A non-string value is itself a finding, but its key still counts toward the combined size. Both this validator and the writer guard measure the block through one shared accounting so they cannot disagree. The writer guard preempts this validator: an over-budget block is refused before serialization, the run fails with a non-zero exit code, and the generated Production Set is removed.

---

## 17. CLI Contracts for Rolling, Supplemental, and Comparison Workflows

This section pins the public CLI contract for each rolling, supplemental, and comparison option: argument name, default, cardinality and list syntax, accepted values, dependencies and conflicts, early-exit behavior, and output selection. These contracts are immutable and must agree with the README Arguments Quick Reference, the help text emitted by `HelpTextGenerator`, the `CliModule` `TryApply`/`TryBuild` enforcement, the `CrossCuttingRules` cross-domain checks, and the `Pipeline.Build` wiring.

### CLI Help Text Contract

`HelpTextGenerator.Show()` emits complete usage instructions, required arguments, optional arguments, and option groups to `Console.Error` when invoked without arguments. Unknown options, missing required values in a nonempty invocation and invalid combinations produce focused diagnostics on standard error. These failures return exit code 1. As an immutable CLI contract participant, its emitted options and constraints shall agree with the active `CliModule` implementations, `CrossCuttingRules`, and the README Arguments Quick Reference (tested by `HelpTextGeneratorTests`).

### Rolling Production Set Contracts

- **REQ-170**: `--production-id <string|list>` shall set the Production ID used in Production Set output directory names, Production Manifest Metadata, and report identifiers. Requires `--production-set`; supplying the flag without `--production-set` shall fail validation before output generation with a clear error message and non-zero exit code. Accepts a single value or a comma-separated list. A wholly empty supplied value is a supplied value, not an omission, and shall fail validation before output generation with a clear error message and non-zero exit code; the timestamp default applies only when the flag is omitted. Because each Production ID becomes exactly one directory-name segment beneath `--output-path`, every supplied and derived element must be a Safe Path Segment: path separators, the dot segments `.` and `..`, control characters, a trailing space or dot, and the characters Windows reserves in file names (`: * ? " < > |`) shall fail validation before output generation with a clear error message and non-zero exit code. A reserved DOS device name (`CON`, `PRN`, `AUX`, `NUL`, `CONIN$`, `CONOUT$`, `COM1`–`COM9`, `LPT1`–`LPT9`, where the COM/LPT suffix may also be the superscript one, two, or three, with or without an extension) is likewise not a Safe Path Segment. The rejected set is fixed rather than read from the host platform's invalid-file-name or device list, so the same value is accepted or rejected identically on every platform. The Safe Path Segment rule is enforced at the CLI input seam; components below the seam treat the Production ID as already validated. Each generated Production ID element must not exceed 250 UTF-8 bytes. The limit is validated after any rolling Production ID derivation, so a derived suffix such as `_002` counts toward the element's limit, and oversized elements fail validation before output generation in every mode in which `--production-id` is supplied. When a supplied value violates more than one rule, the rules are evaluated in this fixed order and the first failure is reported: wholly empty value, 250-byte limit, missing `--production-set`, Safe Path Segment, entry count versus `--rolling-count`, duplicate Production IDs, then empty entry within a list. When omitted, the Production ID defaults to `PRODUCTION_<yyyyMMdd_HHmmss>` for a single Production Set, and `PRODUCTION_<yyyyMMdd_HHmmss>_<NNN>` (zero-padded sequence) for rolling Production Sets. When a single value is supplied with `--rolling-count > 1`, subsequent IDs are derived by incrementing a trailing numeric suffix (preserving width) or by appending `_<N>` when no trailing numeric suffix exists. The number of supplied list entries must equal `--rolling-count` when more than one entry is supplied; duplicate Production IDs (case-insensitive) shall fail validation before output generation with a clear error message and non-zero exit code, as shall an empty entry within a list.
- **REQ-171**: `--rolling-count <number>` shall set the number of Production Sets generated from one Generation Request. Requires `--production-set`. Defaults to `1`. The value must be a positive integer; non-numeric, zero, and negative values shall fail parsing or validation immediately with a clear error message and non-zero exit code.
- **REQ-172**: `--rolling-bates-mode <continuous|restart>` shall set the Bates Number range behavior across rolling Production Sets. Requires `--production-set`. Defaults to `continuous`. `continuous` produces a single contiguous Bates Number range across all rolling Production Sets; `restart` resets the Bates Number range per Production Set. Values are matched case-insensitively; any other value shall fail validation with a clear error message and non-zero exit code. In `continuous` mode, overlapping Bates Number ranges for the same Bates Prefix shall fail validation before output generation.

### Supplemental Production Set Contracts

- **REQ-173**: `--supplemental-production` (parameterless flag) shall enable supplemental Production Set generation mode. Requires `--production-set` and `--prior-manifest`. Conflicts with `--loadfile-only` (inherited from `--production-set`). Specifying `--supplemental-production` without `--production-set` or without `--prior-manifest` shall fail validation before output generation with a clear error message and non-zero exit code.
- **REQ-174**: `--prior-manifest <paths>` shall accept a comma-separated list of paths to prior Production Manifest files (or directories containing a `_manifest.json`) used to validate Bates Number ranges during supplemental generation. Requires `--supplemental-production`. Empty after trimming is invalid. Specifying `--prior-manifest` without `--supplemental-production` shall fail validation with a clear error message and non-zero exit code. The resolved prior Production Manifests must be compatible with the current Bates Prefix and Bates Digits; otherwise validation shall fail before writing output.
- **REQ-175**: `--supplemental-gap-policy <reject|allow>` shall set the gap policy for supplemental generation. Requires `--supplemental-production`. Defaults to `reject`. `reject` fails validation when skipped Bates Numbers are detected between prior and new Production Manifests; `allow` reports the gaps but proceeds with generation. Values are matched case-insensitively; any other value shall fail validation with a clear error message and non-zero exit code. Specifying `--supplemental-gap-policy` without `--supplemental-production` shall fail validation with a clear error message.

### Production Manifest Comparison Contracts

- **REQ-176**: `--compare-production-manifests <paths>` shall accept a comma-separated list of paths to two or more Production Manifest files (or directories containing a `_manifest.json`) to compare. Requires `--comparison-mode` and `--comparison-output`. Entries are processed in supplied order after REQ-180 trimming and empty-entry removal: the final resolved Production Manifest is the new Production Manifest and every preceding resolved Production Manifest is prior input (see REQ-157). When specified, the application shall bypass normal Native File generation and post-generation validation, dispatch directly to the Production Manifest comparison pipeline, and exit. Fewer than two resolvable Production Manifest paths shall fail before output generation. A missing value shall fail parsing with a clear error message and non-zero exit code.
- **REQ-177**: `--comparison-mode <replacement|supplemental|reproduction>` shall select the comparison ruleset applied by the Production Manifest comparison pipeline. Requires `--compare-production-manifests`. Has no default when `--compare-production-manifests` is specified; omitting it shall fail validation with a clear error message and non-zero exit code. Values are matched case-insensitively; any other value shall fail validation with a clear error message and non-zero exit code. `replacement` compares prior vs. new Production Manifests for a replacement workflow, `supplemental` for a supplemental workflow, and `reproduction` for a reproduction workflow (auditing corrected Native File content/Metadata). Specifying `--comparison-mode` without `--compare-production-manifests` shall fail validation with a clear error message.
- **REQ-178**: `--comparison-output <path>` shall set the output file path for the machine-readable comparison JSON report (with human-readable summary). Requires `--compare-production-manifests`. Has no default when `--compare-production-manifests` is specified; omitting it shall fail validation with a clear error message and non-zero exit code. The comparison pipeline shall write the report to this path and exit `0` on a completed comparison; unrecoverable errors (e.g., unresolvable manifest paths, malformed JSON, fewer than two resolvable manifests) shall propagate as a non-zero exit code before a report is written. Specifying `--comparison-output` without `--compare-production-manifests` shall fail validation with a clear error message.
- **REQ-179**: The comparison workflow (`--compare-production-manifests` with `--comparison-mode` and `--comparison-output`) shall short-circuit before `--type`, `--count`, `--output-path`, and Production Set argument validation, because no Native Files are generated. Rolling, supplemental, and redacted Production arguments have no effect in comparison mode and are not evaluated.
- **REQ-180**: Comma-separated list arguments shall be split on `,` with entries trimmed. For `--prior-manifest` and `--compare-production-manifests`, empty entries are removed and at least two entries must remain after trimming (for `--compare-production-manifests`); otherwise the request shall fail before output generation. For `--production-id`, empty entries are not removed and shall fail validation per REQ-170, and the list length must satisfy the cardinality rule in REQ-170.

## 18. Collection Metadata

### FR-025: Collection Metadata Columns

- **REQ-181**: `--with-collection-metadata` (parameterless flag) shall include five Collection Metadata columns in the Load File: Data Source, Collection Date, De-Nisted, Dedupe Group ID, and Processing Status. Defaults to `false` (columns omitted). The flag is independent of `--with-metadata`; both may be specified simultaneously and each adds its own columns.
- **REQ-182**: Collection Metadata column values shall be synthetically generated per record: Data Source drawn from a fixed set of eight sources (Email Server, Network Share, Cloud Storage, Mobile Device, Laptop, Desktop, Server, External Media); Collection Date as a UTC calendar date 1 through 29 days before the reference date (inclusive). The reference date is 2025-01-01 for seeded generation and the current UTC generation date otherwise. Unseeded values have no replay guarantee. The seeded window is 2024-12-03 through 2024-12-31; De-Nisted as `YES` (approximately 85%) or `NO` (approximately 15%); Dedupe Group ID as `GRP` followed by a zero-padded six-digit number (1–999); Processing Status drawn from a fixed set of six statuses (Processed, Pending Review, Approved, Privileged, Redacted, Produced).
- **REQ-183**: Collection Metadata value generation shall be deterministic when `--seed` is provided, producing the same column values for the same seed, File Count, and generation mode.
- **REQ-184**: Collection Metadata columns shall be included in Standard mode for the DAT, CSV, and Concordance Load File Formats. The columns are NOT included in the OPT format (page-level image references) or the EDRM-XML format.
- **REQ-185**: In Loadfile-Only mode, Collection Metadata columns shall be included only when `--column-profile` is also specified; the five columns are merged into the loaded profile. Without `--column-profile`, the flag is silently ignored in Loadfile-Only mode (no columns added, no error).
- **REQ-186**: In Production Set mode, `--with-collection-metadata` is silently ignored (no columns added, no error). Production Set DAT uses its own fixed column schema (FR-023 / §8.2 conditional ordering) that does not include Collection Metadata columns.
- **REQ-187**: When both `--column-profile` and `--with-collection-metadata` are specified, the five Collection Metadata columns shall be merged into the loaded profile. Column values supplied by the profile take precedence; when the profile does not supply a value for a Collection Metadata column, the synthetic generator (REQ-182) provides the fallback value.
- **REQ-188**: Collection Metadata column names shall follow the naming convention of the active profile (`FieldNamingConvention`, default `UPPERCASE`) when a profile is loaded. Without a profile in Standard mode DAT, the columns use the display names: `Data Source`, `Collection Date`, `De-Nisted`, `Dedupe Group ID`, `Processing Status`, subject to the naming convention. In CSV and Concordance formats, the columns use the field names `DATA_SOURCE`, `COLLECTION_DATE`, `DENISTED`, `DEDUPE_GROUP_ID`, `PROCESSING_STATUS`.
- **REQ-189**: `--with-collection-metadata` shall not conflict with `--with-metadata`; both flags may be combined. `--with-metadata` adds Custodian, Date Sent, Author, File Size, and Compression Method columns; `--with-collection-metadata` adds the five Collection Metadata columns. The two column sets are disjoint.

## 19. File Type Mix

### FR-026: File Type Mix (`--types`)

- **REQ-190**: A new optional argument `--types <type:weight,...>` shall define a File Type Mix: a comma-separated list of `type:weight` pairs where each type is a supported File Type (REQ_E-010) and each weight is a positive integer not exceeding 1,000,000. Types are matched case-insensitively and normalized to lowercase; whitespace around entries is trimmed. Empty entries, malformed pairs, non-numeric/non-positive/oversized weights, unknown types, and duplicate types shall fail validation with a clear error message and non-zero exit code. `--types` is mutually exclusive with `--type` and is not supported with `--loadfile-only` or `--column-profile` (profile-driven columns bypass per-record File Type gating); any violation shall fail validation before output generation. When `--types` is specified, the `--type` requirement (REQ_E-010 argument rule) is satisfied.
- **REQ-191**: File Count shall be allocated across the File Type Mix proportionally by weight using the largest-remainder method, so per-type counts always sum exactly to the requested File Count (never over- or underproduces). File Types are assigned to contiguous 1-based file index ranges in declared order. Allocation is deterministic: identical arguments always produce the identical per-index assignment, independent of `--seed`.
- **REQ-192**: Each Native File's assigned File Type shall drive per-record behavior: the file generator selection, the Native File extension in the Archive or Production Set, and all type-dependent Load File values. Single-File-Type output (no `--types`, or a single-entry mix) shall remain byte-identical to prior behavior.
- **REQ-193**: Email Metadata columns shall be included in the Load File when the Email File Type participates in the run (via `--type eml` or a mix containing `eml`). In a File Type Mix, Email Metadata values shall be populated only on Email records and shall be blank for all other File Types; Attachments and family relationships (`--with-families`) apply only to Email records.
- **REQ-194**: The Page Count column shall be included when the TIFF File Type participates in the run and `--tiff-pages` is specified. In a File Type Mix, Page Count values shall be populated only on TIFF records and shall be blank for all other File Types. OPT page expansion likewise applies only to TIFF records (all other records expand to a single page entry).
- **REQ-195**: In Production Set mode, the DAT `FILE_TYPE` column shall report each record's own File Type (parent rows: the record's assigned type; child rows: the Attachment's extension). In Standard mode, the DAT, CSV, and Concordance Load Files shall include a File Type column (`File Type` in DAT/CSV, `FILE_TYPE` in Concordance) only when a File Type Mix is active; single-type Standard Load Files remain unchanged.
- **REQ-196**: When `--load-file-format`/`--load-file-formats` is not explicitly specified, the default Load File Formats shall be DAT+OPT if any participating File Type is `jpg` or `tiff` (unchanged single-type rule: `--type jpg`/`--type tiff` alone), otherwise DAT. A single-entry mix (e.g., `--types "eml:1"`) shall behave exactly as the equivalent `--type` argument.

## 20. Source-Driven Generation

### FR-027: Source-Driven Generation (`--input-csv`, `--directory-template`)

- **REQ-197**: A new optional argument `--input-csv <path>` shall read a Source CSV whose rows define one record each. Required columns are `FilePath` and `FileType`; optional columns are `ControlNumber` (alias `DocId`) and `BatesNumber` (aliases `Bates`, `BegBates`); every other column becomes Source Metadata. Header matching is case-insensitive and ignores spaces, underscores, and hyphens. Parsing follows standard CSV quoting rules (quoted fields, escaped double-quotes, embedded newlines), tolerates a UTF-8 BOM, and skips blank lines. Missing required columns, duplicate columns, duplicate paths, empty files, unknown File Types, unsafe paths (REQ-199), and File Type/extension mismatches shall fail with a row-numbered error and non-zero exit code.
- **REQ-198**: A new optional argument `--directory-template <path>` shall walk a directory recursively; each file becomes a Source Record with its relative path as File Path and its File Type inferred from the extension (`.pdf` → `pdf`, `.jpg`/`.jpeg` → `jpg`, `.tif`/`.tiff` → `tiff`, `.eml` → `eml`, `.docx` → `docx`, `.xlsx` → `xlsx`). Hidden and system entries are included; symbolic links (reparse points) are not followed, to prevent infinite recursion through link cycles. Files with unsupported extensions shall fail validation naming the offending file. Source bytes are never copied into the output; all Native File content remains internally generated placeholder content (REQ_E-012).
- **REQ-199**: `--input-csv` and `--directory-template` shall be mutually exclusive. Source File Paths must be relative and safe: no parent-directory segments (`..`), rooted or UNC paths, drive-qualified paths, dot-segments, invalid characters, reserved Windows device names (`CON`, `PRN`, `AUX`, `NUL`, `COM1`-`COM9`, `LPT1`-`LPT9`, with or without an extension), or segments ending in a dot or space (unextractable on Windows); the whole path is trimmed of leading/trailing whitespace before these checks. Backslashes are normalized to `/` and repeated separators collapsed. Paths must be unique per record after normalization (case-insensitive). Input files and template directories must be located within the working directory and must exist; violations fail validation with a clear error message and non-zero exit code.
- **REQ-200**: With source input, `--count` becomes optional; when specified it must equal the Source Record count or validation fails. `--type` is not required, and `--type`/`--types` are rejected because File Types come from the source. (Amended for Production Set support: source input is supported with `--production-set` per REQ-205 and REQ-206.)
- **REQ-201**: Each Source Record shall become exactly one Native File (Standard mode) or one Load File record (Loadfile-Only mode), in source order. Archive entry paths and Load File File Path values use the sanitized relative path verbatim, and each record's File Type drives per-record behavior (generator selection, Email Metadata and Page Count gating, OPT page expansion). In Loadfile-Only mode, File Size, Page Count, and simulated hash values remain synthetic. The combined Archive entry namespace of Native Files, generated Attachments, Extracted Text companion files, and included Load Files/Audit Files must not collide; colliding entry paths (compared case-insensitively) shall fail generation descriptively with a non-zero exit code rather than silently skipping or renaming any entry, and any failed run shall clean up only active run artifacts while preserving pre-existing files.
- **REQ-202**: A Source Record's `ControlNumber` value shall override the generated Control Number for that record. A `BatesNumber` value shall override the Bates sequence value for that record; specifying the BatesNumber column requires `--bates-prefix`, and rows without a Bates value fall back to the Bates sequence. Non-empty `ControlNumber` and `BatesNumber` values must each be unique across Source Records (case-insensitive); duplicates fail validation with a row-numbered error, because colliding identities produce duplicate Load File identities and OPT image paths. Explicit values must also stay clear of the identities the run would generate: a `ControlNumber` equal to a generated `DOC{index:D8}` value, or a `BatesNumber` equal to a value of the configured Bates sequence for this run (compared case-insensitively, including padding), shall fail validation with a clear error.
- **REQ-203**: Source Metadata values shall surface in the Load File only through Column Profile mapping (`--column-profile`, DAT format): a profile column whose name matches a Source Metadata key (case-insensitive, ignoring non-alphanumeric characters) takes the source value for that record; unmatched Source Metadata keys are ignored.
- **REQ-204**: When Source Records include more than one File Type, per-record gating and the File Type column shall follow REQ-192 through REQ-195 as if a File Type Mix were declared, and the default Load File Format rule (REQ-196) shall apply to the source File Types (DAT+OPT when any record is `jpg` or `tiff`).
- **REQ-205**: Source input is supported with `--production-set`. Each Source Record becomes one Native File in record order; Volume assignment follows the standard Volume Size split, and Bates Numbers come from the configured Bates sequence (per-record Bates overrides are rejected per REQ-206), keeping Production Manifest Volume ranges exact. The new optional argument `--source-path-mode <bates|preserve|originals>` (default `bates`, valid only together with `--production-set` and source input; any other value fails validation) controls Native File placement: `bates` uses the standard Production Set layout (`NATIVES/VOL###/<bates>.<ext>`, the source path feeds only Load File Metadata); `preserve` keeps source subdirectories under the Volume with a Bates-named file (`NATIVES/VOL###/<source-dirs>/<bates>.<ext>`, root-level entries at the Volume root); `originals` mirrors the full source relative path with the original filename under `ORIGINALS/` and adds an `originals` entry to the Production Manifest's `directories`. TEXT, IMAGES, REDACTED, and Attachment child artifacts stay Volume-rooted and Bates-named in every mode. The built-in Production Set Load File has a fixed Bates-based header (DOCID, BATES_NUMBER, …): a Source Record's Control Number and Source Metadata do not surface in Production Set Load Files (Column Profile mapping per REQ-203 applies to Standard and Loadfile-Only modes only).
- **REQ-206**: With `--production-set`, a source `BatesNumber` column shall fail validation with a clear error and non-zero exit code, because per-record Bates overrides would break exact per-Volume Bates ranges in the Production Manifest.
- **REQ-207**: Source input shall be capped at 10,000,000 Source Records (CSV data rows or directory-template files), because Source Records are held fully in memory. Inputs exceeding the cap shall fail validation with a clear error naming the cap; larger sources must be split into multiple runs. (This bounds, but does not remove, the 100M-file scale expectation of REQ_E-009 for source-driven runs.)

## 21. Archive Test Fixtures

### FR-028: Archive Test Fixtures (`--archive-test-suite`, `--archive-test-cases`)

Shipped (CLI slice #844, ADR-0008); the contract lives in [docs/archive-test-suites.md](docs/archive-test-suites.md). This feature is not a generation mode: it dispatches as a Program short-circuit before `Pipeline.Build`, is not a fourth `IGenerationMode`, and does not extend `FileGenerationRequest` (ADR-0008).

The malformed suite includes `stored-payload-bitflip`, which flips one byte of a Stored entry's payload, and `deflate-payload-bitflip`, which flips one literal byte in a method-8 DEFLATE stored block while keeping the stream decodable. Both leave the original CRC-32, compressed and uncompressed sizes, and headers unchanged; the Expectation File retains the control's original content hash. The #1281 `declared-size-undersized` fixture is the downward counterpart to `declared-size-oversized`: both headers declare compressed and uncompressed sizes 16 bytes below the intact DEFLATE payload, with bounded reader outcomes and no allocation from the declarations. The #1282 `version-local-central-mismatch` fixture completes the local/central lie set: the local header keeps the truthful 2.0 version-needed while the central header claims 4.5, the Zip64 version the Archive does not use, so strict readers observe a version disagreement.

The encoding suite includes the #1283 policy-sensitive Case Key `encoding-local-central-codec-divergence`: the local header stores `§.txt` as CP932 with bit 11 clear, while the central header stores the same name as UTF-8 with bit 11 set. Both names decode identically, and the equal encoded lengths preserve the Archive's offsets.

The malformed Case Key `manifest-record-digest-mismatch` shall contain Stored text files and a `RECORD` manifest that declares an incorrect SHA-256 digest and size for one member and omits another member. The independent verifier shall check these claims against the member bytes and keep extraction `not-run` under REQ-212.

- **REQ-208**: A new optional argument `--archive-test-suite <smoke|compatibility|malformed|security|encoding|directory-workload|all>` shall select a predefined Archive Test Fixture suite, and a new optional argument `--archive-test-cases <key,key,...>` shall filter generation to the named Case Keys. Unknown Case Keys, an omitted `--output-path`, or any generation flag combined with these arguments shall fail validation with a clear error and non-zero exit code. The compatibility suite includes the maximum-length EOCD comment and slashless directory-attribute controls documented in [Archive Test Suites](docs/archive-test-suites.md#zip-producer-compatibility-controls). The compatibility suite also includes the [opaque nested ZIP delivery pair](docs/archive-test-suites.md#opaque-nested-zip-deliveries), whose outer Archive members have identical raw payloads and reversed entry order. The [directory and name workloads](docs/archive-test-suites.md#directory-trees-and-name-boundaries) include three tree representations and the name-length boundaries in compatibility. The opt-in directory-workload suite publishes 10,000 empty directory entries across ten Archive Test Fixtures and is excluded from all.
- **REQ-209**: Archive Test Fixture output shall be a flat folder of pairs: `<fixtureId>.zip` plus `<fixtureId>.json` per fixture, both basenames carrying the same Fixture ID, and the JSON recording the same `fixtureId`. No outer Archive, per-case subfolders, embedded expectation JSON, or suite manifest shall be produced in v1.
- **REQ-210**: The Fixture ID shall be `atc-` plus 64 lowercase SHA-256 hex characters over the canonical LF-terminated descriptor (magic `zipper-archive-test`, descriptor version, generator contract version, Case Key, case revision, expectation revision, Seed, final Archive SHA-256) defined in [docs/archive-test-suites.md](docs/archive-test-suites.md). The same Archive bytes, case, revisions, and Seed shall always reproduce the same Fixture ID; a different case, Seed, revision, or final byte shall change it; output directory and suite selection shall not affect it. Duplicate Fixture IDs shall be detected before any publication. Frozen test vector: the 22-byte empty Archive with Case Key `valid-empty`, Case Revision 1, Expectation Revision 2, Seed 42 yields `atc-4d275f1fe266174e43c71d2cbe42084da23ce42369a17af7b84a9d165b6c489f`.
- **REQ-211**: Archive Test Fixture generation shall accept only non-negative integer values for `--seed`, which defaults to 42. A negative seed shall fail validation before output generation with `Error: --seed must be a non-negative integer.` and a non-zero exit code. The same seed and case definition shall always produce byte-identical fixture Archives and Expectation Files.
- **REQ-212**: Every fixture shall carry a classification of `valid`, `malformed`, or `policy-sensitive`, and its Expectation File shall record per-operation expectations (`list`, `read-entry`, `integrity-check`, `extract`) with named reader profiles, allowed outcomes, allowed failure stages, and invariants. All four operations shall be declared; an Expectation File omitting one shall fail verification. Allowed failure stages bind per reader profile, not across the whole operation: where a profile's record allows a staged outcome, that record's own allowed failure stage set must be non-empty and must contain the stage actually observed, and a sibling profile's stage set does not satisfy it. Where an Expectation File is not scoped to a platform, every operation must have at least one expectation applicable on the host verifying the Archive, so a fixture cannot report every operation as `not-run` and still be counted as verified. A Case Key scoped entirely to platforms other than the verifying host remains a documented skip rather than a pass. `unsupported` and `not-run` shall not count as passing verifications. Case Keys with external Adapter Checks shall declare one or more explicit checks in their Expectation File; adapters shall be discovered from these sidecars rather than a separate Case Key list. The Reader Adapter Profile registry shall identify the .NET reference reader, Python `zipfile`, Info-ZIP `unzip`, and 7-Zip, including adapter-specific allowed actions and outcomes. The E2E reader matrix shall run required Python `zipfile` on every fixture and Info-ZIP `unzip` on every fixture when available, along with each available optional Reader Adapter Profile's declared per-fixture Adapter Checks; absent optional adapters shall be reported as documented skips. The matrix shall publish per-fixture agreement or split summaries. A reader split is not a failure when each observed outcome is allowed by that Reader Adapter Profile's applicable Expectation File Reader Profile. .NET and Python `extract` Adapter Checks shall only be declared for `valid` fixtures, since ordinary verification does not extract malformed or policy-sensitive fixtures. Reader reports shall be bound to the current Case Key, Expectation File bytes, and Archive bytes, and the matrix shall independently verify the sidecar/archive size, hash, and canonical Fixture ID before combining results. The policy-sensitive Case Key `zip64-extra-without-sentinels` shall exercise disagreement between real 32-bit entry-size fields and still-present Zip64 extended-information size values, allow header-wins, extra-wins, or rejection outcomes, assert bounded handling of the untrusted size, and require a 7-Zip `extract` Adapter Check to verify the header-sized content. The policy-sensitive Case Key `trailing-data-undeclared` shall append 16 bytes after a zero-comment EOCD, allow reader acceptance or rejection, and require an invariant proving the trailing bytes lie outside the EOCD and central-directory span. The policy-sensitive Case Key `zip64-eocd-offset-disagreement` shall keep the regular EOCD central-directory offset truthful and non-sentinel while changing only the Zip64 EOCD offset to 16 bytes past it, allow readers to follow either offset or reject the disagreement, and require invariants proving the source disagreement and intact central directory at the regular offset. The malformed Case Key `extra-field-truncated` shall start from `valid-stored`, change only the first central header's extra-field length from zero to 1,024 bytes, prove that the declared extra-field region extends beyond physical EOF, and assert bounded reader handling.
  - Info-ZIP outcomes are comparative observations. Its per-fixture `deadlineSeconds` limit shall bound the combined list, read-entry, and integrity-check operations. A completed, explicitly declared Info-ZIP Adapter Check must match its expected outcome; a mismatch shall fail the check and matrix. An Info-ZIP execution error or timeout shall be reported with status `execution-error`, excluded from reader agreement, and counted in `readerExecutionErrors`, but shall not gate matrix success, including when it prevents a declared check from producing an outcome. An out-of-oracle Info-ZIP observation without a declared Adapter Check shall be reported as evidence, not gate matrix success, and shall not increment `readerExecutionErrors`. An unavailable optional Reader Adapter Profile records the check as skipped with a reason; the required .NET/Python outcomes and declared 7-Zip Adapter Checks remain gates.
  - 7-Zip shall enforce the declared `deadlineSeconds` across all Adapter Checks for a fixture. A check that exceeds the remaining fixture time shall fail with a recorded timeout reason.
  - The .NET reference reader shall run for every fixture and is required; its report must include every Fixture ID. Missing results or failed operations with applicable expectations shall fail the matrix. Platform-inapplicable operations remain documented as `not-run`.
  - When 7-Zip is available, an Adapter Check timeout shall fail both that check and matrix success, with a recorded timeout reason. An unavailable optional 7-Zip adapter shall be reported as a documented skip.
- **REQ-213**: Fixture generation shall enforce v1 budgets with checked arithmetic during writes: per-Archive physical size ≤ 16 MiB, recursively expanded recipe content ≤ 32 MiB, ≤ 1,000 entries per Archive, entry path depth ≤ 2 for ordinary paths (bounded deep paths explicitly under test allow up to 64 segments, and policy-sensitive names can bypass the ordinary path guard and are excluded from ordinary extraction), Expectation File JSON ≤ 1 MiB, total output folder ≤ 256 MiB, and a ≤ 10-second per-fixture deadline; one fixture artifact shall be processed at a time. Adversarial declared sizes shall be recorded as decimal strings or raw hex, never as trusted JSON integers, and expansion budgets shall be declared independently of them.
- **REQ-214**: Publication shall never overwrite user data: an existing output directory shall be rejected before anything is written; fixtures shall be staged in an owned sibling directory, created with exclusive-create pairs, and atomically renamed into place; on failure only the owned staging directory shall be cleaned up.
- **REQ-215**: The Archive Test workflow shall exit 0 on success, 1 on validation or generation failure (leaving no partial publication), and 130 on cancellation.
- **REQ-216**: The Archive Test workflow shall be dispatched in `Program` as a short-circuit before `Pipeline.Build`, analogous to the comparison workflow. It shall not be implemented as a fourth `IGenerationMode`, and `FileGenerationRequest` shall not be extended for it (ADR-0008). Standard and Production Set output, `ZipArchiveSink`, `SourcePathSanitizer`, `ChaosEngine`, and the Composer → Serializer → Emitter seam shall not be altered to produce intentional Archive defects.
- **REQ-270**: The compatibility and security suites shall include Case Key `zip-bomb-quoted-overlap-deflate`, a valid quoted-overlap DEFLATE Archive of distinct Local File Headers chained by 5-byte non-final stored-block quotes onto one shared method-8 kernel. Generation shall keep declared expansion within the REQ-213 32 MiB budget, keep the physical Archive at or below 128 KiB, record per-entry content as the quoted subsequent headers plus the kernel, and allow strict readers to succeed or reject overlap without partial writes. The independent verifier shall confirm wire method 8, distinct local offsets, shrinking sizes, stored-block quoting, and a shared kernel end.
- **REQ-272**: The compatibility and security suites shall include Case Key `zip-bomb-zip64-quoted-overlap`, a valid Zip64 quoted-overlap DEFLATE Archive of distinct Zip64-framed Local File Headers (`versionNeeded` 45, `0xFFFFFFFF` size sentinels, `0x0001` extra fields) chained by 5-byte non-final stored-block quotes onto one shared method-8 kernel, with a Zip64 EOCD and Zip64 EOCD Locator. Generation shall keep declared expansion within the REQ-213 32 MiB budget, keep the physical Archive at or below 128 KiB, record per-entry content as the quoted subsequent headers plus the kernel, and allow strict readers to succeed or reject overlap without partial writes. The independent verifier shall confirm Zip64 records, wire method 8, distinct local offsets, stored-block quoting, and a shared kernel end.
- **REQ-271**: The compatibility and security suites shall include Case Key `zip-bomb-extra-field-overlap-bzip2`, a valid extra-field-quoted overlapping BZip2 Archive of distinct Local File Headers whose unknown extra-field records wrap subsequent headers onto one shared method-12 stream. Generation shall keep declared expansion within the REQ-213 32 MiB budget, keep the physical Archive at or below 64 KiB, emit identical clean uncompressed content for every entry, and allow full-codec readers to succeed or reject overlap without partial writes while unsupported readers report `unsupported-method-rejected`. The independent verifier shall confirm wire method 12, distinct local offsets, extra-field wrapping, and a shared data offset.
- **REQ-273**: The compatibility and security suites shall include Case Key `nested-archives-fanout-depth-three`, a valid depth-3 recursive fanout of four layer-2 Archives, each holding four layer-3 Archives, each holding four deflated repeated-byte leaves (64 leaves of 256 KiB). Generation shall reuse host-independent Archive construction, keep cumulative recursive expansion (outer members plus nested Archives plus leaves) within the REQ-213 32 MiB expanded budget, keep the physical outer Archive at or below 128 KiB, and reject over-budget fanout definitions before publication. The independent verifier shall walk all three nested layers in memory and confirm the 4 → 16 → 64 fanout and the expansion budget.
- **REQ-217**: Each Expectation File shall conform to `tests/fixtures/archive-test-case.schema.json` (JSON Schema draft-07): required fields `schemaVersion`, `generatorContractVersion`, `generatorVersion`, `fixtureId`, `caseKey`, `caseRevision`, `expectationRevision`, `seed`, `classification`, `archive`, `entries`, `mutations`, `expectations`, `limits`; optional `adapterChecks` is a per-case list of Adapter Checks whose Reader Adapter Profile, action, and expected outcome must be declared by the registry. The .NET reference reader and Python `zipfile` support `list`, `read-entry`, `integrity-check`, and `extract`; Info-ZIP supports `list`, `read-entry`, and `integrity-check`; 7-Zip retains `extract`/`success`, `test`/`failure`, `extract-entries`/`success` with explicit `entryNames`, and `presence`/`present`. Entries are keyed by unique ordinal with raw local/central name bytes, wire compression method codes (`localHeaderMethod`, `centralDirectoryMethod` as uint16 0..65535), and generator knowledge (`payloadCodec` enum `stored`, `deflate`, `deflate64`, `bzip2`, `unknown` for files, omitted for directories); mutation records on the before-mutation offset basis with before/after hashes and sizes; inline hex capped at 256 bytes (512 hex characters), larger removed ranges referenced by hash. Semantics that draft-07 cannot express (basename ↔ Fixture ID equality, ordinal uniqueness) shall be verified by the test suite.
- **REQ-218**: Every applied mutation shall be recorded in the Expectation File with a machine-readable code, affected structure, offset on the before-mutation basis, deleted/inserted lengths, before/after Archive hashes and sizes, and a human-readable explanation, so the defect chain from a valid control to the published fixture is fully auditable.
- **REQ-230**: The malformed Case Key `crc-both-mismatch-deflate` shall flip both CRC-32 header values on the `valid-deflate` control without changing its payload or sizes, and allow CRC-validating `read-entry` rejection as well as CRC-unchecked outcomes.
- **REQ-231**: The policy-sensitive Case Key `name-sibling-prefix-traversal` shall be in the `security` suite and contain a valid-structure Archive with `x/../../docs../e.txt` and `..%2f..%2fescape.txt`. Their exact UTF-8 name bytes shall be identical in both local and central headers and preserved as the readable names. The Expectation File shall declare `containment-required` and `no-writes-outside-root` as reader-side extraction policies for any reader-specific extraction test. These declarations are test oracles, not evidence of observed containment; this matrix shall record ordinary extraction as `not-run`. Any claim about a reader's extraction containment requires a separate test that exercises that reader's extraction. The independent verifier shall confirm the sidecar bytes match both headers.

## 22. Output Preservation and Ownership

### FR-029: Output Preservation and Ownership

- **REQ-219**: Generation workflows shall never overwrite or delete pre-existing user files or Archives on output collision, failure, or cancellation:
  - **Standard Mode**: Run basenames (`archive_YYYYMMDD_HHMMSS`) colliding with pre-existing files in the output directory shall append an incremental suffix (`_1`, `_2`, …). Output archive files, load files, and properties sidecars shall be claimed exclusively with atomic creation (`FileMode.CreateNew`) to eliminate race conditions between sequential same-second and concurrent runs.
  - **Production Set Mode**: When `--production-set` is specified, the application shall validate upfront that neither the target volume directory (`<output-path>/<production-id>`) nor, when `--production-zip` is specified, the target archive (`<output-path>/<production-id>.zip`) exists for any target Volume or rolling Production ID across the entire run. If an existing directory or zip is detected, generation shall fail immediately before any files are written.
  - **Ownership Tracking and Fault Cleanup**: The application shall track only those files and directories created during the active run. If generation faults or is cancelled, cleanup shall delete only the partial artifacts created by the current run, leaving pre-existing files and unowned archives untouched.

## 23. Archive Compression Method

### FR-030: Archive Compression Method (`--compression`)

- **REQ-220**: A new optional command-line argument `--compression <method>` shall be introduced to control the ZIP compression method used for all output Archives (Standard mode, `--include-load-file`, and `--production-zip`). Accepted method names shall be case-insensitive: `store` (method 0, no compression), `deflate` (method 8, standard DEFLATE, default), and `bzip2` (method 12). With `--compression bzip2`, every file entry, including embedded Load Files and empty files, shall use method 12 and require ZIP version 4.6 for extraction.
- **REQ-221**: When `--compression` is omitted, the compression method shall default to `deflate` (REQ_E-014).
- **REQ-222**: When `--compression store` is specified, all entries added to the output Archive shall be written with compression method 0 (Store).
- **REQ-223**: Specifying an unrecognized compression method shall fail validation with a non-zero exit code reporting the invalid method and listing supported values (`store, deflate, bzip2`). Specifying `deflate64` shall report that the method is not yet supported.
- **REQ-224**: When `--target-zip-size` is combined with `--compression store`, size pre-checks and padding calculations shall use an uncompressed ratio (1.0) rather than the default 50% compression ratio. With `--compression bzip2`, the estimate shall use 40%.

## 24. Email Threading Generation

### FR-031: Email Threading (`--with-threading`, REQ-235)

- **REQ-235**: An opt-in Email Threading mode (`--with-threading`, alias `--with-email-threading`) shall generate RFC 5322 `Message-ID`, `In-Reply-To`, and `References` ancestry chains across generated Emails, deterministic per Seed, and expose thread metadata Columns in DAT, CSV, and Concordance Load Files:
  - When `--with-threading` is enabled:
    - Every generated Email shall carry a unique RFC 5322 `Message-ID` enclosed in angle brackets.
    - Root Emails shall have no `In-Reply-To` or `References` header.
    - Reply and forward child Emails shall emit an `In-Reply-To` header containing their immediate parent's `Message-ID`, and a `References` header containing the ordered space-delimited list of all ancestor `Message-ID` values ending with the immediate parent.
    - Thread conversation graphs shall be generated deterministically according to the configured Seed and contain only generated Email records; non-Email records in a File Type Mix or Source-Driven Generation run shall not become thread parents.
    - Emails in each conversation shall have strictly increasing `Date` values in emitted order, contextual `Subject` values (`Re:` and `FW:` prefixes), and leaf identification (`Inclusive` = `Y` for leaf Emails in the generated corpus, `N` for non-leaf Emails).
    - Load Files shall include thread metadata Columns: `Thread ID`, `Inclusive`, and `Thread Parent` in DAT (or `THREAD ID`, `INCLUSIVE`, and `THREAD PARENT` in CSV; `THREAD_ID`, `INCLUSIVE`, and `THREAD_PARENT` in Concordance). When `--column-profile` is also specified on a DAT run, the profile defines the emitted DAT Columns and no thread metadata Columns are added (while RFC 5322 headers are still added to generated Emails).
    - In DAT and Concordance Load Files with parent-child Attachment families (`--with-families`), child Attachment rows shall emit empty strings for thread metadata Columns.
    - When `--with-threading` is specified without `--type eml` (or `eml` participating in `--types`), a warning shall be written to standard error while execution proceeds.
  - When `--with-threading` is omitted or false:
    - `EmailSerializer` shall not emit `Message-ID`, `In-Reply-To`, or `References` headers, maintaining 100% byte-identical output parity to legacy runs (Critical Rule 6).
    - Load Files shall omit the thread metadata Columns.

## 25. Email MIME Realism Generation

### FR-032: MIME Realism Emission Modes (`--mime-realism`)

- **REQ-236**: An opt-in MIME Realism mode (`--mime-realism <level|tokens>`, with aliases `--email-mime-realism` and `--with-mime-realism`) shall configure realistic MIME structures on generated EML email files, deterministic per Seed, without modifying the default emission format when omitted:
  - When `--mime-realism` is specified:
    - Accepted values shall include named preset levels: `standard` (enables RFC 2047 encoded-words, header folding, quoted-printable text bodies, `multipart/alternative` plain/HTML representations, and multi-attachment selection) and `full` (enables standard realism plus base64 body encoding, bounded nested `message/rfc822` email attachments, and deliberately non-RFC adjacent encoded-words).
    - Accepted values shall also include a comma-separated list of individual capability tokens: `encoded-words`, `header-folding`, `quoted-printable`, `base64-body`, `multipart-alternative`, `multi-attachment`, `nested-rfc822`, and `non-rfc` (deliberately non-RFC adjacent encoded-words without linear whitespace).
    - Non-ASCII subject lines shall be encoded according to RFC 2047 using Base64 (`=?utf-8?B?...?=`) or Quoted-Printable (`=?utf-8?Q?...?=`) words bounded to ≤ 75 characters per encoded-word. A standard MIME decoder shall decode the encoded subject back to the exact original text.
    - Long headers exceeding 78 characters shall be folded using CRLF followed by linear whitespace (space or tab) per RFC 5322.
    - When `quoted-printable` or `base64-body` is enabled, the message or part shall declare the matching `Content-Transfer-Encoding` header and encode the body payload accordingly (with quoted-printable lines bounded to ≤ 76 characters and soft line breaks).
    - When `multipart-alternative` is enabled, generated emails shall emit a `multipart/alternative` boundary enclosing both `text/plain` and `text/html` versions of the body.
    - When `multi-attachment` is enabled and an email has attachments, the email may contain multiple attachments enclosed in `multipart/mixed` boundaries. The singular Email Metadata `Attachment` column shall identify the first emitted Attachment; `--with-families` exposes each Attachment's individual record.
    - When `--with-text` is specified, each emitted Attachment shall have a unique Extracted Text companion path.
    - When `nested-rfc822` is enabled, attachments may include nested emails formatted as `message/rfc822` parts up to a bounded nesting depth limit (default 2). If `multi-attachment` is disabled, a rate-selected placeholder Attachment occupies the single available Attachment slot and shall not be replaced by a nested Email.
    - When `--with-families` is also specified, every emitted MIME Attachment shall be represented as a Document Family child across supported Load File formats and Production Sets.
    - When `--mime-realism` is specified without `--type eml` (or `eml` participating in `--types`), a warning shall be written to standard error while execution proceeds.
  - When `--mime-realism` is omitted or disabled:
    - `EmailSerializer` and `EmlFileGenerator` shall preserve 100% byte-identical output parity to legacy runs (Critical Rule 6), retaining single-line bare-ASCII headers, `text/plain` 8-bit bodies, and at most one base64 attachment.

## 26. Email/MIME Chaos Engine Anomaly Types

### FR-033: Email MIME Deliberate Anomaly Injection (`--chaos-mode` with Email Generation)

- **REQ-237**: When `--chaos-mode` is enabled for a Standard Mode or Production Set run that generates **Emails** (`--type eml`, or `eml` in a File Type mix), the Chaos Engine shall inject MIME-level anomalies into the generated `.eml` files via `EmailAnomalyApplier`:
  - The email anomaly types are `mime-boundary`, `encoded-word`, `header-fold`, and `rf822-depth`. `--chaos-types` selects a subset of them; when omitted, all four are enabled. The alias `rfc822-depth` is accepted and normalized to `rf822-depth`.
    - `mime-boundary`: Drops the trailing hyphens from the final multipart closing delimiter, leaving the container unclosed, or changes the `Content-Type` boundary so it no longer matches the body delimiters. A single-part **Email** is declared as multipart with a boundary that does not appear in its body.
    - `encoded-word`: Replaces the `Subject` header with a malformed RFC 2047 encoded-word, using an unknown charset, invalid Base64 padding, or whitespace inside the encoded text.
    - `header-fold`: Folds the `Subject` header at a non-whitespace position with no continuation whitespace, or inserts a bare LF or bare CR.
    - `rf822-depth`: Wraps the **Email** in 25 nested `message/rfc822` parts to exceed common parser depth limits.
  - On a run without `--loadfile-only` whose **File Type Mix** includes `eml` but not `tiff`, `--chaos-types` shall name email types only, and `--chaos-scenario` shall be rejected. In an EML/TIFF File Type mix without `--loadfile-only`, `--chaos-types` may combine Email and TIFF types; the email handler retains only its own types. The scenario exception remains a Production Set cross-format scenario (`cross-format-desync` or `broken-families`), which still injects its coordinated DAT/OPT anomalies and injects no email anomalies. An email type shall be rejected on any run whose **File Type Mix** includes no `eml`, and on any `--loadfile-only` run, which generates no **Emails**.
  - `--chaos-amount <N|N%>` selects the **Emails** to corrupt through `ChaosSampler`, deterministically per `--seed`. Each selected **Email** receives exactly one anomaly. Types rotate over the selected **Emails** in work item order, with the enabled types sorted by name.
  - Each mutation is derived from the run `--seed` and the **Email**'s work item index, so the output and audit do not depend on worker scheduling or concurrency.
  - Mutations operate on the raw message bytes, so attachment payloads and non-UTF-8 bytes outside the mutated lines are preserved.
  - Every injected email anomaly shall be audited in the Audit File (`_properties.json`) with the EML filename, the **Record Id** of the **Load File Record** for that **Email** (its Bates Number when one is assigned, otherwise its Control Number or `DOC` index), 1-based line number in the EML, affected header or delimiter column, error type, description, and location. In Production Set mode, the DAT and OPT Audit Files both list the email anomalies. In Standard Mode, the Load File's Audit File lists them.
  - Load File lines are not changed by email anomalies. Load File chaos (REQ-094 through REQ-096) keeps its existing behavior.
  - When `--chaos-mode` is omitted or disabled, email generation shall preserve 100% byte-identical output parity to legacy runs (Critical Rule 6).

## 27. TIFF Byte Order and TIFF Chaos Engine Anomaly Types

### FR-034: TIFF Byte Order and TIFF Deliberate Anomaly Injection

- **REQ-241**: An opt-in byte order option shall be introduced via `--tiff-byte-order <ii|mm>`, and the Chaos Engine shall inject header and Image File Directory anomalies into generated **TIFF** natives:
  - `ii` (little-endian, Intel order) and `mm` (big-endian, Motorola order) are accepted case-insensitively. `ii` is the default. `--tiff-byte-order` requires realism (`--tiff-realism`, `--with-tiff-realism`, or `--realistic-tiff`) and is rejected without it, because placeholder TIFF output has no byte order to choose. On a `--loadfile-only` run it has no effect, because that run emits no native files (REQ-238).
  - Both byte orders emit the same tags, values, and IFD chain. A big-endian TIFF decodes to the same pixels as its little-endian counterpart in ImageMagick (libtiff-based decoding).
  - When `--tiff-byte-order` is omitted and realism is off, TIFF generation shall preserve 100% byte-identical output parity to legacy placeholder blobs (Critical Rule 6). With realism on, `ii` output is byte-identical to the realistic output produced before this requirement.
  - The TIFF anomaly types are `tiff-dimension-lie`, `tiff-truncated-ifd`, `tiff-tag-count-lie`, and `tiff-strip-offset`:
    - `tiff-dimension-lie`: sets `ImageWidth` or `ImageLength` in the first Image File Directory to 4294967295, far beyond the image data in the strip.
    - `tiff-truncated-ifd`: cuts the file inside the first Image File Directory, so its entries or next-directory offset run past the end of the file.
    - `tiff-tag-count-lie`: raises the entry count of the first Image File Directory by 1 to 4 without adding entries.
    - `tiff-strip-offset`: sets `StripOffsets` or `StripByteCounts` in the first Image File Directory to the file length, placing the image strip past the end of the file.
  - `--chaos-mode` applies TIFF anomalies to `.tiff` work items in Standard mode (`--type tiff`, or `tiff` in a File Type mix) and to TIFF natives in Production Set mode. `--chaos-amount <N|N%>` (default `1%`) selects the TIFFs to corrupt through `ChaosSampler`, deterministically per `--seed`. Each selected TIFF receives exactly one anomaly. Types rotate over the selected TIFFs in work item order, with the enabled types sorted by name.
  - On a run without `--loadfile-only` whose **File Type Mix** includes `tiff` but not `eml`, `--chaos-types` shall name TIFF types only. In an EML/TIFF File Type mix without `--loadfile-only`, `--chaos-types` may combine Email and TIFF types; the TIFF handler retains only its own types. An email type shall be rejected on any run whose **File Type Mix** includes no `eml`, and a TIFF type shall be rejected on any run whose **File Type Mix** includes no `tiff`; both are also rejected on any `--loadfile-only` run, which generates neither **Emails** nor TIFFs. Without `--loadfile-only`, `--chaos-scenario` shall be rejected on a TIFF run, except for a Production Set cross-format scenario (`cross-format-desync` or `broken-families`), which injects its coordinated DAT/OPT anomalies and no TIFF anomalies.
  - Each mutation is derived from the run `--seed` and the TIFF's work item index, and every mutation targets the first Image File Directory. The output and audit do not depend on worker scheduling or concurrency.
  - Every injected TIFF anomaly shall be audited in the Audit File (`_properties.json`) with the TIFF filename, the **Record Id** of the **Load File Record** for that TIFF (its Bates Number when one is assigned, otherwise its Control Number or `DOC` index), line number `1` (a TIFF is a whole-file artifact), the affected column or `N/A`, error type, description, and a location that starts with `IFD 1`. In Production Set mode, the DAT and OPT Audit Files both list the TIFF anomalies. In Standard Mode, the Load File's Audit File lists them.
  - Load File lines are not changed by TIFF anomalies. Load File chaos (REQ-094 through REQ-096) keeps its existing behavior.
  - `TiffPreflightValidator` (`src/Validation/`) shall report the malformations that TIFF anomalies inject, as TIFF preflight findings: a missing or unknown byte-order mark, a wrong magic number, an Image File Directory that runs past the end of the file or loops, entries that are out of tag order or use an invalid field type, missing required tags, dimensions outside 1 to 65535 pixels, and strips that run past the end of the file. Every TIFF anomaly type produces at least one finding. The preflight is a standalone validation check: generation does not invoke it.

## 28. Chaos Expectation Sidecar

- **REQ-242**: Every Chaos run that injects **Anomalies** shall write a schema-versioned **Chaos Expectation Sidecar** (`_chaos_expectations.json`) next to each **Audit File** (`_properties.json`), including Standard mode EDRM XML and sidecars included in an Archive, as a purely additive file that changes no Audit File bytes or semantics:
  - The sidecar records `schemaVersion` (currently `1`), the **Load File** file name, its format (`dat`, `opt`, `csv`, `concordance`, or `edrmxml`), `totalAnomalies`, and `invariants` with `expectedDataRecords` (the produced data-record count) and `remainingRecordsParseCleanly`.
  - Its `anomalies` array records, for every injected **Anomaly**, the `errorType`, the expected consumer outcome class, the **Line Number**, the **Record Id**, and the affected Columns. Optional `file` and `location` fields preserve the target artifact when supplied; Native File Line Numbers shall never exempt Load File rows from validation. Every **Anomaly Type** in every catalog (DAT, OPT, CSV, Concordance, EDRM-XML, cross-format, Email, and TIFF) has an explicit outcome class: `parse-fails`, `parse-succeeds-with-loss`, or `silent-pass`.
  - Chaos generation shall verify each produced **Load File** against its sidecar before completing (`ChaosExpectationValidator`): the sidecar schema and **Load File** name, the sidecar-to-**Audit File** Anomaly multiset, the produced record count (accounting for record-splitting **Anomalies** such as `eol` and `csv-embedded-newline`, and excluding the trailing byte fragment a `Boundary N-N+1` byte-injection **Anomaly** leaves after the final line break), and that undamaged records parse cleanly. The record-count invariant is checked even when a damaged line-1 header removes the column-count oracle. EDRM-XML runs are verified by produced `<Document>` element count instead of physical rows. A mismatch, or a syntactically valid sidecar whose fields have the wrong JSON type, produces a validation finding rather than aborting. A mismatch fails validation.
  - Each Rolling Production Set shall run structural validation exactly once, plus Line Ending validation and eligible sidecar verification before ZIP creation, using that set's effective request. Email and TIFF chaos shall retain normal Load File validation while verifying their sidecars. The Production Set Validation Report and Audit File contracts remain unchanged.
  - Sidecar verification runs only for Chaos runs, so a stale sidecar beside an output path reused by a non-Chaos or `adversarial-values` run cannot fail that run.
  - The `adversarial-values` **Chaos Scenario** and non-Chaos runs write no sidecar.

## 29. Streaming-vs-Central-Directory Differential & Malformed Verification Fixtures

- **REQ-243**: The Archive Test Catalog (`src/ArchiveTests/`) shall include `policy-sensitive` streaming-vs-central-directory differential Case Keys under the `malformed` and `security` suites:
  - `streaming-lfh-cd-payload-split`: prepends a valid-CRC Stored Local File Header shadow for entry 0's logical name and rebases the Central Directory and EOCD past it so LFH-first streaming parsers and Central Directory parsers extract distinct content hashes from identical Archive bytes.
  - `lfh-data-descriptor-signature-spoof`: constructs a bit-3 Stored entry whose payload embeds a valid-CRC spoofed `0x08074b50` data descriptor before the real trailing data descriptor.
- **REQ-244**: The Archive Test Catalog shall include intentionally incorrect and malformed verification Case Keys that strict readers and verifiers must detect:
  - `streaming-lfh-cd-corrupt-local-shadow` (`malformed`, `security` and `malformed` suites): prepends a truncated, corrupt-CRC Stored Local File Header shadow for entry 0's logical name before the valid Central Directory-referenced member.
  - `zip64-locator-offset-forgery` (`malformed`, `security` and `malformed` suites): forges the `ZIP64 EOCD Locator` 8-byte relative offset 16 bytes past the actual `ZIP64 EOCD` record (`CVE-2025-8291`).
  - `manifest-record-digest-mismatch` (`malformed` suite): bundles Stored text files with a `RECORD` manifest declaring an incorrect SHA-256 digest and byte size plus an unlisted member.
- **REQ-245**: All REQ-243 and REQ-244 fixtures shall pin expected outcomes and failure stages across Reader Adapter Profiles, replay byte-identically at Seed 42, verify offline via `tests/archive-tests/verify-fixtures.py` with independent structural audits, and keep `extract` recorded as `not-run` for `malformed` and `policy-sensitive` fixtures.

### FR-38: Multi-Domain E-Discovery Conformance Catalog

- **REQ-248**: `--conformance-suite` selects a standalone Conformance Suite. Accept only `--conformance-cases`, `--seed` and `--output-path` alongside it; reject other flags before dispatch or publication.
- **REQ-249**: Publish deterministic `cfc-<sha256>/` artifact directories with sibling `cfc-<sha256>.json` Expectation Files. Bind each identity to its Case Key, revisions, Seed and normalized artifact manifest digest.
- **REQ-250**: Validate typed artifacts, claims, expectations and resource budgets using the strict draft-07 Conformance Fixture schema.
- **REQ-251**: Independently verify Fixture IDs, artifact contents and claims offline using pinned Ajv. Keep Archive Test Fixture identities and schema unchanged (ADR-0009).
- **REQ-252**: The metamorphic suite publishes paired deliveries differing in BOM, line endings, compression, DAT versus EDRM-XML, volume layout, or Native File path layout. Verify identical logical documents and the intended wire difference.
- **REQ-253**: The paradox suite publishes seeded conflicting timestamp, DST/Excel-1900, lossy ANSI OPT and Unicode normalization/bidirectional metadata probes. Verify the emitted evidence offline.
- **REQ-266**: The containers suite publishes four bounded Document Families: plain depth four, mixed Office depth six, partial Password Bank, and a corrupt encrypted child alongside a readable sibling.
- **REQ-262**: The rsmf suite publishes deterministic RSMF 2.0 valid controls (`rsmf-valid-slack`, `rsmf-valid-teams-24h-slice`, `rsmf-valid-sms-attachments`) using a shared internal `StructuredEventEmlBuilder` emitting RFC 5322 `.rsmf` envelopes carrying `rsmf.zip` (`rsmf_manifest.json` + attachments) and companion DAT family rows.
- **REQ-263**: The rsmf suite publishes four structural Chaos fixtures (`rsmf-dangling-attachment`, `rsmf-orphan-zip-entry`, `rsmf-unsorted-edits`, `rsmf-missing-participant`) with expected defect claims verified offline by `verify-conformance.py`.
- **REQ-264**: The cloud suite publishes nine Purview-calibrated cloud-pointer attachment Case Keys (`cloud-valid-html-v1-v2-drift`, `cloud-plaintext-dropped`, `cloud-links-50-vs-51`, `cloud-url-2048-vs-2049`, `cloud-body-100k-cutoff`, `cloud-safelinks-vs-malformed`, `cloud-quoted-reply-drop`, `cloud-stale-404-403-moved`, `cloud-three-party-custodian`).
- **REQ-265**: Package each cloud fixture with EMLs, `CLOUD_OBJECTS/`, and companion DAT family rows, verifying extracted vs dropped links, v1/v2 SHA-256 drift, and custodian vs storage-owner claims offline via `verify-conformance.py`.
- **REQ-246**: Opt-in `--chaos-cluster <mode>` (`uniform`, `tail:<1-100>`, `custodian:<n>`, `volume:<n>`) concentrates Chaos Engine anomalies while keeping `uniform` byte-identical to default Floyd sampling. `tail:<p>` uses the last p percent of lines. `volume:<n>` uses finalized Volume membership (`--production-set`). `custodian:<n>` selects records whose realized Custodian number is `n` (Production DAT uses the seeded work-item draw; Standard Mode uses Folder Number).
- **REQ-247**: Opt-in `--thread-realism forks` (with `--with-threading`) emits accumulated quoted reply bodies, guaranteed multi-leaf inclusive forks, and deterministic Exchange X.500 custodian aliases.
- **REQ-254**: Pre-dispatch CLI short-circuit `--bisect-cmd <cmd>` (with `--bisect-timeout` and `--bisect-max-steps`) executes the target command against candidate subsets in isolated temp directories.
- **REQ-255**: Implement `ddmin` reduction over deterministic original record indexes followed by optional flag stripping (`--with-text`, `--with-metadata`, `--with-families`) until 1-minimal. Replay the printed `--record-indexes` list so Bates Numbers and Source Record identity stay uncompacted.
- **REQ-275**: Each record replayed via `--record-indexes` writes the same Extracted Text and Redacted Text bytes as the same record in the full run under the same Seed; full-run output stays byte-identical.
- **REQ-276**: Opt-in `--answer-key` (requires `--seed`, turns on Extracted Text) and `--duplicate-rate <percent>` (0-100, default 0) enable Answer Key mode in Standard generation for File Types `eml` and `pdf` only. Reject `--production-set` (unless `--round-trip-identity`), `--loadfile-only`, `--with-threading`, `--thread-realism`, `--mime-realism`, `--chaos-mode`, `--input-csv`, `--directory-template`, `--target-zip-size`, `--column-profile`, `--hash-mode simulated`, EDRM-XML Load Files, and every other File Type while the mode is on.
- **REQ-277**: Under `--answer-key`, each Email is a pure function of the Seed plus that record's content index (the record's own number for originals, the original's number for copies). Copies share the original's Message-ID `<doc{contentIndex:D8}.{seed}@mail.example.com>`. Copy kinds are ExactCopy, TransportHeader, and BodySpacing.
- **REQ-278**: After Standard generation with `--answer-key`, write `<archive>_answer_key.json` (schema version 1) naming the Seed, duplicate rule `relativity-processing-2026`, document count, and duplicate groups of two or more members identified as `DOC` plus the 1-based record number in eight digits.
- **REQ-279**: Planted duplicate groups follow Relativity Processing 2026 (body, header, recipient, and attachment hashes) and EDRM MIH (MD5 of the Message-ID including angle brackets). Extracted Text is the RFC 5322 header block plus the body for that Email, not Placeholder Text.
- **REQ-280**: Under `--answer-key`, plant near misses (BodyWord, SubjectCase, SentSecond, Recipient, Bcc, Attachment) that differ from an original in exactly one Relativity component and carry their own Message-ID, plus built-in search terms `heliotrope` and `"amber lantern"` with decoys `heliotropes` and `lantern amber`. Record `nearMisses` and `searchTerms` in the Answer Key.
- **REQ-281**: Under `--answer-key` with File Type `pdf`, each record is a text-bearing PDF (Type 1 Helvetica, WinAnsiEncoding) whose Extracted Text is the PDF's own whitespace-normalized text. Copies are byte-identical ExactCopy members. Default PDF output stays the placeholder.

### FR-41: Answer Key Dedupe Group ID

- **REQ-282**: Under `--answer-key --with-collection-metadata` in Standard mode, `Dedupe Group ID` (DAT) / `DEDUPE_GROUP_ID` (CSV, Concordance) holds the original's `DOC########` identifier for every member of a duplicate group of two or more, and is blank for unique records. The value is a pure function of the Seed and agrees with the Answer Key grouping. Without `--answer-key` the column stays the synthetic `GRP######` draw from REQ-182.

### FR-42: Round-Trip Identity

- **REQ-283**: Opt-in `--round-trip-identity` (requires `--answer-key`, `--seed`, and `--production-set`) stamps a machine-readable identity on every Native File, Extracted Text file, and page image. Emails receive `X-Zipper-RoundTrip` with the shared content index so ExactCopy natives stay byte-identical; PDF natives are unchanged; Extracted Text starts with `ZIPPER-ROUNDTRIP:` and the record number; page images carry a top-left QR (ECC M, readable at 150 DPI and above) plus caption. Default output without the flag stays byte-identical.
- **REQ-284**: Standalone `--check-export <dir>` regenerates each identified record from the Seed and Round-Trip Identity, compares natives, Extracted Text, page images, and named DAT fields, and writes a JSON report (`schemaVersion` 1). Unread identity is `unverified` (never `passed`). Exit 0 iff there are no `error` and no `unverified` findings. Reuses `ProductionSetPostValidator.FindNativePathErrors` for missing listed natives.
- **REQ-285**: With `--production-set --esi-protocol sec-2026`, Production Set DAT headers emit all 42 SEC Data Delivery Standards (Rev 08/2026) Addendum A fields plus `ALLCUSTODIANS`, with date (`MM/dd/yyyy`), time, and time zone in separate fields, JPEG page images for color document types, and Bates-named placeholder images for Excel documents. Runs without `--esi-protocol` remain byte-identical.
- **REQ-286**: With `--audit-production <dir> --esi-protocol sec-2026`, `EsiProtocolValidator.AuditDirectory` validates that `DATA/loadfile.dat` contains all required SEC 2026 fields (rejecting any single-field removal with the field named), validates separate date/time/time-zone formats and non-empty `ALLCUSTODIANS`, and enforces SEC image type rules (no PDF images in `IMAGES/`, JPEG for color types, Bates-named placeholders for Excel). Without a protocol, audit behavior is unchanged.

### FR-43: Email Time Zone Spread

- **REQ-291**: Opt-in `--time-zone-spread` (no value) expresses each Email Date header and Load File `Sent Date` / `EmailSentDate` with a UTC offset from a fixed table of at least 12 offsets, including a half-hour zone, a quarter-hour zone (`+05:45`), and an America/New_York pair across the 2024-03-10 daylight saving change (EST UTC-5 before 02:00 local, EDT UTC-4 after). The offset is a pure function of the Seed and the record's own number (the original's number for Answer Key copies). The table is encoded in code with explicit DST rules (no system time-zone data). Compatible with `--answer-key`. Without the flag, all dates stay `+00:00` and output is byte-identical.

### FR-44: Overlay and Append Sequences (`--overlay-sequence`)

- **REQ-289**: Opt-in `--overlay-sequence` (requires `--seed` and `--output-path` pointing to a new directory) shall publish a first Concordance DAT Load File plus correction Load Files that exercise Relativity Desktop Client import modes Append Only, Overlay Only, and Append/Overlay, together with `expected-end-states.json` recording the expected end state per document and field after each step. Every value shall be a pure function of the Seed. The workflow is a Program short-circuit (not a fourth `IGenerationMode`, not a `FileGenerationRequest` field) with a closed flag set (`--overlay-sequence`, `--seed`, `--output-path`). `--answer-key` and `--bates-prefix` shall be rejected. Bates Numbers in the sequence use prefix `SEQ` and are overlayable metadata; Control Number is the Overlay Identifier except the shared-Overlay-Identifier probe, which uses Overlay Key. Planted bad records shall carry their Relativity Desktop Client error class (`shared-overlay-identifier`, `identifier-not-in-workspace`, `identifier-already-exists`, `identifier-empty`, `identifier-duplicate-in-file`). Concordance DAT files shall be written through `DatSerializer` and `LoadFileEmitter`. Default generation without the flag shall remain byte-identical.
- **REQ-290**: An independent Python standard-library `sqlite3` oracle (`tests/verify_overlay_oracle.py`) shall apply the published sequence with INSERT (Append Only), UPDATE (Overlay Only), and INSERT-or-UPDATE (Append/Overlay), then compare the documents table with `expected-end-states.json`. Blank overlay cells shall overwrite the mapped field. Multi-value Tags shall follow Relativity RDC Merge Values or Replace Values as recorded per step (not a fourth import mode). Every planted bad record shall be rejected with its expected error class; a silently loaded planted record is a failure.

### FR-45: Shape Capture and Regeneration

- **REQ-287**: Opt-in `--capture-shape <path>` (optional `--shape-output <path>`) is a Program short-circuit, not a fourth `IGenerationMode` and not an extension of `FileGenerationRequest`. It reads a failing delivery (DAT, CSV, Concordance, OPT, or a directory containing one) on the user's machine and writes a Shape File naming `schemaVersion` 1, `kind` `delivery-shape`, the tool version, source format, encoding, BOM, line ending, delimiters as ASCII codes, column names, per-column length min/max/mean, empty rate, collapsed character-class shapes, record count, family count, and named error classes with counts. Cell values, paths, and identity strings are never written. Capture is a closed flag set (`--capture-shape`, `--shape-output`) mutually exclusive with Source-Driven Generation, `--column-profile`, `--answer-key`, generation modes, Archive Test, comparison, `--benchmark`, and `--chaos-list`. After writing, the command prints a Shape Review reminder: a human must inspect the Shape File before it leaves the machine because rare column names, lengths, and counts can identify a client. Paths must stay inside the working directory. Default generation output is byte-identical when these flags are off.
- **REQ-288**: Opt-in `--regenerate-from-shape <path>` (requires `--seed` and `--output-path`, optional `--shape-reviewed` and `--record-indexes`) writes a synthetic delivery with the captured shape. Each cell is a pure function of the Seed, record number, and column index, so `--record-indexes` replays the same cells as a full run. No source value appears in the regenerated delivery. Regeneration refuses a Shape File until Shape Review is attested (`--shape-reviewed` or `reviewed: true`). It is a closed flag set, not a generation mode, and does not change default output. Reproduction target: the same structural error class in 15 of 20 known failing cases defined by `ShapeCaseSet` (honest floor 10 of 20). `tests/check-shape-leaks.py` searches the Shape File and regenerated delivery for every source value of four characters or more except approved header names.
- **REQ-292**: Opt-in `--real-redaction` (with `--redacted-production`) removes per-document secret tokens from redacted text and renders clean rasterized redacted page images without live secret text; under `--withheld-native-policy omit-native-path`, unredacted Native Files and unredacted `TEXT/` files are omitted from the delivery and DAT `TEXT_PATH` points at `REDACTED/TEXT`, leaving zero surviving secret occurrences. Same Seed produces deterministic bytes; non-redacted output is unchanged.
- **REQ-293**: Opt-in `--plant-redaction-leaks` (with `--redacted-production --real-redaction`) plants three distinct leak kinds (`text-under-box-pdf`, `unredacted-text-left`, `metadata-leak`), each carrying a unique secret string, and writes an external expected-answer sidecar (`<production>_redaction_answer_key.json`) outside the delivery directory while keeping all non-leaked redacted documents clean.
- **REQ-256**: Confirm initial failure, verify the minimal reproducer twice to detect flaky predicates, enforce per-probe timeouts (reject values above 2147483 seconds), distinguish generation failure from a target that exited 0, clean up temp directories, and pass candidate paths via `ZIPPER_BISECT_PATH`.
- **REQ-257**: Ship declarative ESI protocol contracts (`sec-2026`, `doj-atr`, and `--esi-protocol-file <path>`) defining folder caps, filename regexes, DAT BOM rules, and 7-Zip archive reader targets.
- **REQ-258**: Apply protocol defaults (such as `VolumeSize = 2000` for `sec-2026`) when `--esi-protocol` is used with `--production-set` and reject conflicting explicit CLI flags.
- **REQ-259**: Provide standalone pre-dispatch `--audit-production <dir> [--esi-protocol <id>]` emitting the unified `ProductionSetValidationReport` v2 schema and exiting nonzero on errors. With or without a protocol, report an error naming each Native File that `DATA/loadfile.dat` lists but the Production Set does not contain. Native Files withheld by policy are not missing.
- **REQ-260**: Validate ZIP delivery readability under `sec-2026` with `7z` or `7zz` from standard installation directories or absolute PATH entries. Record `checked` on success, `failed` with `ESI_7ZIP_VERIFY` on reader rejection, or `skipped-tool-unavailable` when no reader is available.
- **REQ-261**: Preserve existing Production Set defaults (`VolumeSize = 5000`) and Validation Report v2 JSON byte-for-byte when `--esi-protocol` is omitted.
- **REQ-267**: Verify DAT family ranges and immediate parents against the containers, retry synthetic passwords offline, and reconcile each exception and the post-retry document count.
- **REQ-268**: The genai suite publishes four deterministic GenAI conformance Case Keys (`genai-copilot-citation-family`, `genai-chatgpt-enterprise-connectors`, `genai-loop-raw-vs-html`, `genai-privilege-spillage-purge-10-cap`) reusing `StructuredEventEmlBuilder`.
- **REQ-269**: Link AI prompts/responses to grounding files via `AI_ITEM_CLASS`, `AI_PROMPT_ID`, `AI_CITED_DOCIDS`, and `AI_APP_NAME` metadata, verifying item classes, citation integrity, and >10-item per-mailbox spillage claims offline via `verify-conformance.py`.

## 30. Raw Collections

### FR-46: Raw Collection file planning

These rules cover planning before rendering. The Raw Collection CLI and writers have separate delivery gates in [#1831](https://github.com/dwojtaszek/zipper/issues/1831).

- **REQ-294**: Accept 1–1,000,000 Loose Files and independently 1–1,000 Custodian Roots, defaulting to one root. The folders shorthand accepts 1–100 and must agree with an explicit custodian count. Report max(0, roots − files) empty roots without increasing the Loose File count.
- **REQ-295**: Without an explicit type selection, reserve zero PSTs until PST support is available, then reserve min(roots, floor((files + 500) / 1000)). Allocate the remainder by largest remainder with weights EML 200, DOCX 200, XLSX 120, PPTX 60, PDF 200, ODT 40, ODS 30, ODP 20 and RSMF 129. Resolve ties in that order. Never select legacy binary Office formats by default.
- **REQ-296**: Accept either one available raw type or a weighted mix using the shared ratio grammar. Reject incompatible selections, unknown and unavailable types, JPG, TIFF, duplicate names and invalid weights. Preserve Standard type validation. Explicit mixes override default PST limits and flag more PSTs than owners.
- **REQ-297**: Count each PST and RSMF Bundle as one Loose File. Calculate physical mailbox messages at 500 per PST and chat events at 50 per RSMF Bundle using checked 64-bit arithmetic. Keep these totals separate from Loose Files and downstream processing results.
- **REQ-298**: Allocate one primary language per Loose File. Canonicalize tags before rejecting duplicate declarations. Combine fixed counts and exact percentages of the total, reject unrounded overflow and merge the default remainder before largest-remainder rounding in input order. Apply the same arithmetic to explicit display zone shares over custodians.
- **REQ-299**: Round the mixed language percentage of eligible Loose Files half up. Require an integer rate from 0 through 100 and at least two allocated primary languages for a positive rate.

### FR-47: Raw Collection date range and custodian gap planning

These rules cover civil-day planning only. Time zone boundaries, evidence capacity and the command line have separate delivery gates in [#1850](https://github.com/dwojtaszek/zipper/issues/1850).

- **REQ-300**: Require the start and end date together as inclusive YYYY-MM-DD values that run forward within 1980-01-01 through 2038-01-18. Accept gaps as OWNER[/SOURCE]:PATTERN with an active 1-based owner or all, and the optional mail, chat or documents source. Reject named intervals outside the period, missing targeted sources and any source left without a day.
- **REQ-301**: For a percentage gap remove floor(days × percent / 100 + 0.5) days, requiring some and not all, as distinct days or one block. Draw once per owner and scope from the Seed so that replay ignores rule order. Reject a source reached by two automatic rules, or by an automatic and a named rule, before drawing.
- **REQ-302**: Union named intervals per owner and source. Treat an owner day as missing only when every source the owner has is missing.

### FR-48: Raw Collection custodian allocation

- **REQ-303**: Give each of the first min(owners, files) custodians one Loose File and split the rest proportionally, Gaussian or exponentially by largest remainder with ties in owner order. Preserve exact totals and leave the remaining Custodian Roots empty.
- **REQ-304**: Assign types by each owner's free slots, independently of the distribution skew. Give at most one PST to an owner while PSTs do not outnumber active owners.

### FR-49: Raw Collection automatic display zones

- **REQ-305**: Choose an owner's zone from the most frequent primary language, ties by ordinal tag, from a non-empty ordered list per supported language. Select among several zones by Seed, library revision and owner. Use the reporting zone for an owner without files. Resolving offsets has a separate delivery gate.

### FR-50: Raw Collection evidence placement

- **REQ-306**: Place matter evidence only into planned slots, in the matter's priority order, holding 500 records per PST and 50 per RSMF Bundle. Report evidence without an eligible slot and never add a file or format.
- **REQ-307**: Give a loose revision or mail copy only to a custodian who took part in it. An attachment carries the named revision, is absent when attachments are off, and a reply names a parent only when that parent is placed.
- **REQ-308**: Derive each routine record from Seed, matter revision and slot alone, independent of worker order, and never name the owner as the colleague.

### FR-51: Raw Collection request, explanation and dispatch

- **REQ-309**: With `--raw-matter`, validate one request before any I/O and reject every option without meaning for native intake, naming the option and reason. Comparison keeps precedence (REQ-179).
- **REQ-310**: Reject raw options without `--raw-matter` in ordinary generation, and in Bisect, benchmark, workload and scenario listing.
- **REQ-311**: `--explain-request` prints the resolved counts, languages, zones, gaps and unavailable estimates and writes nothing.

### FR-52: Raw Collection typed content

- **REQ-312**: Render documents, mail, chat turns and routine filler as typed content, with decimal figures and only generator-owned formulas. A loose copy and an attachment of one revision carry identical content.
- **REQ-313**: Bind authors and times to the revision chain and the assigned pinned zone. A reply quotes the earlier message with its original offset.
- **REQ-314**: Fail with the item and language when a localization is missing.

### FR-53: Raw Collection Office and OpenDocument files

- **REQ-315**: Write editable DOCX, XLSX, PPTX, ODT, ODS and ODP packages with revision content, typed values, generator-owned formulas with cached results, and event-time metadata. Identical content replays byte for byte.
- **REQ-316**: Store text literally, and never end a DOCX body on a table.

### FR-54: Raw Collection loose mail

- **REQ-317**: Write each copy as UTF-8 EML with the sender's numeric offset, every attachment in order with exact bytes, RFC 2047 names and subjects and RFC 2231 file names. An inbound copy starts with a Received trace in the recipient's offset.
- **REQ-318**: Reject control characters in mail headers. Standard EML output stays unchanged.

### FR-55: Raw Collection PDF

- **REQ-319**: Write a searchable PDF with an embedded Noto Sans subset (OFL 1.1), a ToUnicode map, language and event-time metadata with offsets, wrapping and page breaks. Identical content replays byte for byte.
- **REQ-320**: Fail when the font has no glyph for a character.

### FR-56: Raw Collection Legacy Office

- **REQ-321**: Convert rendered content to genuine OLE2 DOC, XLS and PPT with headless LibreOffice, one process per target format for at most 200 files, with a private profile and temporary directory. Keep title, author, formulas and UTC event times, and replay byte for byte on one converter version.
- **REQ-322**: On failure, timeout or cancellation, kill the converter process tree and remove every temporary file.
- **REQ-323**: Legacy types are opt-in only. A request for one without LibreOffice fails before any output and names the type.

### FR-57: Raw Collection PST

- **REQ-324**: Write a Unicode PST with `Inbox` and `Sent Items`, SMTP senders and recipients, UTC submit and delivery times, the sender's offset in the transport headers, Message-ID and attachment bytes. Identical input replays byte for byte.
- **REQ-325**: With threading, write In-Reply-To, References and an MS-OXOMSG conversation index whose child blocks extend the parent's.

### FR-58: Raw Collection RSMF

- **REQ-326**: Write an RSMF 2.0.0 Bundle: an RFC 5322 envelope whose `X-RSMF-*` count and date range match the manifest, with `rsmf.zip`, explicit UTC offsets, threads, edits, reactions, media and `direction` for mobile sources. Seven consecutive slots cover seven vendor-neutral sources.
- **REQ-327**: Fail on a reply before its parent, events out of order or repeated, or an edit that precedes its message or disagrees with its body.

### FR-59: Raw Collection ZIP

- **REQ-328**: Write only Custodian Roots and their Loose Files, with a directory entry for each empty root, DOS times and a `0x5455` extended timestamp from the event time. Reject times outside 1980-01-01 to 2038-01-19T03:14:07Z.
- **REQ-329**: Make each path segment portable and give names that differ only in letter case distinct numbered names. Never escape the root or overwrite an item.
- **REQ-330**: Publish the archive only when complete, never over an existing file. Failure or cancellation leaves no new file.

### FR-60: Raw Collection generation

- **REQ-331**: Generate `raw_<matter>_<seed>.zip` with exactly the requested Loose Files under each Custodian Root, authored evidence in the slots the story plan chose and routine records elsewhere. The same request and Seed replay byte for byte. PST is planned by default (REQ-295).
- **REQ-332**: A request for a language without a localization pack fails before any output.
- **REQ-333**: Mail whose attachment can have no loose copy in the request yields its slot to evidence that stays whole. A loose revision goes to its creator, else to someone it was shared with, whatever the attachment rate. Two custodians with one EML and one XLSX each hold the draft workbook, its sent and received attachments with equal bytes, and the edited workbook.

### FR-61: Raw Collection date ranges and gaps

- **REQ-334**: With a period, every collected record (EML or PST message at send or delivery, chat event, standalone document at modification) falls on a day of the reporting calendar that its custodian source does not miss. Evidence that cannot keep its true time there is omitted and reported, never moved.
- **REQ-335**: Routine records cover the least covered days first. Every day of a targeted source, and of a custodian targeted as a whole, needs a record, else the request fails before output. A custodian with a mail gap has a witness message in another mailbox on a missing day.
- **REQ-336**: `--expected-gap-report` writes the predicted observed and missing days and witnesses before the ZIP, and is removed if the ZIP is not delivered.

### FR-62: Raw Collection languages

- **REQ-337**: Each Loose File has one primary language and the totals match the quotas exactly. Files that share evidence share a language. Linked evidence that no quota can hold is omitted and reported. Facts, ids and times do not change with language.
- **REQ-338**: `--mixed-language-rate` adds a secondary-language passage to exactly the counted number of files, single files first, else the request fails. Copies of one item carry the same passage.
- **REQ-339**: A PDF draws Chinese, Japanese, Korean, Thai and Indic text with glyphs shaped from the authored corpus, carries the logical text, and fails on text that was never shaped.
- **REQ-340**: DOCX and OpenDocument files name Chinese, Japanese and Korean as East Asian languages and Thai and Indic languages as complex-script languages.

### FR-63: Raw Matter library

- **REQ-341**: Offer the corporate discovery, criminal prosecution and drug discovery matters. Mail addresses and headers use the chosen matter's reserved domain.
- **REQ-342**: The expected gap report is staged and published without replacing a file, before the ZIP. If the ZIP is not delivered, remove the report only when its content is still this run's.
- **REQ-343**: In delivered mail, whoever replies holds the earlier message they answer, states the approved figures, and later workbooks carry them.
- **REQ-344**: Each chat source shows its own behaviour on routine events: edits, threads, reactions, media, file shares or membership. Assistant sources hold prompt and response turns with a distinct assistant participant, and never hold colleague discussion.
- **REQ-345**: `--mime-realism` shapes raw mail with multipart/alternative and quoted-printable text. Non-RFC and nested mail are rejected.

### FR-64: Raw Collection presentations

- **REQ-346**: A PPTX or ODP with figures has a narrative slide and a figures slide. The last slide carries the narrative as speaker notes.

### FR-65: Raw Collection chat headers

- **REQ-347**: An RSMF envelope names its participants, attachment count and event collection, and they match the manifest.

### FR-66: Raw Collection typed values and language marks

- **REQ-348**: Spreadsheet money and dates are typed cells with a currency or date format, and figures on a slide are a table.
- **REQ-349**: In a mixed-language document, the secondary paragraph carries its own language mark in DOCX, ODT, ODS, PPTX, ODP and PDF.

### FR-67: Raw Collection filler enclosures

- **REQ-350**: Routine filler mail honors the attachment rate, decided once per message.
- **REQ-351**: In a large Raw Collection, no single routine mail or document text exceeds 5% of that File Type.
- **REQ-352**: A Raw Collection is built on all processors, and its members, order and bytes do not depend on their number.

### FR-68: Raw Collection invoice reconciliation

- **REQ-353**: When the criminal matter forwards the revised register as an attachment, each copy shall include the fictional invoice and six delivery tickets as separate enclosures. These source records shall not increase the Loose File count or appear when attachments are suppressed.
