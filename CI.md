# CI & External Checks

This file supplements [AGENTS.md](AGENTS.md). The Principles hierarchy in AGENTS.md applies — Critical Rules here may be overridden by Principles when flagged.

[CI performance dashboard](https://github.com/dwojtaszek/zipper/actions/workflows/ci-performance.yml) — open the latest successful summary for rolling 30-day PR latency, retries and runner hours. Refreshes daily or on manual dispatch.

## Hosted integration diagnosis

- Collect execution evidence before proposing a cause: PR/head, event, run URL, workflow source ref/SHA, actor, and failed step or review output. Distinguish the PR head, workflow source, and actual checkout SHA; they can differ. A workflow deletion in an unmerged PR does not remove the workflow on main.
- Start with the read-only GitHub records below, substituting the PR number and run ID. Fetch the failed job log once if needed; do not rerun workflows or post review commands merely to investigate.

```bash
gh pr view NNN --repo dwojtaszek/zipper --json headRefOid,baseRefName,isDraft,statusCheckRollup
gh api repos/dwojtaszek/zipper/actions/runs/RUN_ID --jq '{id, event, head_sha, head_branch, path, run_attempt, conclusion, actor: .actor.login, triggering_actor: .triggering_actor.login}'
```

- For hosted reviews, match the app identity, trigger comment/event, output timestamp, and reviewed SHA. A successful manual command proves that route only, not automatic PR or push delivery. Public eligibility rules and missing repository configuration are hypotheses, not evidence of a backend rejection.
- When installation/settings or delivery logs are inaccessible, record the denied endpoint and status. Do not treat a permission-denied or private-resource response as proof of absence. Public documentation cannot reveal private settings: identify the exact owner-controlled setting or support request needed, then stop that branch of investigation. Do not add duplicate review-trigger Actions to bypass an unknown cause.
- Keep one current-state block in the task's evidence record: head, delivered state, verified checks, blocker/unknown, and next action. Link retained logs and historical runs below it rather than appending conflicting status summaries; progress replies report changes only.

## Reuse successful builds on PR retries

After diagnosing a transient failure and confirming the retry is authorized for the current PR head, use `gh run rerun RUN_ID --failed --repo dwojtaszek/zipper`. GitHub reruns failed jobs and their dependents while retaining independent successful jobs on that revision. This avoids rebuilding a passing Linux solution when another job failed.

Use a full rerun when fresh evidence from a passing job is required or its downstream artifacts have expired. A new commit needs its own build because the CLI embeds the source revision.

## SonarCloud

SonarCloud issues are NOT surfaced as GitHub check failures — query them after CI completes on your PR (see [docs/issue-workflow.md](docs/issue-workflow.md)):

```bash
./dev.sh sonar <PR-number>
# Or directly (JSON mode available via --json):
python3 .github/scripts/check-sonar.py <PR-number>
```

Issues ordered: `BLOCKER` → `CRITICAL` → `MAJOR` → `MINOR` → `INFO` (checks `OPEN`, `CONFIRMED`, and `REOPENED` statuses). MINOR and INFO are optional. Fix all BLOCKER, CRITICAL, and MAJOR issues before merge. *When this conflicts with Surgical Changes (e.g., a SonarCloud MAJOR in adjacent untouched code), Surgical Changes wins — add a `/* TODO: SONAR */` comment and file a follow-up issue.*

### Quality gate vs. code issues

The SonarCloud check can fail even with zero code issues. Common non-issue causes:

- **Security hotspots** (e.g., unpinned GitHub Actions) — fix by pinning to full commit SHA: `uses: owner/action@<full-sha> # vN`
- **SonarCloud coverage gate** — SonarCloud's advisory coverage gate status may flag test-only or infra PRs; not a merge blocker if no code issues exist (`check-sonar.py` ignores coverage-only conditions when zero blocking code issues exist). Note: The CI coverage gate in `ci.yml` (Linux `build-and-test` step) strictly enforces 80% total line coverage, 85% total branch coverage, and 50% per-file line coverage (≥20 lines), and a failure there blocks `ci-gate`.

### Fix cycle

1. Fix locally
2. Amend the last commit and force-push **your PR branch** (not `main`): `git commit --amend --no-edit && git push --force-with-lease`
3. Re-check after CI re-runs

## Zipper Runner Tests

The `.zipper-runner/tests` suites (runner CLI, subprocess, and Git-boundary regressions) run in their own `runner-tests` job in [ci.yml](.github/workflows/ci.yml), on an isolated checkout — **not** inside the .NET E2E suite, where a Git-environment failure used to look like a product failure (#1173). They carry their own fixture Git identity via `.zipper-runner/tests/gitenv.py`, so they pass on a machine with no global `user.name`/`user.email`; the job additionally fills a missing identity as a second line of defence for any Git work outside the tests.

```bash
# Empty HOME = no global Git identity, the exact CI failure mode.
HOME=/nonexistent python3 -m unittest discover -s .zipper-runner/tests
```

Adding a new test file to that directory? Do not run it through `tests/test-typesafe-audit.sh` — it will not be picked up there anymore, and the suite is deliberately scoped to the TypeSafe audit tool.

## Release recovery and exact-artifact acceptance

Release allocation/publication is serialized across main, manual stable tags, and recovery runs without cancelling in-progress runs. GitHub may replace a pending run before it starts; it has not reserved an intent or entered publication. Re-dispatch if that source still needs a release. `.github/scripts/release.py` stores its SHA-bound intent in a validated terminal record in the draft release body; release notes are not state. See [docs/cicd.md](docs/cicd.md#4-build-and-test-main--build-and-testyml) for the state transitions.

Re-run an interrupted Build and Test workflow, or dispatch it on main with `source_sha` set to the existing intent's source SHA. Set `release_tag` to the existing intent tag when that source has multiple intents (for example, both main and a manual tag). Recovery requires an existing, unambiguous intent. Recovery matches drafts by the terminal intent's tag, not the mutable draft name, and both release jobs run the controller from the triggering ref (a second checkout at `.controller`), never the controller baked into the historical source SHA — a fixed pipeline can recover a draft its own source commit's controller broke. Every draft update re-sends the intent's `tag_name` and `target_commitish`; if an older pipeline ever detached them (an auto-generated `untagged-…` draft name), a sealed matching draft is re-bound to its intent tag during publication before any upload. Named-tag, public, unsealed, or source-mismatched drift fails closed instead. A sealed intent downloads the original accepted artifacts using immutable artifact IDs and their original `artifact_run`, not mutable names that reruns may reuse. It checks the tag SHA, preserves already uploaded assets, verifies every remote asset by downloading and hashing it, then completes the draft. Only an empty `starter` failed-upload placeholder on that draft may be deleted and re-uploaded. A completed intent does not rebuild or republish. An old main intent can finish but cannot become newest. The publication job generates SLSA build provenance attestations, an SPDX SBOM via Syft, and a standalone SHA-256 checksum manifest (`SHA256SUMS`). Artifact retention is 30 days; after expiry, a sealed intent fails closed if the original accepted bytes are unavailable. Do not delete/reallocate the intent or overwrite its tag/assets to bypass that failure.

Local offline regressions: `python3 -m unittest discover -s tests/ci -v` and `bash tests/test-build-version.sh`. Native acceptance uses an absolute `ZIPPER_EXECUTABLE`, `EXPECTED_VERSION`, and `EXPECTED_SHA` with `tests/test-published-artifact.sh` or `.bat`. Explicit executable overrides never build or fall back to `dotnet run`. The independent metadata reader inspects `Zipper.dll` extracted from the actual single-file bundle; the target CLI runs as the native executable. Linux also runs the checked-in golden scenarios against that same candidate. Windows/macOS acceptance must pass on native CI runners; a Linux cross-publish alone is not evidence of execution there.

## Robot Reviews

After creating a PR — and after every subsequent push — run the review-wait gate:

```bash
bash tests/wait-for-reviews.sh <PR-number> [timeout-minutes]   # default timeout: 20
```

The script waits for CodeRabbit to post a completed current-head review or a skip, then checks unresolved review threads from **every author**, including retired bots. Fix or reply-with-reason on each thread, resolve it, and re-run until exit 0. A silent reviewer produces a warning, not a failure. Codex PR review is retired: no completion-marker parsing, refresh requests, or waits. Codex CLI remains available as a coding agent.

Exit codes are distinct because they mean different things:

| Exit | Meaning | What to do |
|------|---------|------------|
| 0 | Every bot accounted for, no unresolved threads | Proceed |
| 1 | Unresolved review threads | Fix, or reply with a skip reason and resolve |
| 2 | Usage error / missing `gh` or `jq` | Fix the environment |
| 3 | Review state could not be read, or the head changed | Retry; this is environmental, not a verdict |
| 4 | A current-head review is active | Retry later; do not merge or launch a repair mission |

Exit 3 exists to close a false-pass hole: an unreadable thread list used to be read as "zero unresolved threads", which would let a PR merge with its review threads unverified. A caller must never treat exit 3 as either a pass or a review failure.

The script prints a machine-readable contract on stdout: one `REVIEWER-OUTCOME <bot>=<state>` line per reviewer (`reviewed`, `skipped`, `silent`, `skipped-by-policy`, `pending`) and a final `REVIEW-GATE-RESULT unresolved=<n|unknown>` line. The autonomous runner consumes these to track reviewer availability, and passes `WAIT_FOR_REVIEWS_SKIP=<bot>,<bot>` to skip waiting on a reviewer it has already recorded as unavailable. Only `reviewed` is evidence that a reviewer answers, so only `reviewed` clears its record: `skipped-by-policy` is what the gate reports for a reviewer the caller parked, and treating that as "answering again" would delete the park on the very next cycle.

**Remote reviews are optional; required checks are not.** GitHub requires `ci-gate` and conversation resolution; SonarCloud is an additional runner/manual policy check, not a required GitHub status. CodeRabbit can decline reviews or rate-limit itself. Skipping an unavailable reviewer's wait does not waive its unresolved threads.

Caveats:
- A "pass" check status from a review bot can mean "review skipped" (rate limit) — never treat check status as approval.
- Resolving a thread without a reply is prohibited; the thread must carry a fix reference or a skip reason.

An active current-head review is reported as `pending` and returns exit 4 after the wait budget. The runner retries without a repair mission. Active reviews have a persistent 20-minute window per PR, head, and reviewer; abandoned activity becomes `silent`, never `reviewed`. Records live under `STATE_DIR/review-waits`, or local Git metadata for standalone calls; dry runs do not write them. A head change invalidates the gate with exit 3. Temporary skips must name the head; standing repository refusals remain valid. Historical reviews never grant current-head credit.

Use the [single CI watcher](docs/runner-operations.md#ci-monitoring) and its local snapshot for progress updates.

Server-side enforcement: `main` has branch protection with **required conversation resolution** and a **required status check** — GitHub refuses the merge while any review thread is unresolved or the `ci-gate` check is red. `ci-gate` (aggregate job in `pr.yml`) runs on every `pull_request` event, including docs-only PRs where the other jobs are skipped, and fails unless every needed job passes an allowlist. Both `docs-only` and the independent `windows` job must pass. Product PRs require Windows unit success. The shared `ci` workflow must succeed unless `only_docs=true` permits a skip. Runner and CI-script changes still require their shared CI gates. Product PRs run golden scenarios on the accepted Linux binary within the parallel `linux-candidate` job in `ci`. That is an allowlist rather than a blocklist of failure names because GitHub reports results the gate cannot enumerate in advance — `abandoned`, seen on PR #1377 when a caller's reusable workflow was torn down mid-run, is outside the documented `success`/`failure`/`cancelled`/`skipped` set — and a blocklist admits an unanticipated one as a pass. On #1377 that left the required check green while the run's own conclusion was `failure` and its macOS leg never executed a step. The runner's own `_ci_status_from_rollup` reads the whole rollup as an allowlist and did see the cancelled leg, so it would have refused that merge; the required check is what `gh pr merge` and every other consumer trusts. `ci` is the reusable workflow [ci.yml](.github/workflows/ci.yml) — `lint`, `runner-tests`, `version-metadata`, and the three `build-and-test` matrix legs running the full E2E suite — so a red leg inside it still fails the caller job and therefore `ci-gate`. `enforce_admins` is on — no one merges red CI. A PR may edit `pr.yml` and is judged by the version it ships, so the gate cannot defend against a PR that skips its own jobs; human review is the control there.

`ci-gate` is posted on every event that creates a workflow run, but it is not *guaranteed* to be posted: a push can produce no `pull_request` run at all, which leaves the required context permanently missing and the PR unmergeable. Observed on #1340, where a push created no `pull_request` run while `pull_request_target` runs did fire. The runner detects that shape and re-arms the trigger rather than treating it as a code failure — see `.zipper-runner/README.md` (`REQUIRED_STATUS_CONTEXT`). One-time setup (admin):

```bash
gh api -X PUT "repos/dwojtaszek/zipper/branches/main/protection" \
  --input - <<'JSON'
{
  "required_status_checks": {
    "strict": false,
    "checks": [
      { "context": "ci-gate" }
    ]
  },
  "enforce_admins": true,
  "required_pull_request_reviews": null,
  "restrictions": null,
  "required_conversation_resolution": true,
  "allow_force_pushes": false,
  "allow_deletions": false,
  "block_creations": false,
  "lock_branch": false,
  "allow_fork_syncing": false,
  "required_signatures": false,
  "required_linear_history": false
}
JSON
```

Note: `gh pr checks --watch` exits 0 even when checks fail — always pass `--exit-status` (or verify every check's conclusion explicitly) before merging. PR #968–#972 merged with red ubuntu/macos E2E jobs because no checks were required and the watch exit code was trusted without it.

### Issue creation and merge access

Two access rules are repository settings rather than files, so a settings change is invisible in review. Both are recorded here so they can be verified and restored.

**Only `dwojtaszek` may open issues.** This repository is public, so without the setting anyone with a GitHub account could open an issue and inject text into the runner's intake queue. The repository setting `issueCreationPolicy` is `COLLABORATORS_ONLY`, and `dwojtaszek` is the only collaborator:

```bash
gh api graphql -f query='{ repository(owner:"dwojtaszek", name:"zipper"){ issueCreationPolicy } }'
```

The setting blocks issue creation through every entry point (Issues, comments, Discussions, Projects, Copilot) for accounts without write access. It does **not** apply to the workflow token: a GitHub Actions run with `issues: write` can still create issues as `github-actions[bot]`, which is required by the Zip64 nightly and weekly QA reporters. Those are the only two `gh issue create` callers; adding another is a deliberate widening of issue authorship.

**Only `dwojtaszek` may merge to `main`.** `dwojtaszek` is the sole collaborator, holding `admin`, so no other account can push or merge. Branch protection enforces the same rule for the owner's own account: `enforce_admins` is on, so `main` cannot be force-pushed, deleted, or merged red even by an administrator, and required conversation resolution blocks a merge while any review thread is open.

```bash
gh api repos/dwojtaszek/zipper/collaborators --jq '.[] | "\(.login) \(.role_name)"'
```

`restrictions` is `null` in the branch protection payload, so "restrict who can push" is not configured. That is not a gap: it is unavailable on a user-owned repository, and with a single collaborator and `enforce_admins` on, there is no second account it could constrain.

That unavailability is the constraint to respect, not a setting to add later. The push-restrictions API only accepts user restrictions for organization-owned repositories — on this repository it returns `404 Not Found` — so **there is no way to keep the owner-only merge rule while granting a second account write access.** Adding a collaborator therefore ends the rule: the new collaborator could merge any PR once `ci-gate` passes and the threads are resolved, and no branch protection setting can prevent it. Keeping merges owner-only means not adding a second collaborator with write access; if one is needed, the repository must first be transferred to an organization, where `restrictions` becomes available and must name `dwojtaszek`.

## CodeRabbit

Address blocking issues (required). Nitpicks are optional.

**Repository Star Threshold (< 10 stars):** On public repositories with fewer than 10 stars, the CodeRabbit GitHub App skips automatic reviews on PR creation/update (posting an informational skip comment and marking the check skipped). Interactive PRs use in-session autoreview by default. The CLI is opt-in for interactive work and remains part of the runner’s publication workflow. See the [pre-PR review policy](docs/issue-workflow.md#coderabbit-local-pre-pr-review). To trigger a remote GitHub App review on a specific PR, comment `@coderabbitai review` on the PR.

**Stale reviews after force-push:** CodeRabbit and other bots review the commit at push time. After amending and force-pushing, their comments may reference code that no longer exists. Verify comments still apply to current code before acting on them. Skip already-addressed comments — but reply acknowledging them.

## CodeQL

Verified on 2026-11-11 using GitHub's REST API for `dwojtaszek/zipper`:

- `GET /repos/dwojtaszek/zipper/code-scanning/default-setup` reports
  `state: configured`, languages `actions`, `csharp`, `python`, default query
  suite, and weekly schedule. CodeQL uses GitHub default setup in repository
  Settings → Code security; it does not need an in-repo workflow.
- `GET /repos/dwojtaszek/zipper/code-scanning/analyses?per_page=3` returned CodeQL
  analyses on `refs/heads/main` dated 2026-11-11, confirming execution.
- `GET /repos/dwojtaszek/zipper/branches/main/protection` requires only `ci-gate`.
  `GET /repos/dwojtaszek/zipper/rules/branches/main` returned no additional required
  status checks. CodeQL is therefore **not a required merge gate**. Inspect results
  in the repository Security → Code scanning tab; do not describe a CodeQL failure
  as automatically blocking merge.

This records GitHub evidence; no separate external CodeQL enforcement path was
identified.

## TypeSafe Audit

TypeSafe checks (`tools/typesafe-audit/`) are used by [`typesafe-quality-audit.yml`](.github/workflows/typesafe-quality-audit.yml) and [`typesafe-issue-triage.yml`](.github/workflows/typesafe-issue-triage.yml) (plus local offline audit tools under `tools/typesafe-audit/checks/`). **Never blocks merge** — findings, remote outages, rate limits, and low confidence are handled non-destructively.

- **Secret setup:** repository Actions secret `TYPESAFE_API_KEY`. The runner reads it from the process environment only — never `.env`, files, or workflow `vars` (`pull_request_target` is forbidden).
- **Model pinning:** `jev-1.13.0` is pinned in `tools/typesafe-audit/config.json`. Model upgrades require a reviewed PR with an evaluation comparison.
- **Local run (no network):**
  ```bash
  mkdir -p /tmp/tsa-fixtures
  python3 tools/typesafe-audit/record_sample_fixture.py /tmp/tsa-fixtures
  python3 tools/typesafe-audit/runner.py --mode fixture --fixture-dir /tmp/tsa-fixtures \
    --files tools/typesafe-audit/questions/files-sample.list \
    --questions tools/typesafe-audit/questions/example.json \
    --json-out report.json --md-out report.md
  ```
  Exit codes: `0` success/no gated finding, `1` policy finding (only with `--strict`/`blocking`), `2` config/input error, `3` remote service failure.
- **Failure modes:** remote failure (HTTP 429/529/5xx, network) → exit 3, advisory, retryable; input/config error (bad paths, size limits, missing secret) → exit 2; findings → reported in JSON/Markdown/job summary.
- **Standalone offline audit checks (no longer run on PRs or schedules):**
  - **Requirements semantic audit (#956):** `tools/typesafe-audit/checks/requirements/run_check.py` (standalone local/corpus tool; no longer runs on PRs or schedules). Evaluates requirement/doc sections against corpus `tests/typesafe-audit-fixtures/`. Local reproduction:
    ```bash
    python3 tools/typesafe-audit/checks/requirements/record_corpus_fixtures.py /tmp/tsa-fx
    python3 tools/typesafe-audit/checks/requirements/run_check.py \
      --corpus tests/typesafe-audit-fixtures --mode fixture --fixture-dir /tmp/tsa-fx \
      --json-out req.json --md-out req.md
    ```
  - **Semantic traceability audit (#957):** `tools/typesafe-audit/checks/traceability/run_check.py` (standalone local/corpus tool; no longer runs on PRs or schedules). The blocking deterministic reference-integrity check remains `tests/validate-req-traceability.sh --strict`.
  - **Domain language lint:** `tools/typesafe-audit/checks/domain_language/run_check.py` (standalone local/corpus tool; no longer runs in CI).
  - **Architecture seam lint:** `tools/typesafe-audit/checks/architecture/run_check.py` (standalone local/corpus tool; no longer runs on PRs). Evaluates `docs/architecture.md` seam invariants on diffs touching `src/LoadFiles/**` or `docs/architecture.md` (`seam_bypass` and `diagram_stale`).
  - **PR specification compliance check (#958):** `tools/typesafe-audit/checks/pr-spec/run_check.py` (standalone local/corpus tool; no longer runs on PRs). Offline corpus (recorded responses): `tests/typesafe-audit-fixtures/pr-spec/`.
- **Quality prioritization audit (#959) & Issue triage (#960):** See [docs/cicd.md](docs/cicd.md#3-side-checks-parallel-on-pr) for the workflow topology, Stryker shard scopes (`--break-at 50`), quality backlog issue sync (`quality/sync_backlog_issue.py`), and triage label application (`triage/apply_labels.py`). Evaluation corpora live at `tests/typesafe-audit-fixtures/quality/` and `tests/typesafe-audit-fixtures/triage/`.
- **Ownership:** repository maintainers; all third-party actions are pinned to full commit SHAs.

Traceability uses the same configured batch size and maximum-request budget in
both PR and full modes. A mapping-file change can select every requirement; it
must not collapse that scope into one unbounded API request.

Preparation builds a fresh run-local class lookup and reuses source text for
unit and E2E references. Every mapping is still validated before scope selection
and before any API call; ambiguity checks and evidence hashes are unchanged.
No source cache persists between runs. Local three-run preparation benchmark
(257 mappings, Linux, Python 3.14) improved from 24.55 s median to 0.387 s,
with identical complete evidence hashes. This is preparation time, not total
hosted workflow time or API latency.

## factory-droid

Bot infra errors — retry, don't block merge.

## GitHub Advanced Security (Copilot code-scanning agent)

`dynamic/agents/github-advanced-security` ("Code scanning AI findings on PR #N") is GitHub-owned infrastructure, not a repo workflow — it cannot be edited from this repo, so no `concurrency:` group and no retry policy can be added to it, and it re-runs on every `pull_request` event regardless of repo-level cancellation. It is **not** in `ci-gate`'s needs, not in branch protection (required: `ci-gate` only), and not even surfaced in `gh pr checks`. Its failures are Copilot agent runtime flakes (proxy/runtime download, sandbox setup) and, when the monthly Copilot quota is exhausted, `SessionModelError: You have exceeded your monthly quota` — both outside this repository's control. Treat exactly like factory-droid: advisory noise, never a merge blocker, never worth chasing. Do not investigate its logs during PR closeout; if curious, re-run the workflow instead. The only in-repo lever is a repo setting (disable the dynamic agent), which is an admin action, not a PR.

## Retired integrations: Pullfrog, Codex PR review, Tessl

The manual Pullfrog workflow is removed. Observed PR checks failed in its hosted provider's streaming parser, outside repository code. The hosted GitHub App can still post checks until repository access is removed in [GitHub installed applications](https://github.com/settings/installations) or its dashboard. Its legacy check remains explicitly advisory in the runner so residual hosted failures cannot trigger repair missions.

Disable automatic Codex reviews for this repository in Codex settings. Removing the runner's requests does not change that hosted setting. Do not remove Codex CLI credentials or the runner coding-agent plugin.

Tessl has no tracked packages or populated project rules. The repository no longer loads its empty host rules. Global Tessl installations and other projects are untouched; an ignored local editor MCP declaration is not repository configuration and must be removed separately if no longer wanted. Do not delete shared provider secrets: other workflows may use them.

## Goldens

Regenerate with:

```bash
# publish/ is created by the publish step below; it is gitignored
dotnet publish src/Zipper.csproj -c Release -r linux-x64 --self-contained true -o ./publish/linux-x64
ZIPPER_CLI=$(pwd)/publish/linux-x64/Zipper bash tests/goldens/run-goldens.sh --capture
```

## Dependency Update Policy

All dependency version bumps must observe a **minimum 3-day waiting period** after the upstream release before merging. This applies to both Dependabot and manual dependency updates.

Rationale: new package releases occasionally introduce breaking changes or regressions that are caught within the first few days. Delaying adoption by 3 days reduces the risk of integrating unstable dependencies.

Implementation:
- Dependabot configuration enforces cooldown where supported (`cooldown.default-days: 3` in `.github/dependabot.yml`).
- `.zipper-runner` deterministically verifies upstream publication age (NuGet package registration timestamp; GitHub Actions release `published_at` timestamp) and blocks auto-merge until at least 3 days old. Grouped updates are checked individually — a newly published member blocks the group. Unverifiable upstream releases (e.g. actions without releases) fail closed.
- Security updates may bypass the 3-day cooldown only via explicit, auditable recorded authorization (e.g. `pr-<N>-security-exception.json` in state or merge maintainer approval review with an `authorize-security` directive).
  - The bypass requires an `APPROVED` review from a merge maintainer on the exact current head. The `security` label does **not** authorize it: GitHub applies that label automatically to Dependabot security-update PRs, so it cannot state intent.
  - The directive must be a line of its own: `authorize-security`, or `authorize-security:` followed by a reason (`authorize-security: CVE-2026-0001`). The token must be the first thing on the line and only a colon may follow it, so a sentence that mentions, quotes, or negates the token does not authorize the bypass — including `authorize-security should not be used here`, which a start-of-line check alone would accept. Write the reason above the directive if you need to explain it.
- Reviewers should verify the NuGet/GitHub release date before approving a dependency PR.
