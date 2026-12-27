# CI/CD

How code travels from a local edit to a tagged release in Zipper, and the gates it must clear on the way. This is the **source-of-truth** map of the pipeline; [CI.md](../CI.md) holds the operational detail for external checks (SonarCloud, CodeRabbit, CodeQL, goldens, dependency policy), and [AGENTS.md](../AGENTS.md) holds the per-issue workflow.

> **For agents:** follow the [Quick Reference for Agents](#quick-reference-for-agents) — it maps each pipeline stage onto the local command that reproduces it, so you fail fast locally instead of waiting on CI.

## Pipeline overview

```mermaid
flowchart TD
    subgraph local["Local machine (git hooks)"]
        edit["Edit code"]
        precommit["pre-commit:<br/>format staged .cs + unit tests<br/>(docs/runner-only short-circuits)"]
        postcommit["post-commit:<br/>write pre-commit.ok marker"]
        prepush["pre-push:<br/>unit tests (skip if marker fresh)<br/>+ mutation smoke (changed files)<br/>+ basic E2E smoke"]
        edit --> precommit --> postcommit --> prepush
    end

    prepush -->|git push| remote["Branch on GitHub"]
    remote -->|open PR| prpipe

    subgraph prpipe["PR Checks (pr.yml) — on pull_request to main"]
        docsonly["docs-only?<br/>(skip build/test if all docs)"]
        shared["ci.yml (reusable workflow):<br/>lint + runner-tests + version-metadata<br/>+ build-and-test matrix linux/win<br/>(macos on main/release only),<br/>full E2E (coverage gate + goldens<br/>candidate on Linux)"]
        gate["ci-gate<br/>(required merge gate)"]
        runneronly["runner-only:<br/>lint + runner tests + golden helper tests<br/>+ DocsDriftTests"]
        docsonly -->|runner-only| runneronly --> gate
        docsonly -->|product/shared change| shared --> gate
        docsonly -->|docs-only: req traceability gate| gate
    end

    subgraph side["Side checks (parallel, on PR)"]
        perf["perf-guard.yml (product src/** only):<br/>5 runs vs baselines<br/>RSS and wall_s advisory"]
        sonar["SonarCloud / CodeRabbit / CodeQL<br/>(see CI.md — Sonar not a GitHub check)"]
    end
    remote -.-> perf
    remote -.-> sonar

    gate -->|all green + reviews addressed| merge["Merge to main"]
    perf -.-> merge
    sonar -.-> merge

    merge --> btmain

    subgraph btmain["Build and Test (build-and-test.yml) — on push to main / tag v*"]
        prep["prepare: reserve/resume SHA-bound draft intent<br/>(main development version, exact stable candidate)"]
        sharedmain["ci.yml (same reusable workflow)<br/>+ native exact-binary acceptance per platform"]
        rel["tag-and-release:<br/>seal accepted hashes, verify tag and remote assets,<br/>complete draft with 3 binaries, SBOM, SHA256SUMS, and attestation"]
        prep --> sharedmain --> rel
    end

    subgraph sched["Scheduled / bot"]
        baseline["perf-baseline-refresh.yml<br/>(Mon 04:00 UTC): opens PR if >5% drift"]
        dependabot["Dependabot<br/>(NuGet daily, Actions weekly)"]
    end
    baseline -.->|PR| prpipe
    dependabot -.->|PR| prpipe
```

## Stages

### 1. Local git hooks

Version-controlled in [`.github/hooks/`](../.github/hooks/), automatically synced on local `dotnet build` via the `SyncGitHooks` MSBuild target in [`Directory.Build.props`](../Directory.Build.props) (or manually via `./setup-hook.sh` / `setup-hook.bat` / `./dev.sh hooks`). They copy into `$(git rev-parse --git-common-dir)/hooks/` and are worktree-aware.

For interactive local verification before committing, `./dev.sh` (`dev.bat` on Windows) inspects `git diff` against `main` and runs only the affected local gates while sharing a single Release build across all steps.

| Hook | Trigger | Does |
|------|---------|------|
| `pre-commit` | `git commit` | Short-circuits full build/test for docs-only (`*.md`, `docs/` → `DocsDriftTests`), runner-only (`.zipper-runner/` → runner tests + `DocsDriftTests`), or CI-script-only (`.github/workflows/`, `.github/scripts/`, `tests/ci/`, `tests/wait-for-reviews.sh` → `tests/ci` + `DocsDriftTests`). Else stashes unstaged changes (and untracked files under `src/`), runs `dotnet format` on staged `*.cs`, runs all unit tests, and records the staged tree hash in `pre-commit.pending`. Fails (exit 1) if `dotnet` is missing. |
| `post-commit` | after commit object exists | Verifies `HEAD^{tree}` matches `pre-commit.pending` and writes `pre-commit.ok` marker (timestamp + new HEAD) so pre-push can skip redundant unit tests. |
| `pre-push` | `git push` | Ref verification (stdin refs must match working tree) + unit tests (skipped if marker is <10 min old on outgoing commits) + mutation smoke on changed `.cs` source files (`tests/run-mutation-smoke.sh` with `MUTATION_SMOKE_SKIP_BASELINE=1`, targeted `*Tests` fast-path, and SHA-256 content-hash mutant result caching under `.git/zipper-hooks/mutation-cache/`; hard gate: all mutants must be killed) + basic E2E smoke (`tests/run-e2e-basic.sh` / `.bat` via `cmd.exe`, skipped when no CLI source or basic E2E script files changed). Fails (exit 1) if `dotnet` is missing. |

Bypass (not recommended): `git commit --no-verify`, `git push --no-verify`. Mutation smoke is a hard pre-push gate (surviving mutants must be killed by adding unit tests). Full E2E + coverage checks run in CI; full mutation analysis runs weekly.

### 2. PR Checks — [`pr.yml`](../.github/workflows/pr.yml)

Trigger: `pull_request` → `main`. Concurrency-cancels superseded runs. The shared classifier gates docs-only, runner-only, and CI-scripts-only PRs. Pure docs retain traceability and DocsDriftTests; runner-only and CI-scripts-only changes also run static, runner, `tests/ci`, and golden helper gates, while unchanged product builds/artifacts (`version-metadata`, `build-and-test`, `goldens`) are skipped.

Windows starts alongside **docs-only**. Its depth-two checkout includes both parents of the PR merge commit. It classifies the same base and head locally before paying for SDK setup. The gate requires that job to pass, and on product changes independently requires a successful Windows unit step. Local hook markers never authorize skipping hosted tests.

1. **docs-only** — diffs base..head; if **every** changed file matches a docs pattern, sets `only_docs=true`, runs `tests/validate-req-traceability.sh --strict` and `DocsDriftTests` to ensure requirement traceability, reference integrity, and domain terminology/flag tables remain intact, and skips the rest of the pipeline. A failed diff or zero changed files is treated as non-docs (fail-safe).
2. **ci** (reusable workflow, [ci.yml](../.github/workflows/ci.yml)) — the shared job graph, identical for PRs and main. Keeping it in one file is what stops the two callers drifting apart: the `git config user.name` guard that reddened main CI for 15 hours (#1173) existed on the PR side only, and both callers now get every gate from the same definition. Inputs: `publish_mode: goldens` on PRs (runs golden scenarios on the accepted self-contained Linux candidate), `self-contained` on main (publishes per-RID release binaries), `version` on main. A PR that edits `ci.yml` is checked out with a read-only token, so a change is validated by the version it ships with.
   - **dotnet-format** — runs locked restore and `dotnet format --verify-no-changes` on product changes. Runner-only and CI-scripts-only PRs skip this job.
   - **lint** — `actionlint`, requirement-traceability validation, `.sh`/`.bat` E2E parity, and the repo-hygiene guard (`tests/check-repo-hygiene.sh`: oversized tracked files >500 KB under `src/`, excluding `*.json`/`*.dat`/`*.opt`, and swallowed test output). The hygiene script is the single source the `dev.sh`/`pre-push` path also runs, and `tests/ci/test_gate_parity.py` maps every named CI step to its local counterpart or an explicit `ci_only` reason so a green local push cannot redden CI on a gate the author never saw.
   - **runner-tests** — `.zipper-runner/tests` (runner CLI, subprocess, and Git-boundary regressions) on an isolated checkout, on `ubuntu-latest` (PRs) and `macos-latest` (main/release; PRs pass `include_macos: false`). The suites carry their own fixture Git identity (`.zipper-runner/tests/gitenv.py`), which is what actually makes them pass on a machine with no global `user.name`/`user.email`; the job also fills a missing global identity as defence in depth for Git work outside those suites. Output is teed to a log so a non-zero exit never loses its traceback. These suites deliberately do **not** run inside the .NET E2E suite: a Git-environment failure then reported as a product regression, which is how #1173 was misdiagnosed as a code bug for a day. Windows is excluded because the suites install fake executables with a shebang and `chmod +x`, which Windows cannot execute — see the comment on the matrix. PRs run the two suites on separate Ubuntu workers. Main and release jobs share a checkout per OS. The matrix also runs `tests/ci` (release recovery and executable-override regressions), and its `timeout-minutes` is 25 rather than 5: macOS is ~3x slower than Ubuntu for both suites, measured macOS totals span 123-250s, one run did 303s of work before being cancelled at a 300s wall **with every step green** (#1341), and a later run spent 468s in the runner suite alone before a 600s wall cancelled it mid-way through `tests/ci` (#1516). A budget that tight fails a required check on a slow shared runner and blocks the PR for a reason no diff explains.
   - **version-metadata** — `tests/test-build-version.sh` compiles `src/Zipper.csproj` once per asserted version (1.0.0, 9.8.7-dev, 9.8.7) and inspects the produced binary and assembly metadata (REQ-033/REQ-034). It is its own job so the compiles run alongside the matrix legs instead of serializing ~3 minutes inside the Linux leg; a failure still fails the shared `ci` job and `ci-gate`.
   - **build-and-test** — Linux on PRs with a separate Windows job in `pr.yml`, all three platforms on main/release (`include_macos` selects the matrix via `fromJSON`; a job-level `if` cannot read `matrix` in a reusable workflow). GitHub-hosted macOS for this public repo often never assigns a runner; after ~15 minutes those jobs cancel with `runner_id: 0`, the reusable `ci` workflow is `abandoned`, and required `ci-gate` fails even though Linux and Windows passed (#1717, #1718). PRs already use `e2e_scope: linux-only`. Main still builds `osx-arm64` candidates. Builds Release (includes tests), runs unit + property-based tests (`FsCheck.Xunit`), full E2E suite. **Linux leg only** also: independent verification of the smoke, metamorphic, paradox, containers, rsmf and cloud Conformance Suites using the Release binary and the pinned Ajv restored during E2E, code coverage + **80% total line-coverage gate**, **85% total branch-coverage gate**, and **50% per-file coverage floor** ([coverage-gate action](../.github/actions/coverage-gate/action.yml)), property-based test gate & summary (`≥40` passing `[Property]` methods under `Zipper.Tests.Properties.*`), vulnerable-package scan (hard gate), test-timing report, and golden parity against the accepted Linux candidate.
3. **ci-gate** — aggregate merge gate; branch protection requires exactly this check context and nothing else. It always runs (even on docs-only PRs where the other build/test jobs are skipped), and judges each needed job against an allowlist: `docs-only` must be `success`, and `ci` must be `success` or a `skipped` justified by `docs-only`'s `only_docs` output. It is an allowlist rather than a blocklist of failure names because GitHub reports results that cannot be enumerated in advance — `abandoned` is outside the documented set and appears when a caller's reusable workflow is torn down mid-run — and a blocklist lets an unanticipated one through as a pass. Any other result, a job missing from the payload, an unreadable payload, or a skip with no fast-path justification blocks the merge. A PR that edits `pr.yml` is judged by the version it ships, so the gate cannot defend against a PR skipping its own jobs.

On product PRs, the linux-candidate job runs golden scenarios after acceptance while the Linux build collects coverage. Releases use the native build job. Requirement traceability runs in the classifier for docs-only PRs and in shared `lint` for runner/product PRs. Runner-only `DocsDriftTests` remain in the classifier; they are not repeated by shared CI. `./dev.sh all` includes runner tests as well as product gates. See [retired integrations](../CI.md#retired-integrations-pullfrog-codex-pr-review-tessl) for hosted cleanup that repository changes cannot perform.

### 3. Side checks (parallel on PR)

- **perf-guard** — [`perf-guard.yml`](../.github/workflows/perf-guard.yml), triggered on product code under `src/**` (excluding test and analyzer projects). Runs `measure.sh` 5×, takes the median, and compares to `tests/perf/baselines.json` via [`.github/scripts/perf-compare.py`](../.github/scripts/perf-compare.py). **RSS > 1.20× baseline is advisory**, as is `wall_s` (shared-runner variance); measurement and comparison errors still fail. Posts/updates one PR comment with the result table.
- **SonarCloud / CodeRabbit / CodeQL** — see [CI.md](../CI.md). SonarCloud is **not** surfaced as a GitHub check; fetch it manually after CI completes. CodeQL runs through GitHub default setup, but is not a required merge check (see the dated evidence in CI.md). CodeRabbit blocking issues required, nitpicks optional.
- **Quality prioritization audit (#959)** — [`typesafe-quality-audit.yml`](../.github/workflows/typesafe-quality-audit.yml), weekly + manual dispatch (never on PRs): coverlet Cobertura → deterministic gap extraction (`quality/coverage_gaps.py`), two parallel pinned `dotnet-stryker` matrix shards (shard 1 `LoadFiles/**` plus `ChaosSampler.cs`, `DatAnomalyApplier.cs`, `OptAnomalyApplier.cs`; shard 2 `PathValidator.cs`, `Validation/ProductionSetPostValidator.cs`, `ProductionSetOrchestrator.cs`, `ManifestComparison/ProductionManifestComparer.cs`, `ZipArchiveSink.cs`, `Emails/EmailFactory.cs`; each gated with a `--break-at 50` floor) → deterministic mutant categories (`quality/mutation.py`), TypeSafe Score questions (correctness, data loss, security, regression) composed via checked-in weights with raw components always retained. A downstream `quality-backlog-issue` job (`issues: write`, `contents: read`) merges both shards via `quality/sync_backlog_issue.py` and updates one pinned `quality` / `P2` backlog issue (`<!-- typesafe-quality-backlog -->`) on scheduled runs (or opt-in manual dispatch). Deterministic tools own coverage/survivor truth.
- **Issue triage (#960)** — [`typesafe-issue-triage.yml`](../.github/workflows/typesafe-issue-triage.yml) on issue events + dispatch: `triage` runs read-only (`contents: read` / `issues: read`) with stopword-filtered keyword candidate retrieval (`triage/collect.py`) plus closed-set TypeSafe Choices (type, subsystem, priority, duplicate judgment) and Nouls (missing info, REQ relevance) in a JSON/Markdown/summary report. A downstream `apply-labels` job (`issues: write`, `contents: read`) runs `triage/apply_labels.py` to apply only high-confidence (`>= 0.85`) `type` and mapped `subsystem` (`ci-infra -> ci-cd`) labels that exist in the repo, skipping bot/tracker issues, priority labels, comments, and issues that already carry a type label.

### 4. Build and Test (main) — [`build-and-test.yml`](../.github/workflows/build-and-test.yml)

Trigger: `push` → `main`, stable tags `v*`, and manual recovery via `workflow_dispatch`. One repository-wide release concurrency group serializes allocation/publication; in-progress runs are never superseded/cancelled. GitHub can replace a pending run before it starts (and before it reserves an intent). The pinned actionlint does not support `queue: max`; the workflow does not claim an unbounded pending queue.

1. **prepare** — `.github/scripts/release.py` reserves or resumes a draft release intent for the exact checked-out SHA. The controller runs from a second checkout of the triggering ref (`.controller`), so recovery dispatches execute the current fixed controller rather than the one in the historical source SHA. Recovery matches drafts by the terminal intent's tag, not the mutable draft name. Main development builds retain the next patch from the latest Git tag plus `-dev` (REQ-033); the stable candidate gets the intent's separately reserved version. Tag pushes use the exact stable tag and verify its source. Draft reservations count toward stable allocation so failed builds cannot reuse another intent's version. A stale main SHA without an intent is skipped rather than allocated a newer version. Completed intents skip CI/publication.
2. **ci** (reusable workflow, [ci.yml](../.github/workflows/ci.yml)) — shared gates plus self-contained native candidates on Linux, Windows, and macOS. Build and publish receive explicit version/source metadata. The candidate's native executable, not a framework-dependent build fallback, must pass independent bundle-metadata inspection, `--version`, invalid invocation, Standard Archive/Load File checks, Loadfile-Only Load File/Audit File checks, and Production Set checks. Acceptance records bind each executable to its SHA-256, version, and source SHA. Linux runs golden parity against the same candidate. PRs also exercise native candidate acceptance; main uploads accepted candidates with 30-day retention and fail-closed `if-no-files-found: error` enforcement. TestResults and diagnostic artifacts on failure are retained for 30 days (longer than 14-day advisory artifacts).

   The trade-off is that main now runs **strictly more gates than it did before** the shared workflow existed — its old `lint` job was restore + format only, while `ci` also runs `actionlint`, the requirement-traceability and `.sh`/`.bat` parity checks, the oversized-file and swallowed-output guards, the vulnerable-package scan, `version-metadata`, and `runner-tests`. Most of these can turn a main push red **without any repository change**: `dotnet list package --vulnerable` consults the live NuGet vulnerability database, so a CVE disclosed for a transitive package after merge reddens main with no PR to point at, and `runner-tests` spawns real subprocesses. Expect this: a red `Build and Test` check after a quiet period is not automatically a regression from the last merge. If it happens, re-run first to distinguish a new CVE from a real break.
3. **tag-and-release** — runs only after all shared gates pass. Seals the accepted artifact hashes, immutable artifact IDs, and original artifact run into the draft intent before pushing its exact source-SHA tag. Existing tags must match; uploaded assets are never overwritten. An empty draft `starter` placeholder from a failed upload may be deleted and retried. Each uploaded asset is downloaded and hashed before the draft becomes public, with exactly the three expected executables. The intent transitions `reserved → sealed → completed`; a partial retry resumes the same tag/assets, downloading the sealed artifact IDs rather than reusable artifact names. Completed retries are no-ops, and old main recovery cannot promote a release as newest. Every draft update re-sends the intent's `tag_name` and `target_commitish` — omitting them lets GitHub rename the draft to an auto-generated `untagged-…` name and breaks tag-based upload. A sealed draft already detached that way is re-bound to its intent tag after its source tag and local accepted bytes verify, before any upload; named-tag, public, unsealed, or source-mismatched drift fails closed. Manual tags use this same tested publication path. Recovery dispatch requires an existing `source_sha`; add `release_tag` when the source has multiple intents. Accepted artifacts have 30-day retention; expiry fails closed rather than silently replacing sealed bytes. Release notes still prefer the PR's `## Release Notes`, then the GitHub Models summary, then the static fallback. The notes and validated terminal intent remain in the same release body; notes cannot supply intent state. Before completing publication, the scoped, OIDC-capable job records SLSA build provenance attestations, generates an SPDX SBOM via Syft, and produces a standalone SHA-256 manifest (`SHA256SUMS`), which are attached to the release upon completion.

### 5. Scheduled / bot

- **perf-baseline-refresh** — [`perf-baseline-refresh.yml`](../.github/workflows/perf-baseline-refresh.yml), Monday 04:00 UTC (or manual `workflow_dispatch`). Re-measures (5 runs, take median), and if any metric drifts ≥5% opens a `chore: refresh perf baselines` PR with a review checklist. **Requires the `PERF_BASELINE_TOKEN` repository secret** (a fine-grained PAT with `contents:pull-requests:write`): the action opens the PR from a branch it pushes, and a branch pushed with the default `GITHUB_TOKEN` makes the PR author `github-actions[bot]`, which GitHub holds at `action_required` — so `PR Checks` never runs, `ci-gate` never posts, and the PR can never be merged (observed on PR #1187). Without the secret the workflow now **fails explicitly** instead of silently opening an unmergeable PR.
- **Dependabot** — [`dependabot.yml`](../.github/dependabot.yml). NuGet daily (grouped minor/patch vs major), GitHub Actions weekly. Subject to the **3-day waiting period** before merge: configured via `cooldown` in `.github/dependabot.yml` and enforced deterministically by `.zipper-runner` (`babysit_dependabot_prs`), which verifies upstream release timestamps (NuGet package registration date; GitHub Actions release `published_at` timestamp) before auto-merge, requiring explicit auditable recorded authorization for security update exceptions — see [CI.md](../CI.md#dependency-update-policy).
- **Nightly Zip64 scale test** — [`zip64-nightly.yml`](../.github/workflows/zip64-nightly.yml), daily at 03:00 UTC. Runs [`tests/test-zip64-boundary.sh`](../tests/test-zip64-boundary.sh) for the 70,000-entry and 4,500 MB checks, plus the [exact ZIP64 workload recipes](../tests/README.md). The nightly job covers exact counts. Dispatch with `run_4gb` for the exact 4 GiB size and offset recipes or `run_scale` for the 100,000- and 1,000,000-entry recipes.
- **TypeSafe quality prioritization audit** — [`typesafe-quality-audit.yml`](../.github/workflows/typesafe-quality-audit.yml), Monday 08:00 UTC (or manual `workflow_dispatch`). Runs coverage gap extraction, two parallel Stryker mutation testing shards, TypeSafe scoring, and syncs the pinned quality backlog issue on scheduled runs.

### Native File capacity

**REQ_E-009 remains unverified.** The [100-million-row stress script](../tests/stress/stress-100m-loadfile.sh) writes DAT records without Native Files. The 10 GB stress recipe defaults to five million files. A million-entry ZIP check and bounded Ordering Window properties cover smaller workloads and internal invariants.

Run this protocol only on a dedicated host after explicitly opting in to the resource budget. It is absent from PR and scheduled jobs.

1. Record the commit SHA, Release executable SHA-256, OS, CPU, filesystem, quota, reader versions and available memory. Use a fresh private working directory on a disposable volume. Include output, temporary data and verification in a 250 GiB disk quota, 32 GiB memory limit and 24-hour timeout. Keep at least 20 GiB free outside the quota. Abort before starting if the host cannot enforce those limits.
2. Run a one-million-file preflight with the same arguments below, changing count and destination to `1000000` and `pilot`. Measure peak disk use and elapsed time. Stop if 125 times either measurement exceeds its budget. Remove only the pilot artifacts.
3. Run the candidate from that directory with `--type jpg --count 100000000 --seed 42 --output-path delivery`. Record the exact command, exit status, duration, peak memory, disk high-water mark, file sizes and SHA-256 values. A timeout, exhausted budget or unavailable reader leaves capacity unverified.
4. Require exit zero, one readable ZIP64 Archive and exactly 100,000,000 nonempty JPG entries. Test all CRCs with `7zz t` or `7z t`. Stream a second reader's entry listing through a disk-backed sort for duplicate detection. Require a one-to-one match between the DAT File Paths and the ZIP entry names using a streaming sort and merge. Compare the numeric JPG stems with the numeric suffixes of OPT Control Numbers, each covering 1 through 100,000,000 exactly once. OPT image paths refer to synthetic TIFFs and do not name JPG entries. Require exactly 100,000,000 OPT records, the same DAT data row count and matching totals in both Audit Files. Reject incomplete checks, staging remnants and any mismatch.
5. Keep the compact measurements, counts, checksums and reader exit codes outside the disposable directory. Record failures as well as successes. On every exit stop the job's process tree and dispose of the private volume. Verify the quota space was reclaimed. A smaller run cannot close the capacity exemption.

## Gates summary

Required status checks for `main`: `ci-gate`.

This declaration lists GitHub-required check contexts, not every job aggregated by
`ci-gate`. The blocking workflow rows below run in-repo; scheduled audit gates
block their own runs, not PR merges. External review policies are distinguished
from required status checks.

| Gate | Where | Blocking? |
|------|-------|-----------|
| Format (`dotnet format`) | pre-commit, lint | Yes |
| Requirement traceability | docs-only, lint | Yes |
| Unit tests | pre-commit/pre-push, build-and-test | Yes |
| Property-based tests (`FsCheck.Xunit`, ≥40 properties gate on Linux) | pre-commit/pre-push, build-and-test | Yes |
| Runner CLI/subprocess/Git regressions | runner-tests | Yes |
| Release recovery / explicit executable regressions | runner-tests | Yes |
| Compiled version metadata (REQ-033/034) | version-metadata | Yes |
| Native shipped-binary acceptance + Linux candidate goldens | build-and-test | Yes |
| Line coverage ≥ 80% | build-and-test (Linux) | Yes |
| Branch coverage ≥ 85% | build-and-test (Linux) | Yes |
| Per-file line coverage ≥ 50% (≥20 lines) | build-and-test (Linux) | Yes |
| Mutation score ≥ 50% | typesafe-quality-audit (Phase 2) | Yes (scheduled/manual audit gate; does not run on PRs) |
| Full E2E (Linux on PRs; all 3 OS on main/release) | build-and-test | Yes |
| Oversized file (>500 KB) | lint | Yes |
| Vulnerable NuGet packages | build-and-test (Linux) | Yes |
| E2E `.sh`/`.bat` parity | lint | Yes |
| Perf RSS ≤ 1.20× | perf-guard | No (advisory; measurement errors block) |
| Perf wall_s | perf-guard | No (informational) |
| SonarCloud BLOCKER/MAJOR | external | No (manual review policy; fetch before merge) |
| CodeQL | GitHub default setup (repository settings) | No (not required by protection) |
| CodeRabbit blocking | external | No (review policy; unresolved threads block via conversation resolution) |

## Quick Reference for Agents

Reproduce each CI gate locally **before** pushing — CI minutes are slow feedback.

| CI gate | Local equivalent |
|---------|------------------|
| dotnet-format | `dotnet format --verify-no-changes zipper.sln` covers both workers (CA5403 and CA5390 together, remaining diagnostics separately) |
| requirement traceability | `bash tests/validate-req-traceability.sh --strict` |
| build | `dotnet build zipper.sln -c Release` |
| property-based tests | `dotnet test src/Zipper.Tests/Zipper.Tests.csproj -c Release --filter "Category=Property"` |
| unit tests + coverage gate | `dotnet test src/Zipper.Tests/Zipper.Tests.csproj --collect:"XPlat Code Coverage" --results-directory ./TestResults && dotnet test src/Zipper.Analyzers.Tests/Zipper.Analyzers.Tests.csproj` (then run `dotnet reportgenerator -reports:TestResults/*/coverage.cobertura.xml -targetdir:TestResults/coverage-report -reporttypes:TextSummary` and check line coverage ≥ 80% and branch coverage ≥ 85%) |
| mutation gate (weekly audit) | `(cd src && dotnet stryker --project Zipper.csproj --test-project Zipper.Tests/Zipper.Tests.csproj --mutate "LoadFiles/**" --mutate "PathValidator.cs" --mutate "Validation/ProductionSetPostValidator.cs" --mutate "ProductionSetOrchestrator.cs" --mutate "ManifestComparison/ProductionManifestComparer.cs" --mutate "ZipArchiveSink.cs" --mutate "Emails/EmailFactory.cs" --mutate "ChaosSampler.cs" --mutate "DatAnomalyApplier.cs" --mutate "OptAnomalyApplier.cs" --break-at 50)` |
| runner-tests | `HOME=/nonexistent python3 -m unittest discover -s .zipper-runner/tests` (the empty `HOME` proves the suite carries its own fixture Git identity). Windows is not covered: the suites install shebang'd fake executables. |
| full E2E | `dotnet build -c Release && ./tests/run-tests.sh` (Unix) / `dotnet build -c Release && tests\run-tests.bat` (Windows) |
| basic E2E smoke (pre-push) | `./tests/run-e2e-basic.sh` (Unix) / `tests\run-e2e-basic.bat` (Windows) |
| goldens | `dotnet publish src/Zipper.csproj -c Release -r linux-x64 --self-contained true -o ./publish/linux-x64 && ZIPPER_CLI=$(pwd)/publish/linux-x64/Zipper bash tests/goldens/run-goldens.sh` |
| perf-guard | `dotnet publish src/Zipper.csproj -c Release -o ./publish-bin && ./tests/perf/measure.sh ./publish-bin/Zipper` |
| self-contained release publish | `dotnet publish src/Zipper.csproj -c Release -r linux-x64 --self-contained true -o publish/linux-x64` (also `win-x64`, `osx-arm64`) |
| release recovery | `python3 -m unittest discover -s tests/ci -v` (offline Git/CLI/file-transfer boundaries) |
| compiled version metadata | `bash tests/test-build-version.sh` |
| exact published-binary acceptance | `ZIPPER_EXECUTABLE=/absolute/path/to/binary EXPECTED_VERSION=X.Y.Z EXPECTED_SHA=<source-sha> bash tests/test-published-artifact.sh` (native Windows: `.bat`) |

**Rules of the road:**
- Install the hooks once (`./setup-hook.sh`) so format + tests run before every commit/push.
- A docs-only PR skips the build matrix — don't wait on jobs that won't run.
- Don't merge until PR Checks **and** side checks are green and all reviewer comments are addressed ([issue-workflow.md steps 9–12](issue-workflow.md#workflow-for-github-issues)).
- Changing a shared gate? Edit [ci.yml](../.github/workflows/ci.yml) — it applies to PRs **and** main, so one diff covers both. Main therefore inherits every PR gate, including the time-varying ones (see §4). Editing a caller (`pr.yml`, `build-and-test.yml`) is only for wiring: triggers, `docs-only` gating, version computation, and release publication.
- Changing a workflow? `actionlint` runs in `lint`; pin any new action to a full commit SHA (SonarCloud flags unpinned actions as security hotspots — see [CI.md](../CI.md#quality-gate-vs-code-issues)). Local check before pushing: `actionlint`.
- A behavior change that alters output **bytes** will trip goldens; performance changes produce advisory warnings from perf-guard.

### Audit concurrency measurement and limits

Run `python3 tools/typesafe-audit/benchmark_concurrency.py` from the repository
root. It records existing offline corpus fixtures, alternates seven serial and
seven two-worker replays, checks successful exits, and compares all five JSON
and five Markdown reports byte-for-byte. It never calls the live API.

Local Linux measurement on 2026-10-07 (12 available CPUs, Python 3.14):
serial median **0.534 s**, two-worker median **0.314 s**, **1.70×** speedup.
Repeating with `taskset -c 0,1` to restrict all benchmark subprocesses to two
CPUs gave **0.486 s → 0.385 s**, **1.26×**, with the same report parity.
This affinity check tests CPU contention, not separate hosted matrix runners.
This measures audit subprocess work, **not hosted CI wall time**. Matrix jobs
add four checkouts and artifact uploads relative to the original single job;
queueing and setup can outweigh the measured 0.220 s local saving. A hosted
before/after measurement is required before claiming a CI speedup or cost saving.

The matrix cap applies only to these five audit jobs. PR specification review
can add another API caller, other workflow runs can overlap, and repository or
organization runner capacity can reduce actual concurrency. No account-specific
TypeSafe quota was verified. Existing runners allow 60 seconds per HTTP request
and retry HTTP 429/529 once after two seconds. Requirements and traceability
checks each retain a 40-request budget (10 requirements/mappings per batch);
the 10-minute job timeout is not a guarantee that the full budget completes
under sustained slow responses. Request counts and paid API usage are not reduced
by concurrent jobs. Keep performance measurements isolated, and do not overlap
publish/E2E builds against shared `bin`/`obj` outputs.

Runner-only eligibility is shared by `dev.sh`, hooks, and PR CI through `.github/scripts/change-scope.py`. Product/shared/gate paths and unknown paths retain broader gates. Main/release calls default to the full matrix. Use `.github/scripts/run-check.py --log <path> -- <command>` to preserve full logs and real exit status with bounded console output.

Runner-only hook success uses a tree-bound `scope=runner` receipt. Pre-push reuses it only for the same clean, fresh HEAD after classifying every outgoing ref as documentation/runner-only; mixed product refs still require product checks. Full-unit receipts retain their existing credit.

### Local guardrail ordering

Pre-commit checks staged whitespace first and validates affected workflow structure after staging isolation, before SDK tests. Hook test commands use the SDK's incremental restore; an existing `project.assets.json` alone does not prove the dependency graph is current. `dev.sh` runs CI contract and parity checks before the product build.

Both hook installers validate candidates in an independent clone before replacing installed hooks. The native linked-worktree commit and push-hook canary protects caller Git metadata. Successful validation is cached by the candidate hooks, their helpers, and the canary test contents; any changed input invalidates that cache. CI validates the same canary on every build platform.
