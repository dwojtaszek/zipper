# Raw Collections implementation handoff

Every implementing agent must read this file before edits. Work only in `.worktrees/raw-collection-principle` on `docs/raw-collection-principle`. Run commands from that worktree root. Use one writer at a time. Check `git status -sb` and `git log -5 --oneline` before resuming. Keep unrelated work intact. Record the proof, limitations and next action here with each small local commit. Do not rely on files in /tmp for continuity.

## Scope

[Parent #1831](https://github.com/dwojtaszek/zipper/issues/1831) defines M0–M4. Read the live owning issue with `gh issue view NUMBER --json body`. Start with #1848, #1832 and #1843. Keep feasibility code separate from production until M0 passes. Respect #1857 independent scoring and #1858 dependency gates. #1847 is optional. No CLI, Load File, Audit File or Production Set changes yet.

## Checkpoints

- Base 0179a958. The existing architecture principle is a proposal pending approval. The separate dispatch decision has explicit approval in #1848. Prior research results are in the tickets. Reproduce them before treating them as passing release evidence.
- 11d0ffdf established the handoff. DocsDriftTests passed 23/23. ADR-0011 now records the approved #1848 boundary. Keep the module count unchanged until #1835 lands.
- 901022b4 recorded ADR-0011. DocsDriftTests 23/23 passed again.
- #1848 PST spike in [tests/raw-pst](tests/raw-pst/README.md). Locked restore and NuGet vulnerability check clean. Cross-published linux-x64, win-x64 and osx-arm64. On Linux, libpff 20261030 verified A/B, both negative controls and repeat bytes. Empty-map readback still fails. No desktop or native Windows/macOS result.
- d3bff256 saved the paired probe. Pre-commit ran 5,349 passing tests, 21 skipped. The extended Linux probe also recovered the entire four-message thread among 496 routine messages in each store. Both stores measured 779,264 bytes with a single small attachment and replayed byte-for-byte. This is a sizing control only.
- 62f59f1e saved the 500-message controls. The 50-event Python sizing control with 25 replies and a small CSV measured 8,573 manifest, 8,850 stored ZIP and 12,832 MIME bytes on Linux Python 3.14. Run `python3 -m unittest discover -s tests/conformance -p "test_*rsmf*.py"` (16 passed). Includes 49, 51 and wrong-header negatives. No schema or production writer claim.
- cc1926d3 saved the sizing test. All 49 conformance tests passed after installing pinned Ajv with npm ci in tests/archive-tests.
- [Calendar probe](tests/raw-calendar/README.md): locked NodaTime 3.3.9, no known vulnerabilities, all three RIDs cross-published. Linux passed 14 vectors and gap checks, equivalent titles extracted separately. Invariant .NET NFC is a no-op. Use validated author-time NFC and check assembled boundaries.
- 8ec0bed5 saved the calendar probe. [Legacy probe](tests/raw-office/README.md) passed for two concurrent Linux jobs on LibreOffice 26.8.3.1 with independent olefile readback. A dirty document lost the intended last-save time. Clearing the modified flag before export fixed all three fixtures. External client and fault checks remain open.
- 03d6ad34 saved the Office probe. [PDF probe](tests/raw-pdf/README.md) passed four Linux shaping comparisons with retained glyph IDs. Locked restore and vulnerability check passed. All three RIDs cross-published. PdfPig default output fails glyph counts and byte replay.
- 0841dc04 saved the reference and negative control. The positioned Type 0 fixture passed exact Poppler and MuPDF extraction, HarfBuzz position comparison, nonblank render, offset and byte replay on Linux. Only four reviewed spans with explicit cluster mappings.
- 9b52db8c saved positioned PDF replay. FR-46 and REQ-294 through REQ-297 cover the internal RawFilePlan only. Shared ratio parsing retains Standard validation. ADR-0011 isolation test added. 132 focused tests passed and strict traceability resolved 302 entries (8 exemptions). No CLI dispatch yet.
- Next checkpoint: #1843 selection proof. Remaining M0 work includes native checks, reminder semantics, other writer evaluation, legacy conversion, PDF shaping and fonts, NFC, timezone vectors, parser separation, #1832 contract and #1843 harness. Consult #1848 for complete acceptance. Do not mark the gate passed.
- [Option inventory](docs/raw-collections/contract.md) covers the registered modules. The first hook caught a missing class-level FsCheck configuration. Keep PropertyTestConventionsTests in focused filters. The inventory test now lives in the isolated CliModuleSetTests collection. The 41 focused tests, including isolation and FsCheck conventions, passed. Matrix coverage checks documentation, not dispatch.
