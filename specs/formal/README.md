# Formal Models (`everystate` + Spock)

Small TLA+ specifications verified with [`everystate`](https://github.com/mattzcarey/everystate) (no Java required). Every `.tla` spec ships with a passing config (`<Spec>.cfg`, must exit `0`) and a mutant config (`<Spec>_mutant.cfg`, must exit `12`) to prove the invariants fail when the corresponding guard is removed.

[Spock](https://spock.leostera.dev/) (`spock-cli@0.16.0`) Typed TLA specs live beside them. Each `.spock` file includes an `expect = ok` model and in-file mutant models (`expect = invariant(...)` / `expect = property(...)`). Invoke via pinned `npx --yes --package=spock-cli@0.16.0 spock` or `SPOCK_BIN`. Do not use `curl | sh`. `spock prove` is not in the gate until inductive lemmas exist.

NDJSON traces (`{"state":...}` then `{"action":"...","state":...}`) are checked with `spock trace <spec> - --json --model <name>`. Exit `0` matches, `12`/`13` invariant or property fail, `14` diverges. xUnit helper: `src/Zipper.Tests/TestHelpers/SpockTrace.cs`.

## Models

| Spec | Modeled Code | Invariants |
|---|---|---|
| `ZipperPipeline.tla` | `src/ParallelFileGenerator.cs`, `src/ZipArchiveSink.cs` | `CommittedImpliesWritten`, `RootProducerFaultPreserved`, `CleanFinishComplete`, deadlock-freedom |
| `DiskBackedList.tla` | `src/DiskBackedFileDataList.cs` | `NoEndOfStream`, `NoFileNotFound` |
| `ArchiveDeadline.tla` | `src/ArchiveTests/ArchiveTestSuiteGenerator.cs` | `DeadlineNotMasked` (REQ-213), `UserCancelNotMasked` |
| `SidecarWriter.tla` | `src/ZipArchiveSink.cs` | `QueueBounds`, `CleanFinishComplete`, `WriterFaultSurfaces`, `PrimaryDrainFaultPreserved`, `NoBlockedDrainAfterWriterFault` |
| `LoadFileBackgroundWriter.tla` | `src/LoadFiles/LoadFileEmitter.cs` | `QueueBounds`, `SingleReaderExclusivity`, `NoBufferLeakOrDoubleReturn`, `CleanFinishComplete`, `WriterFaultSurfaces`, `PrimaryProducerFaultPreserved` |
| `LoadFileBackgroundWriter.spock` | `src/LoadFiles/LoadFileEmitter.cs` | `queue_bounds`, `single_reader`, `no_buffer_leak`, `clean_finish`, `writer_fault_surfaces`, `producer_fault_preserved`; liveness `eventually_surfaces` / `coordinator_prompt`; mutant `drain_reader` |
| `ReleaseIntent.spock` | `.github/scripts/release.py` | `seal_before_complete`; past-time `seal_precedes_complete`; mutant `skip_seal` |
| `ProductionSet.spock` | `src/ProductionSetOrchestrator.cs` | `validation_keeps_zips`, `io_rolls_back`; mutant `io_without_rollback` |
| `FastZipWriter.spock` | `src/FastZipWriter.cs` | `no_finish_when_faulted`, `no_finish_with_open_entry`, `no_finish_with_finalization_failure`, `at_most_one_finish`, `entry_flag_consistent`, `clean_dispose_finishes`; mutants `finish_with_open_entry`, `ignore_finalization_failure`, `double_finish_on_dispose` |

## Running

```bash
./dev.sh formal
# or directly:
bash specs/formal/run-formal-checks.sh
```
