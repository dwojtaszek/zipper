# ADR-0010: Overlay Sequence CLI Short-Circuit

## Status: Accepted

Overlay and Append sequence generation (REQ-289) and the independent SQLite oracle (REQ-290) are a standalone Program short-circuit, not a fourth generation mode.

## Context

Relativity Desktop Client import modes (Append Only, Overlay Only, Append/Overlay) need a first Load File plus later corrections with a stated expected end state per document and field. That output is a folder of Concordance DAT files and `expected-end-states.json`, not an Archive, Production Set, or generation-mode Load File dataset. Adding a fourth `IGenerationMode` or extending `FileGenerationRequest` would force every existing mode to carry Overlay Sequence state.

## Decision

Expose `--overlay-sequence` as a dedicated Program short-circuit, dispatched after Archive Test and before comparison and `Pipeline.Build`, analogous to ADR-0008.

- It is **not** a fourth `IGenerationMode`; `StandardMode`, `LoadFileOnlyMode`, and `ProductionSetMode` are untouched.
- `FileGenerationRequest` is not extended; the Overlay Sequence workflow carries its own typed request under `src/OverlaySequences/`.
- Concordance DAT files are written through the existing load-file seam (`OverlaySequenceComposer` → `DatSerializer` → `LoadFileEmitter`). The seam is not changed.
- `--seed` is required. `--bates-prefix` and `--answer-key` are rejected (closed flag set). Bates Numbers in the sequence use prefix `SEQ` and are overlayable metadata; Control Number is the Overlay Identifier.
- The independent oracle lives in `tests/verify_overlay_oracle.py` (Python `sqlite3` only).

## Consequences

- `Pipeline.Build` never runs for Overlay Sequence invocations.
- Default generation without `--overlay-sequence` stays byte-identical.
- Adding a future non-generation workflow should follow the same short-circuit shape rather than growing the mode enum.
