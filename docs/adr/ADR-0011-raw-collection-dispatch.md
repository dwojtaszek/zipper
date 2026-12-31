# ADR-0011 — Raw Collection dispatch

## Status

Accepted in [#1848, approved architecture direction](https://github.com/dwojtaszek/zipper/issues/1848). This records the integration boundary ahead of implementation. Writer selection and release readiness remain open.

## Context

Raw intake requires a ZIP of custodian folders. Processing must discover the relationships in the native files. Standard generation couples archive output to Load File and Audit File publication through `ZipArchiveSink`. Bypassing publication inside Standard Mode would mix two delivery contracts and expose ordinary generation to raw-only state.

## Decision

Follow [ADR-0010](ADR-0010-overlay-sequence-dispatch.md) for standalone dispatch. Keep the three sealed implementations of `IGenerationMode`. After the existing standalone commands and comparison handling, dispatch to `RawCollectionCliWorkflow` before `Cli.Pipeline.Build`. Keep the sealed `RawCollectionModule` outside the strict module list to preserve comparison precedence (REQ-179). Reject incompatible requests before writing.

Use a sealed `RawCollectionRequest` under `Zipper.RawCollections`. Keep this namespace independent of `FileGenerationRequest` and `Zipper.LoadFiles`. Reuse `FastZipWriter`, `OrderingWindow`, `FileTypePlan`, ratio syntax and `EmailSerializer` where applicable. Raw type validation and publication belong to the standalone workflow.

## Consequences

- Standard Mode, Loadfile-Only Mode and Production Set publication remain unchanged.
- Enforce isolation with architecture tests. When #1835 adds the fifteenth CLI module, update the architecture diagram, module count and drift tests together.
- Keep Tier 1 offline and managed. Genuine DOC, XLS and PPT require the opt-in Tier 2 converter and stay outside the default mix and million-file benchmark.
