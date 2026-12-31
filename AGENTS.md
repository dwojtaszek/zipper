# Zipper

- **Build & test:** `./dev.sh` or `dotnet test src/Zipper.Tests/Zipper.Tests.csproj`
- **Review rubric:** [REVIEW.md](REVIEW.md)
<!-- ratchet: advice -->
- **Worktrees:** Interactive sessions use a non-`issue-*` worktree (`.worktrees/<slug>`).
- **Mechanical gates** (enforced in CI/tests, not prose): `ArchitectureTests`, `ArchitectureNamingTests`, `DocsDriftTests`, `EditorConfigTests`, `AgentTextPolicyTests`, `ZIP001`, `.ratchet/checks.yaml`, `tests/validate-req-traceability.sh`, `tests/validate-e2e-parity.sh --strict`, and `tools/typesafe-audit/checks/requirements/prechecks.py`.
- **Irreducible judgment calls:**
  - Use canonical domain terms from [UBIQUITOUS_LANGUAGE.md](UBIQUITOUS_LANGUAGE.md).
  - Keep `REQ-XXX` / `FR-XXX` IDs immutable; get human approval before deviating from [docs/architecture.md](docs/architecture.md).
  - Capture a seeded golden manifest before refactoring Load File, Audit File, or Production Set output paths.

## Raw Collections implementation

Before working on #1831 or its follow-ups, read [RAW-HANDOFF.tmp.md](RAW-HANDOFF.tmp.md). Use the single worktree named there. Update the handoff and commit each verified checkpoint locally. Remove this temporary instruction and the file together when the feature is complete.
