# Agent review standards

Reviewers own cross-file consistency and deliberate-pattern judgments. Run existing format, analyzer, test, and workflow checks for mechanical contracts; do not replace a deterministic check with another prose rule. Consult [code-review-guidelines.md](code-review-guidelines.md) before reporting project-specific patterns as defects.

## Code Style

- C# 14 (net10.0), file-scoped namespaces, nullable reference types, switch expressions, pattern matching
- Distribution algorithms must be O(1) per file. Use `Span<T>`, `ArrayPool<T>`, avoid allocations in hot paths
- ZIP entry paths always use `/`; normalize to backslashes with `.Replace('/', '\\')` (`.Replace(Path.DirectorySeparatorChar, '\\')` is banned at compile time via `BannedSyntaxes.txt` / `MA0240`)
- File copyright headers (`// <copyright ...>`) are banned (enforced by `EditorConfigTests.SourceFiles_ShouldNotContainCopyrightHeaders`)
- **Review guardrails:** Before filing a finding, check `docs/code-review-guidelines.md` for project-specific patterns that look like issues but are deliberate. Applies to human review, robot reviewers (CodeRabbit, Codex), `nori-code-reviewer`, and the autoreview skill.

### Test Naming Convention

Test classes and methods follow the pattern:
- **Class:** `{Subject}Tests` (e.g., `BatesSequenceTests`, `ChaosEngineTests`) or `{Domain}PropertyTests` in `src/Zipper.Tests/Properties/`
- **Method:** `{Method}_{Scenario}_{Expected}` (e.g., `Generate_WithCustomPrefix_ShouldIncludePrefix`)

[ArchitectureNamingTests](../src/Zipper.Tests/ArchitectureNamingTests.cs) enforces class suffixes and the property method `_Should` convention with its legacy exceptions. Review whether the method names accurately describe the scenario and outcome. All new unit and `[Property]` tests must follow it (see [docs/property-based-testing.md](../docs/property-based-testing.md)).

## Stateful & Concurrent Changes (Stately + Everystate)

- **State-bug review (Stately):** When a PR changes concurrency, channels, locks, timers, disposal, cancellation, or runner lock/state files, review against impossible states, unchecked transitions, stuck states, event order, check-then-act races, lifecycle/exit parity, and error paths.
- **Formal model checks (Everystate + Spock):** Keep `specs/formal/*.tla` and their mutant configs in sync with modeled C# seams (`ParallelFileGenerator`, `ZipArchiveSink`, `DiskBackedFileDataList`, `ArchiveTestSuiteGenerator`). Keep `specs/formal/*.spock` in sync with `LoadFileEmitter`, `release.py`, and `ProductionSetOrchestrator`, including in-file `expect` mutants and NDJSON `spock trace` tests. Add a new bounded TLA+ or Spock model when introducing a new multi-actor or cancellation protocol, and verify with `./dev.sh formal`.
