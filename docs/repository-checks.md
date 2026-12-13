# Repository rule inventory

Scope includes the recurring developer and agent instructions in [AGENTS.md](../AGENTS.md), [Claude guidance](../CLAUDE.md), [agent workflow](agent-workflow.md), [PR workflow](issue-workflow.md), [review standards](agent-review-standards.md), [review guidelines](code-review-guidelines.md), [issue selection](issue-selection.md), [contributing](contributing.md) and [CI](../CI.md). Rows group instructions by the evidence needed. A check covers only the assertion in its column. Use its result once and focus review on the last column.

## Code, requirements and tests

| Instruction | Mechanical evidence | Remaining review or gap |
|---|---|---|
| Preserve requirement IDs | The PR classifier job runs [prechecks.py](../tools/typesafe-audit/checks/requirements/prechecks.py) against the PR base, including docs-only changes. Removal of a defined REQ, REQ_E, FR or FR_E identifier fails. | Check for changed meaning, reuse and duplicate definitions. An unchanged ID can conceal a rewritten contract. |
| Map active requirements | [Strict traceability](../tests/validate-req-traceability.sh) checks mappings, references and exemptions. | Decide whether each assertion actually proves the requirement. A mapping does not prove execution. |
| Keep documentation and CLI synchronized | DocsDriftTests, CLI help tests and [parity](../tests/validate-e2e-parity.sh) check their respective contracts. | Check terminology, affected documents and language-specific assertions. Only human review can approve the documented trivial-change exception. |
| Keep the architecture and output stable | [Architecture tests](../src/Zipper.Tests/ArchitectureTests.cs), ZIP001 and [goldens](../tests/goldens/scenarios.tsv) cover dependencies, the Load File seam and seeded byte comparisons. | Obtain approval for architectural deviations, update diagrams and capture the pre-refactor baseline. Check semantic correctness independently. |
| Respect coding and safety rules | Compiler diagnostics, Roslyn analyzers, EditorConfigTests, formatting, ShellCheck, Ruff, diff complexity and [Ratchet](../.ratchet/checks.yaml) cover banned constructs, suppression patterns, headers and configured limits. | Review algorithmic complexity, ownership, allocations, intent and exceptions. A syntax check cannot prove bounded resource use. |
| Keep tests identifiable and effective | [ArchitectureNamingTests](../src/Zipper.Tests/ArchitectureNamingTests.cs) checks class suffixes and property method conventions. PropertyTestConventionsTests, Ratchet and the Linux property gate cover generators, static skips and distinct passing properties. | Review scenario descriptions, replacement coverage, surviving mutants and skipped results. #1638 tracks reconciliation of required runtime evidence. |
| Keep paired runners executable | Strict parity checks every extracted invocation target before applying platform parity exemptions. It also checks inline cases, paired registrations, batch entry points and child error guards. | Dynamic commands and equivalent assertions need native execution. A passing registration check cannot prove that a script ran. |
| Model concurrent protocols | [Everystate](../specs/formal/run-formal-checks.sh) requires both configs for each model, normal exit 0 and mutant exit 12. | Decide when a new model is needed and compare transitions with the implementation, including interrupted operations. |
| Verify deliveries independently | Existing [Conformance verifier](../tests/conformance/verify-conformance.py), archive readers, published acceptance and TypeSafe mutation checks consume their own evidence. | Check independence, consumer coverage and intentional corruption. #1637 and #1641 track verifier false positives and additional controls. |

## Delivery and operations

| Instruction | Mechanical evidence | Remaining review or gap |
|---|---|---|
| Select eligible work | [Runner](../.zipper-runner/runner.py) orders by tier, priority and number, checks recognized body blockers, active ownership and trust. Advisory #1562 checks use the same snapshot and ordering. | Review comments, phase criteria, conflicting specifications and handoffs. Missing snapshot entries cannot distinguish closed issues from invalid numbers. |
| Run applicable checks | [Change scope](../.github/scripts/change-scope.py), dev.sh, hooks and CI select jobs. The PR gate evaluates job outcomes. | Confirm scope and any unavailable checks. Keep release and native verification appropriate to the requested delivery. |
| Resolve review and deployment gates | watch-pr.py, wait-for-reviews.sh, SonarCloud and the runner check job status, threads, head identity and deployment state. | Judge findings, permissions, review exceptions and release notes. A skipped reviewer supplies no approval. |
| Protect shared work | Runner locks, isolated worktrees, injection markers and [maintenance controls](runner-operations.md) constrain concurrent automation. | Confirm explicit authority, uncommitted work, ownership and irreversible actions before proceeding. |

## Applying the inventory

For each new recurring instruction, give its existing checker a valid example and a failing counterexample. Demonstrate repair. Where a rule relies on external state, report incomplete evidence separately from failure. Keep the decision advisory if its inputs cannot establish the outcome.

For a new test, state the escaping defect, nearest assertion, chosen layer and added work. For example, CancellationTests covers cleanup with a token. The existing DAT and OPT subprocess test checks OS signal handling and exit 130 with zero extra launches. See the [E2E admission rule](contributing.md#e2e-admission-rule).

Run `bash tests/validate-e2e-parity.sh --strict` to enforce target existence locally. The developer workflow uses strict mode. Calling the parity script directly without a flag reports drift without blocking. Run `python3 tools/typesafe-audit/checks/requirements/prechecks.py origin/main` from the repository root to compare the current checkout with a known base. Use `./dev.sh --dry-run` to inspect affected checks.

### Required execution evidence

The [reusable CI workflow](../.github/workflows/ci.yml) runs [execution_evidence.py](../.github/scripts/execution_evidence.py) in the producing job. Each check reports expected, executed, skipped and missing identities to the step summary. Failure, missing evidence and unexplained skips block the job.

| Producing scope | Required evidence |
|---|---|
| Documentation-only PR | The existing PR gate permits the heavy jobs to skip. No execution claim. |
| Linux coverage job | Match the property inventory to JUnit outcomes. A failure wins over a duplicate pass. |
| Linux PR and full native runs | Reconcile inline case numbers and completed standalone scripts with the corresponding parity inventory. Windows uses the batch inventory and macOS uses the shell inventory on full runs. |
| Linux Conformance verification | Match successful independent verification to the CLI suite registry and unittest outcomes to discovered verifier tests. |
| Archive reader matrix | The optional 7-Zip adapter may explicitly report unavailable. The parent suite remains required. |

The Windows PR smoke subset, unregistered helper calls and individual assertions within standalone scripts have unknown identity coverage here. Their own exit checks remain in force. Runner events are local to the job. No additional Zipper invocation is required.
