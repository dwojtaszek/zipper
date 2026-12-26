# Contributing to Zipper

Thank you for your interest in contributing to Zipper! This document outlines how to set up your environment, build, run tests, and follow the project's development workflow.

## Prerequisites

- **.NET 11.0 SDK** at the version pinned in `global.json` (and the **.NET 10.0 runtime** for local tests and framework-dependent builds)
- **Git**

## Building the Code

To restore dependencies and build the solution:

```bash
dotnet restore zipper.sln
dotnet build zipper.sln
```

To build a release binary:

```bash
dotnet publish -c Release
```

The executable will be located in `src/bin/Release/net10.0/<platform>/publish/`.

## Running Locally

Run directly with arguments using `dotnet run`:

```bash
dotnet run --project src/Zipper.csproj -- --type pdf --count 100 --output-path ./output
```

## Choosing a test layer

Start with a specific defect and choose the least expensive test that can reliably expose it. **A complete application workflow can run inside the test process.** Calling `Program.Main` exercises dispatch and resolved configuration. Launching Zipper separately also exercises the operating system's handling of arguments, streams, signals and process exit.

Classify each assertion by what it proves. A single run can supply artifacts to several layers. For example, a golden comparison checks compatibility while an independent reader checks whether a consumer can open the same ZIP.

| Layer | Responsibility | Zipper example |
|---|---|---|
| Unit | Individual rules, parsing, calculations and configuration | [CrossCuttingRulesTests](../src/Zipper.Tests/Cli/CrossCuttingRulesTests.cs) checks when a missing count is invalid. |
| Property-based | Invariants over many inputs, including seeds, ranges, escaping and anomaly selection | [BatesAndDistributionPropertyTests](../src/Zipper.Tests/Properties/BatesAndDistributionPropertyTests.cs) checks repeatability and bounds across generated inputs. |
| Component | Collaboration within one subsystem | [LoadFileEmitterTests](../src/Zipper.Tests/LoadFiles/LoadFileEmitterTests.cs) exercises the Load File output path. |
| Integration | Real interactions between subsystems | [ActualHashIntegrationTests](../src/Zipper.Tests/ActualHashIntegrationTests.cs) recomputes hashes from final archive entries and Native Files. |
| In-process application | Complete application dispatch and resolved configuration | [ConformanceSuiteTests](../src/Zipper.Tests/Conformance/ConformanceSuiteTests.cs) calls `Program.Main` and checks replay and rejection before writing. |
| Contract | External formats and schemas for Load Files, manifests and Validation Reports | [Load File validator](../tests/validate_load_file_format.py) checks serialized fields against the format contract. |
| Golden | Historical output compatibility | [Seeded scenarios](../tests/goldens/scenarios.tsv) compare deterministic output bytes with approved baselines. |
| Independent verifier | Delivered content and relationships checked without the producer's logic | [Conformance verifier](../tests/conformance/verify-conformance.py) checks fixture identity, inventory and claims from delivered bytes. |
| Interoperability | Compatibility with external consumers | [BZIP2 verification](../tests/verify-bzip2.py) reads delivered entries through Python's ZIP reader. |
| Process E2E | Executable startup, arguments, diagnostics, signals and environment | [Load File Only cancellation](../tests/run-e2e-loadfile.sh) sends a signal to a running process and checks exit status and cleanup. |
| Published artifact acceptance | Integrity and native execution of the shipped package | [Published artifact checks](../tests/published_artifact.py) inspect the actual bundle and run the candidate executable. |
| Performance and stress | Throughput, memory, disk use and capacity limits | [Performance measurements](../tests/perf/measure.sh) and [stress workloads](../tests/stress/run-stress-tests.sh) exercise operational limits. |
| Mutation | Whether tests detect deliberate implementation or artifact defects | [Verifier tests](../tests/conformance/test_verify_conformance.py) alter fixtures and require rejection. |

### E2E admission rule

Name the defect and the observable result that would reveal it. Stop at the first sufficient check for each assertion.

1. **Can one rule or invariant expose it?** Use a unit test or a property over generated inputs.
2. **Does it need collaborating code?** Use a component test within one subsystem or integration across subsystems. A real temporary directory alone does not require a separate process.
3. **Does it need application dispatch?** Call `Program.Main` in process. Check the return value, diagnostics and filesystem effects.
4. **Does it need interpretation of delivered bytes?** Use a contract, golden comparison, independent verifier or external reader. Reuse an existing fixture or generated artifact whenever possible.
5. **What defect could still escape without a separate process?** Keep a process E2E test for that boundary. If the defect depends on packaging, run the published candidate. Give the test a concrete observable result such as the OS exit status.

For a significant test change, explain the escaping defect, nearest existing assertion, cheapest reliable layer and extra calls or measured cost. Two examples follow.

| Escaping defect | Nearest assertion | Cheapest reliable check | Added product calls |
|---|---|---|---|
| A missing GenAI interaction row passes when the DAT digest is valid | Fixture integrity checks verify the bytes | Remove the row, refresh the digest and require a relationship error from the independent verifier | Zero. Reuse existing generated output. |
| A real interrupt never reaches generation | [CancellationTests](../src/Zipper.Tests/CancellationTests.cs) verifies cleanup with a token | Require the existing subprocess test to send the signal, observe exit 130 and check the remaining files | Zero on a hit. At most two retries after verified clean misses. |
| `--chaos-cluster volume:2` corrupts Native Files in `VOL001` instead of finalized `VOL002` (confirmed incident #1688 / PR #1691) | [ChaosClusterAndForkThreadingTests](../src/Zipper.Tests/ChaosClusterAndForkThreadingTests.cs) checked synthetic ordinal partitions | Integration tests in [ProductionSetVolumeSizeFamilyTests](../src/Zipper.Tests/ProductionSetVolumeSizeFamilyTests.cs) asserting exact Chaos sidecar `recordID` values (`TEST00000006`–`TEST00000010`), emitted DAT `VOL002` presence, and zero anomalies on an eligible-empty Volume | Zero process E2E calls. Runs in-process with `dotnet test`. |

When linking an escaped regression to a detection layer, cite a confirmed incident and report missing history as `unavailable`. Do not infer escape rates from issue titles or edit the bot-managed quality backlog.

Before adding another invocation, check the existing assertion and where CI runs it. Preserve independent checks that catch different defects. Choose PR, nightly or weekly execution based on cost after choosing the layer.

## Running Tests

The .NET test project includes unit, component, integration and in-process application tests. The E2E runners also invoke artifact validators and test harness checks.

### Unit, Property-Based & Analyzer Tests

Run unit and property-based tests before every commit:

```bash
dotnet test src/Zipper.Tests/Zipper.Tests.csproj
dotnet test src/Zipper.Tests/Zipper.Tests.csproj --filter "Category=Property"
dotnet test src/Zipper.Analyzers.Tests/Zipper.Analyzers.Tests.csproj
```

See [docs/property-based-testing.md](property-based-testing.md) for when to write or update `FsCheck.Xunit` property-based tests, recommended generator patterns, and anti-patterns to avoid.

### Formatting Check

Verify formatting matches repository standards:

```bash
dotnet format --verify-no-changes src/
```

### One-line Build, Format & Test Verification

```bash
dotnet build zipper.sln && dotnet format --verify-no-changes src/ && dotnet test src/Zipper.Tests/Zipper.Tests.csproj && dotnet test src/Zipper.Analyzers.Tests/Zipper.Analyzers.Tests.csproj
```

### End-to-End (E2E) Smoke Tests

Build the Release binary first, then run the OS-specific test script:

```bash
dotnet build -c Release

# Linux / macOS:
./tests/run-tests.sh

# Windows:
tests/run-tests.bat
```

## Pre-Commit Hook Setup

To install pre-commit hooks that format code and run unit tests on every commit:

- **Linux / macOS**: `./setup-hook.sh`
- **Windows**: `setup-hook.bat`

## Local Debugging & Troubleshooting

| Issue / Symptom | Possible Cause | Resolution |
|-----------------|----------------|------------|
| `Path traversal detected` when specifying output path | Target directory is outside the repository base directory | Supply a relative path within the workspace (e.g. `./output`) or use a subfolder inside the working directory |
| `dotnet format` fails on `--verify-no-changes` | Code formatting deviates from `.editorconfig` rules | Run `dotnet format src/` locally to auto-fix formatting before committing |
| E2E test script fails with missing release binary | `./tests/run-tests.sh` checks the Release output path | Build the Release configuration first (`dotnet build -c Release`) |
| Pre-commit hook blocks commit during docs-only edits | Staged non-doc files trigger full unit test run | Use `git commit --no-verify` or verify all staged files match `*.md` or `docs/` patterns |
| Custom column profile fails with `InvalidCastException` | JSON generator parameters contain unparsed numeric types | Ensure custom profile generator params use primitive string/numeric values or pass through `ColumnProfileLoader` |

## Architecture & Code Guidelines

Before contributing code changes, please review key design documents:
- **`AGENTS.md`** — Development principles, workflow, and critical rules
- **`docs/architecture.md`** — System structure, architecture invariants, and load-file pipeline design
- **`docs/property-based-testing.md`** — Property-based testing approach, patterns, and anti-patterns (`FsCheck.Xunit`)
- **`UBIQUITOUS_LANGUAGE.md`** — Canonical domain terms (must be followed in code, comments, and PRs)
- **`Requirements.md`** — Immutable requirement specifications (`REQ-XXX`, `FR-XXX`)

## Development Workflow

1. Create a feature branch from `main` (`git checkout -b feat/your-feature` or `fix/your-fix`).
2. Write a failing test first (Test-Driven Development).
3. Implement the minimal code required to pass tests.
4. Run formatting check and unit tests.
5. Create a Pull Request with a clear `## Release Notes` section in the PR description.
