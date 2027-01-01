# Zipper Architecture

> **For AI agents:** this file is auto-discovered via [AGENTS.md](../AGENTS.md). The diagrams below are the **source of truth** for Zipper's structure — see [Architecture Invariants](#architecture-invariants-human-approval-required) before making structural changes.

## Architecture Invariants (human approval required)

The diagrams in this file are a **contract**, not just documentation:

- **The load-file pipeline is `composer → serializer → emitter`.** Column decisions live in a **Composer**, line rendering in a **Serializer** (pure — no I/O), and all I/O + chaos in the **Emitter**. Do not reintroduce a "fat writer" that owns more than one of these responsibilities.
- **EDRM-XML is the only carve-out.** It keeps its own `ILoadFileWriter` because it is a hierarchical document tree, not a flat record. Do not force other formats out of the seam, and do not fold XML into it.
- **`ILoadFileWriter` is the format-selection seam** the factory returns; per-format **Chaos Engine** anomalies run in the emitter. The `cross-format-desync` and `broken-families` scenarios are a coordinated exception: DAT and OPT are rendered to line buffers, passed through `CrossFormatAnomalyApplier`, then written through `LoadFileEmitter`. EDRM-XML applies its own document-scoped anomalies inside the carve-out writer. Single-format Load File chaos remains scoped to Loadfile-Only Mode; coordinated cross-format chaos also supports Production Set mode (REQ-094, REQ-234). Email MIME anomalies (REQ-237) mutate generated `.eml` bytes instead of Load File lines: `ChaosEngine.ApplyEmailChaos` runs in the producers before the archive consumer writes each Email, and the Audit Files receive the anomalies through `LoadFileOrchestrator`. The Load File seam is unchanged by them. TIFF header and IFD anomalies (REQ-241) follow the same path: `ChaosEngine.ApplyTiffChaos` mutates generated `.tiff` bytes in the producers, and the Audit Files receive them through `LoadFileOrchestrator`.

**Any deviation from these invariants — or any change that makes a diagram inaccurate — requires explicit human approval, plus a same-PR update to the affected diagram.** AI agents: stop and ask the maintainer (e.g. via the AskUserQuestion tool) before merging such a change. See the **Architecture** checklist in the PR template. Decision rationale is recorded in [ADR-0006](adr/ADR-0006-three-mode-pipeline.md) and [ADR-0007](adr/ADR-0007-loadfile-composition-seam.md). See also [ADR-0004](adr/ADR-0004-unified-column-generation.md) (unified column value generation via `IColumnValueGenerator`) and [ADR-0005](adr/ADR-0005-email-aggregate.md) (Email value object + `EmailFactory` as sole constructor).

## Three Generation Modes

`Program.cs` uses `SelectMode(request)` → `IGenerationMode` → `GenerationRunner.RunAsync()` to dispatch to one of three strategies:

| Mode | Trigger | Adapter | Generator |
|------|---------|---------|-----------|
| **Standard** | default | `StandardMode` | `ParallelFileGenerator.GenerateFilesAsync()` → Archive (.zip) + Load File |
| **Loadfile-Only** | `--loadfile-only` | `LoadFileOnlyMode` | `LoadFileOnlyGenerator.GenerateAsync()` → Load File + `_properties.json` audit (+ `_chaos_expectations.json` when Anomalies are injected) |
| **Production Set** | `--production-set` | `ProductionSetMode` | `ProductionSetGenerator.GenerateAsync()` → Directory tree (DATA/IMAGES/NATIVES/TEXT; REDACTED/ when redacted; ORIGINALS/ in `originals` mode) + Load Files + Production Manifest + Validation Report |

## Standard Pipeline

`ParallelFileGenerator` uses `System.Threading.Channels` for a producer-consumer pipeline:

1. **Work channel**: Produces `FileWorkItem` objects using the configured distribution algorithm. In Source-Driven Generation (`--input-csv` / `--directory-template`), the work items instead come one-to-one from the Source Records, carrying the source-relative path, File Type, and identity overrides. Bounded channel provides backpressure.
2. **Generation**: N concurrent producers generate file data and write to result channel. File payload generation is gated by an in-flight ordering window (`maxInFlight`, default `Math.Max(concurrency * 2, 2)`) to bound retained memory when earlier items are delayed. All file types run in parallel. In a File Type Mix run (`--types`), each `FileWorkItem` carries its own File Type from the `FileTypePlan` and producers route to the matching per-type generator; single-type runs resolve to one generator as before.
3. **Archive writing**: Single consumer (`ZipArchiveSink`, implementing `IArchiveSink`) writes ZIP entries in order through `FastZipWriter`, draining out-of-order items into a buffer without blocking channel reads (avoiding deadlocks) and releasing ordering-window permits via `onItemCommitted` as items are written and disposed. Load File emission is delegated to `LoadFileOrchestrator`, which drives the composer → serializer → emitter seam (selected via `ILoadFileWriter`; see [Load File Composition Seam](#load-file-composition-seam)).
4. **Deadlock & Fault protection**: `Task.WhenAny` races consumer with producers; linked cancellation tokens and channel error completion ensure prompt producer unblocking, buffer disposal, and temp file cleanup on consumer faults or pipeline cancellation.

## Source Record Intake

Source-Driven Generation has exactly one semantic seam: `SourceRecordIntake` (in `src/SourceInput/`). The two adapters — `SourceCsvReader` and `DirectoryTemplateReader` — are thin I/O shells that parse/walk their input and feed raw rows into the intake, which owns all Source Record invariants: path normalization and sanitization (`SourcePathSanitizer`), File Type validation, identity rules (character validity + uniqueness), Source Metadata column mapping, and count rules (cap REQ-207, empty input). The CSV adapter keeps its own raw-row parse bound (it materializes rows before the intake validates them); the intake re-enforces the same cap on accepted records, so both parse-time memory and validated record count are bounded. Adapters hand already-validated, normalized `SourceRecord`s to `Pipeline.Build`/`SourceInputModule`, which only assemble the request and apply cross-config gates (Bates/Production Set interactions). A new Source Record invariant needs exactly one edit.

## Raw Collection

[ADR-0011](adr/ADR-0011-raw-collection-dispatch.md) records the approved standalone dispatch boundary. `RawFilePlan` uses `FileTypePlan` for exact allocation without creating a generation request or opening an output. The [request contract](raw-collections/contract.md) maps registered options and planned checks.

*Proposed evidence principle, pending maintainer approval.*

Raw Collections must preserve the evidence relationships and processing boundaries of unprocessed source material. Information that an eDiscovery processor is expected to discover must remain discoverable from the delivered evidence. Independent verification data must remain outside the collection.

## Chaos Engine and Cross-Format Anomalies

`ChaosEngine` uses Floyd's algorithm for O(k) exact random sampling of lines to corrupt. Per-format anomaly catalogs live in `ChaosAnomalyTypes.cs` (DAT, OPT, CSV, Concordance, EDRM-XML), and single-format anomalies run in Loadfile-Only Mode through `LoadFileEmitter`. EDRM-XML applies document-scoped anomalies inside the `XmlLoadFileWriter` carve-out. Email anomalies (`ChaosAnomalyTypes.Email`) sample the `.eml` work items with the same sampler, and `EmailAnomalyApplier` applies one deterministic anomaly to each sampled Email. Each mutation depends only on the run seed and the work item index, so concurrent producers produce the same output and audit. TIFF anomalies (`ChaosAnomalyTypes.Tiff`) follow the same pattern: `TiffAnomalyApplier` applies one deterministic header or IFD anomaly to the first IFD of each sampled TIFF. `TiffPreflightValidator` (in `src/Validation/`) checks TIFF bytes for each type; generation does not run it.

The `cross-format-desync` and `broken-families` scenarios coordinate DAT and OPT in Loadfile-Only Mode or Production Set mode. `CrossFormatLoadFileRenderer` composes and serializes both formats directly into line buffers, `CrossFormatAnomalyApplier` mutates the coordinated view, and `LoadFileEmitter` writes the final lines. This path buffers both rendered Load Files; ordinary generation and single-format chaos retain their streaming behavior. Each Audit File records the peer Load File and line.

## Three-Mode Pipeline

```mermaid
graph TD
    CLI["CLI (Program.cs)"]
    CLI --> SelectMode["SelectMode(request)"]
    SelectMode -->|"default"| StandardMode["StandardMode"]
    SelectMode -->|"--loadfile-only"| LoadFileOnlyMode["LoadFileOnlyMode"]
    SelectMode -->|"--production-set"| ProductionSetMode["ProductionSetMode"]

    StandardMode --> PFG["ParallelFileGenerator"]
    PFG -->|"Work Channel"| Producers["N Concurrent Producers<br/>(email and TIFF chaos on sampled .eml and .tiff)"]
    Producers -->|"Result Channel"| ZAS["ZipArchiveSink (Consumer)"]
    ZAS --> FZW["FastZipWriter<br/>(managed CRC-32 + Deflate)"]
    FZW --> ZIP["ZIP Archive"]
    ZAS --> LFO["LoadFileOrchestrator<br/>(format dispatch)"]
    LFO --> LF1["Load Files + Audit Files"]

    LoadFileOnlyMode --> LOG["LoadFileOnlyGenerator"]
    LOG -->|"optional"| Chaos["ChaosEngine (Floyd's algorithm)"]
    LFO --> LF2["Load Files + Audit Files<br/>(+ _chaos_expectations.json when Anomalies are injected)"]
    LOG -->|"ordinary or coordinated DAT/OPT"| LFO

    ProductionSetMode --> PSG["ProductionSetGenerator (thin facade)"]
    PSG --> PSO["ProductionSetOrchestrator<br/>(cross-format or email/TIFF chaos)"]
    PSO --> PSP["ProductionSetPlanner (no I/O)"]
    PSP --> Tree["Directory Tree (NATIVES/IMAGES/DATA/TEXT; REDACTED when redacted; ORIGINALS in source-path-mode originals)"]
    PSO --> LFO
    LFO --> LF3["Load Files + Audit Files"]
    PSO --> Manifest["Production Manifest + _validation_report.json"]
```

## Component Map

```mermaid
graph LR
    subgraph CLI Layer
        Program["Program.cs<br/>(CliModuleSet.Parse + short-circuits + SelectMode dispatch)"]
        Pipeline["Pipeline.Build<br/>(CrossCuttingRules + TryBuild chain + request assembly)"]
        Modules["Domain Modules<br/>Hash / Delimiter / Tiff / Chaos / Bates / Metadata / LoadFile / Production / SourceInput / Output / Comparison / ArchiveTest / OverlaySequence / ShapeCapture / RawCollection<br/>(incl. column profile)"]
        CrossCutting["CrossCuttingRules<br/>(required-flag gates + cross-domain checks)"]
        Program --> Pipeline
        Program --> Modules
        Pipeline --> Modules
        Modules --> Pipeline
        Pipeline --> CrossCutting
    end

    subgraph Config
        FGR["FileGenerationRequest"]
        FGR --> SourceRecords["SourceRecords"]
        FGR --> Output["OutputConfig"]
        FGR --> Metadata["MetadataConfig"]
        FGR --> LoadFile["LoadFileConfig"]
        FGR --> Delimiters["DelimiterConfig"]
        FGR --> Bates["BatesNumberConfig"]
        FGR --> Tiff["TiffConfig"]
        FGR --> Chaos["ChaosConfig"]
        FGR --> Production["ProductionConfig"]
        FGR --> Hash["HashConfig"]
        FGR --> LoadfileOnly["LoadfileOnly flag"]
    end

    subgraph Mode Adapters
        StdMode["StandardMode"]
        LFMode["LoadFileOnlyMode"]
        PSMode["ProductionSetMode"]
        PSG["ProductionSetGenerator (thin facade)"]
        PSO["ProductionSetOrchestrator"]
        PSMode --> PSG --> PSO
    end

    subgraph File Generators
        EML["EmlFileGenerator"]
        TIFF["TiffFileGenerator"]
        Office["OfficeFileGenerator"]
        Placeholder["PlaceholderFileGenerator"]
        RT["RoundTripIdentity<br/>(payload + in-repo QR)"]
        EML --> RT
        PSO --> RT
        TIFF --> RT
    end

    subgraph Load File Seam
        LFO["LoadFileOrchestrator<br/>(format dispatch)"]
        Factory["LoadFileWriterFactory"]
        Composer["Composer<br/>(Dat/Opt/Csv/Concordance)"]
        Serializer["Serializer<br/>(Dat/Opt/Csv/Concordance)"]
        Emitter["LoadFileEmitter<br/>(preamble/EOL/chaos)"]
        XMLW["XmlLoadFileWriter<br/>(carve-out; XML chaos)"]
        LFO --> Factory
        Factory --> Composer --> Serializer --> Emitter
        Factory --> XMLW
    end

    subgraph Profiles
        Loader["ColumnProfileLoader"]
        DataGen["DataGenerator"]
        BuiltIns["BuiltInProfiles"]
    end

    subgraph Validation
        VO["ValidationOrchestrator<br/>(shared post-generation tail)"]
        PGV["PostGenerationValidator<br/>(Load Files, Line Endings)"]
        Runner["ValidatorRunner"]
        PSPV["ProductionSetPostValidator<br/>(+ ProductionSetDatOptReconciliationValidator)"]
        CEV["ChaosExpectationValidator<br/>(_chaos_expectations.json)"]
        SuppV["SupplementalValidator<br/>(pre-output, supplemental mode)"]
        TPV["TiffPreflightValidator<br/>(standalone; not run by generation)"]
        CEX["CheckExportCliWorkflow<br/>(--check-export)"]
        AKSCW["AnswerKeyScorerCliWorkflow<br/>(--score-answer-key)"]
        VO --> PGV
        VO -->|"Chaos runs"| CEV
        PGV --> Runner
        PGV -->|"once per set"| PSPV
        PSO -->|"each set, before report and ZIP"| VO
    end

    subgraph Manifest Comparison
        PMC["ProductionManifestComparer<br/>(--compare-production-manifests)"]
    end

    subgraph Archive Test Dispatch
        ATCW["ArchiveTestCliWorkflow<br/>(--archive-test-suite / --archive-test-cases)"]
        ATCW --> ATG["ArchiveTestSuiteGenerator"]
        ATG --> ATF["Archive Test Fixtures + Expectation Files"]
    end

    subgraph Overlay Sequence Dispatch
        OSCW["OverlaySequenceCliWorkflow<br/>(--overlay-sequence)"]
        OSCW --> OSP["OverlaySequencePublisher"]
        OSP --> OSC["OverlaySequenceComposer"]
        OSP --> OSJ["OverlaySequenceJson"]
    end

    subgraph Shape Capture Dispatch
        SCCW["ShapeCaptureCliWorkflow<br/>(--capture-shape / --regenerate-from-shape)"]
        SCCW --> SCR["DeliveryShapeReader"]
        SCR --> SF["Shape File (no values)"]
        SCCW --> SRG["ShapeRegenerator"]
        SRG --> SYN["Synthetic delivery"]
    end

    Program --> Pipeline --> FGR
    Program -->|"--conformance-suite (ADR-0009)"| CFC["ConformanceCliWorkflow: artifact directories + Expectation Files"]
    Program -->|"--compare-production-manifests"| PMC
    Program -->|"--archive-test-suite"| ATCW
    Program -->|"--check-export"| CEX
    Program -->|"--score-answer-key"| AKSCW
    Program -->|"--overlay-sequence (ADR-0010)"| OSCW
    Program -->|"--capture-shape / --regenerate-from-shape"| SCCW
    Program -->|"SelectMode(request)"| StdMode
    Program -->|"SelectMode(request)"| LFMode
    Program -->|"SelectMode(request)"| PSMode
    StdMode --> VO
    LFMode --> VO
    PSO --> SuppV
    FGR --> File Generators
    FGR --> Load File Seam
    Profiles --> DataGen
```

*Phase 1–4 of #750 complete: all fifteen parse/validate/build domains moved into `CliModule`s (Hash/Delimiter/Tiff/Chaos/Bates/Metadata/LoadFile/Production/SourceInput/Output/Comparison/ArchiveTest/OverlaySequence/ShapeCapture/RawCollection). RawCollection is a short-circuit after comparison and is not in the `TryBuild` chain. OverlaySequence and ShapeCapture are closed-flag short-circuits like ArchiveTest and are not in the `TryBuild` chain.* `Program` owns `CliModuleSet.Parse` (token reader + module dispatcher) and the comparison short-circuit; `CrossCuttingRules.Validate` then runs the generation-path cross-domain checks on the parsed module fields, before any `TryBuild`. `Pipeline.Build` runs the **ten**-module `TryBuild` chain in order Production → Bates → SourceInput → Output → Metadata → LoadFile → Delimiter → Tiff → Chaos → Hash (Comparison is not in that chain), then applies the image-type load-file override (`ApplyImageTypeLoadFileOverride`) and constructs `FileGenerationRequest`. When `ComparisonModule.TryBuild` yields a validated `ComparisonRequest` (REQ-179), `Program` short-circuits to the Production Manifest comparer and never calls `Pipeline.Build`. `CliParser`/`CliValidator`/`ParsedArguments`/`RequestBuilder` and the three mode validators are deleted.*

*Archive Test dispatch (#844, per ADR-0008): `ArchiveTestModule` parses `--archive-test-suite` / `--archive-test-cases`; when requested, `Program` short-circuits to `ArchiveTestCliWorkflow` before the comparison check and before `Pipeline.Build`. The workflow enforces a closed flag set (no generation flags, `--benchmark`, or `--chaos-list` may be combined with it), resolves the suite and Case Key selection, and drives `ArchiveTestSuiteGenerator` to publish Archive Test Fixture + Expectation File pairs. It is not a generation mode and never constructs a `FileGenerationRequest`.*

*Overlay Sequence dispatch (REQ-289, ADR-0010): `OverlaySequenceModule` parses `--overlay-sequence`; when requested, `Program` short-circuits to `OverlaySequenceCliWorkflow` after Archive Test and before the comparison check and `Pipeline.Build`. The workflow enforces a closed flag set (`--overlay-sequence`, `--seed`, `--output-path`), publishes Concordance DAT Load Files through `DatSerializer` and `LoadFileEmitter`, and writes `expected-end-states.json`. It is not a generation mode, does not extend `FileGenerationRequest`, and does not change the composer → serializer → emitter seam.*

*Shape Capture dispatch (REQ-287/REQ-288): `ShapeCaptureModule` parses `--capture-shape` / `--shape-output` / `--regenerate-from-shape` / `--shape-reviewed`; when requested, `Program` short-circuits to `ShapeCaptureCliWorkflow` after Overlay Sequence, before comparison and before `Pipeline.Build`. Capture reads a failing delivery and writes a Shape File (columns, encodings, delimiters, lengths, counts, error classes — never values) and prints a Shape Review reminder. Regeneration writes a synthetic delivery from a reviewed Shape File as a pure function of Seed and record number. It is not a generation mode, is not a fourth `IGenerationMode`, and never constructs a `FileGenerationRequest`. Default generation is unchanged when these flags are off.*

*Raw Collection dispatch (ADR-0011): `RawCollectionModule` holds the raw-only flags and is not in the strict module list, so comparison keeps precedence (REQ-179). With `--raw-matter`, `Program` dispatches to `RawCollectionCliWorkflow` after comparison and before `Pipeline.Build`, which rejects raw arguments. `RawCollectionRequest` is the one validated input of explanation and generation. `RawAssembler` turns the story plan and the native writers into Loose Files, and `RawZipPackager` stages and publishes the ZIP.*

## Post-Generation Validation

Standard and Loadfile-Only mode adapters delegate to `ValidationOrchestrator.RunAfterGeneration(ValidationContext)` after generation. Production Set generation invokes the same tail for each Rolling Production Set before ZIP creation:

- **Standard / Loadfile-Only**: The adapters build a mode-specific `ValidationContext` and pass it to `ValidationOrchestrator`, which runs `PostGenerationValidator` over emitted Load Files (plus `ChaosExpectationValidator` when Chaos is active; `StandardMode` extracts archived Load Files and sidecars when `--include-load-file` and `--chaos-mode` are combined) and throws on validation errors.
- **Production Set**: `ProductionSetOrchestrator` invokes `ValidationOrchestrator` once per set. Its `PostGenerationValidator` runs `ProductionSetPostValidator.Validate` once and checks Line Endings. The orchestrator writes the resulting report after validation, marking it failed when any validation step fails. Cross-format chaos exempts structural DAT/OPT findings while preserving `PathExistence` (except audited injected OPT image paths), `MetadataAzureConstraint`, `ManifestSyntax`, and `InvalidValue`; Native File chaos keeps normal validation. Both run `ChaosExpectationValidator`.
- **Supplemental**: `SupplementalValidator.ValidateAsync` runs during supplemental Production Set generation (before output is written) to validate Bates Number ranges against prior Production Manifests.
- **Manifest Comparison**: `--compare-production-manifests` short-circuits normal generation in `Program.cs` and dispatches directly to `ProductionManifestComparer.CompareAndReportAsync`, which writes the comparison JSON report. This path bypasses `ValidationOrchestrator` and `PostGenerationValidator` entirely.

## Archive Compression & Wire Methods

Standard Archive generation (`ZipArchiveSink`) writes entries through `FastZipWriter`, a managed ZIP writer that computes CRC-32 with slicing-by-4 tables, serializes local headers and the central directory itself, and compresses payloads with `DeflateStream` or SharpZipLib’s `BZip2OutputStream` (unique payloads are pre-compressed on producer threads; static placeholder payloads are compressed once and cached). `--compression store` maps to `CompressionLevel.NoCompression` (method 0) and `--compression deflate` to `CompressionLevel.Fastest` (method 8; `CompressionLevel.Optimal` is retained when `--target-zip-size` is set and in `ResolveCompressionLevel` for `ProductionFileMaterializer`). Standard and Production Set Archives use `FastZipWriter` for `--compression bzip2` (method 12, extraction version 4.6). Production Set files stream directly from disk.

In contrast, Archive Test Fixture generation (`src/ArchiveTests/`, ADR-0008) is decoupled from the runtime sink and uses `System.IO.Compression.ZipArchive` for ordinary stored/deflate recipes alongside `ICSharpCode.SharpZipLib.BZip2` and hand-built ZIP header serialization/mutation within `ArchiveFixtureBuilder` and `ArchiveFixtureMutator` to construct frozen test vectors with exact wire method codes (`store`, `deflate`, `deflate64`, `bzip2`), explicit local/central directory method numbers, and bit-level header mutations. This preserves the simplicity and streaming invariants of `ZipArchiveSink` while allowing full test fixture coverage for foreign codecs.

## Semantic Architecture Seam Lint

An advisory Jev architecture seam lint (`tools/typesafe-audit/checks/architecture/run_check.py`, standalone local/corpus tool) semantically guards the [Architecture Invariants](#architecture-invariants-human-approval-required) on diffs touching `src/LoadFiles/**`, `src/ProductionSet*.cs`, `src/Validation/**`, `src/Cli/Modules/**`, or `docs/architecture.md`. It evaluates diffs for `seam_bypass` (verifying all delimited formats remain within `composer → serializer → emitter` with format dispatch in `LoadFileOrchestrator`, production sets route through `ProductionSetOrchestrator`, validation remains decoupled in `ValidationOrchestrator`, and CLI modules adhere to `CliModule`) and `diagram_stale` (verifying architecture diagrams remain accurate after changes). Findings are advisory and surface for human review.

## Load File Composition Seam

The four delimited formats (DAT, OPT, CSV, Concordance) are produced by three deep modules; EDRM-XML is the carve-out. `LoadFileOrchestrator` owns format dispatch for Standard, Production Set, and Loadfile-Only output — for each requested format it creates the writer, opens the output stream (ZIP entry or disk file), writes, and emits the Audit File. `ZipArchiveSink` (Standard mode) and `ProductionSetOrchestrator` (Production Set mode) delegate to it. Loadfile-Only Mode supplies each format’s request, record shape, and target paths. For coordinated DAT/OPT scenarios, the orchestrator uses `CrossFormatLoadFileRenderer` and passes final rendered lines to `LoadFileEmitter` for output. `LoadFileAuditWriter` owns Audit File and optional Chaos Expectation Sidecar emission through caller-supplied stream targets. See the [Architecture Invariants](#architecture-invariants-human-approval-required) — the composer/serializer/emitter shape must not be collapsed back into fat writers without human approval.

- **Composer** (`ILoadFileComposer`) — column authority: header columns + lazy `LoadFileRecord`s with raw values held as parallel arrays aligned by index (handles modes + column profiles internally).
- **Serializer** (`ILoadFileSerializer`) — render authority: record/header → one escaped line. Pure (no stream, EOL, or chaos).
- **Emitter** (`LoadFileEmitter`) — I/O + per-format chaos authority: encoding preamble (BOM), end-of-line, batching, and the single-format Chaos Engine pipeline. Ordinary paths stream lazily (O(1) auxiliary memory); coordinated DAT/OPT scenarios buffer the rendered lines, mutate them together, then emit them through the Emitter.
- **Roslyn analyzer `ZIP001` (`LoadFileSeamInvariantAnalyzer`)** — enforces this seam (severity pinned in `.editorconfig`) by flagging `Write`/`WriteLine`/`WriteAsync`/`WriteLineAsync` and `System.IO.File` static write/append/create helpers (`WriteAll*`, `AppendAll*`, `Create`, `CreateText`, `OpenWrite`, `AppendText`) inside a class, record, or struct whose name contains `Composer` or `Serializer`. Emitter types are the I/O authority and are not flagged. The exact names `EmailSerializer` and `FileDataSerializer` are excluded (not load-file types).
- **NetArchTest suite (`src/Zipper.Tests/ArchitectureTests.cs`)** — enforces the documented boundaries in `dotnet test` (`./dev.sh test --filter "FullyQualifiedName~ArchitectureTests"`): Load File composer/serializer purity and `XmlLoadFileWriter`-only carve-out, exact three sealed `IGenerationMode`s, `Zipper.ArchiveTests` isolation, `Zipper.OverlaySequences` isolation (Load Files allowed), `Zipper.ShapeCapture` isolation, CLI/Config/Utils/domain layer boundaries, and generator/module sealing.

```mermaid
graph TD
    Req["FileGenerationRequest + processedFiles"]
    Req --> LFO["LoadFileOrchestrator<br/>(format dispatch; stream target via caller)"]
    LFO --> CFR["CrossFormatLoadFileRenderer<br/>(paired DAT + OPT render)"]
    LFO --> Factory["LoadFileWriterFactory.CreateWriter(format, mode)"]
    Factory -->|"DAT / OPT / CSV / Concordance"| CW["Composing Writer<br/>(thin ILoadFileWriter)"]
    Factory -->|"EDRM-XML"| XML["XmlLoadFileWriter<br/>(carve-out: hierarchical tree)"]

    CFR --> Comp
    CW --> Comp["Composer — column authority<br/>header columns + lazy raw records"]
    Comp --> Rec["LoadFileRecord<br/>(columns + raw values,<br/>parallel arrays aligned by index)"]
    Rec --> Ser["Serializer — render authority<br/>record/header → one escaped line (pure)"]
    Ser --> Emit["LoadFileEmitter — I/O + chaos authority<br/>preamble (BOM), EOL, batching"]

    Emit -->|"no chaos"| Stream["stream lines<br/>(buffered StreamWriter)"]
    Emit -->|"single-format chaos<br/>(Loadfile-Only)"| ChaosP["stream line → intercept<br/>+ inter-line anomaly bytes"]
    CFR -->|"collects serialized DAT/OPT lines"| LineBuffers["rendered DAT + OPT<br/>line buffers"]
    LineBuffers --> CrossApplier["CrossFormatAnomalyApplier"]
    CrossApplier --> ReEmit["LoadFileEmitter.EmitRenderedLinesAsync"]

    Stream --> Out["Load File (on disk / in ZIP)"]
    ChaosP --> Out
    ReEmit --> Out
    XML --> Out
```
