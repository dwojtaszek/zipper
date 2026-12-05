# Formal Models (`everystate`)

Small TLA+ specifications verified with [`everystate`](https://github.com/mattzcarey/everystate) (no Java required). Every spec ships with a passing config (`<Spec>.cfg`, must exit `0`) and a mutant config (`<Spec>_mutant.cfg`, must exit `12`) to prove the invariants fail when the corresponding guard is removed.

## Models

| Spec | Modeled Code | Invariants |
|---|---|---|
| `ZipperPipeline.tla` | `src/ParallelFileGenerator.cs`, `src/ZipArchiveSink.cs` | `CommittedImpliesWritten`, `RootProducerFaultPreserved`, `CleanFinishComplete`, deadlock-freedom |
| `DiskBackedList.tla` | `src/DiskBackedFileDataList.cs` | `NoEndOfStream`, `NoFileNotFound` |
| `ArchiveDeadline.tla` | `src/ArchiveTests/ArchiveTestSuiteGenerator.cs` | `DeadlineNotMasked` (REQ-213), `UserCancelNotMasked` |
| `SidecarWriter.tla` | `src/ZipArchiveSink.cs` | `QueueBounds`, `CleanFinishComplete`, `WriterFaultSurfaces`, `PrimaryDrainFaultPreserved`, `NoBlockedDrainAfterWriterFault` |

## Running

```bash
./dev.sh formal
# or directly:
bash specs/formal/run-formal-checks.sh
```
