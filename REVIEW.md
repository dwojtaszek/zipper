# Review Instructions

Failure in this repo means silent data corruption, broken byte-for-byte parity in Load Files / Audit Files / Production Sets, path-traversal or archive-safety regressions, or bypassing the `composer → serializer → emitter` architecture seam (`docs/architecture.md`). Those are always **Important**.

- Every claim about behavior must cite `file:line` evidence from the diff or codebase.
- If a bug is part of a pattern, call out every affected site so all instances get fixed together.
- When `src/LoadFiles/`, `src/ArchiveTests/`, or CLI flags change, check:
  - canonical terminology (`UBIQUITOUS_LANGUAGE.md`) and immutable `REQ-XXX` / `FR-XXX` IDs (`Requirements.md`),
  - `composer → serializer → emitter` seam (EDRM-XML carve-out only; ADR-0006, ADR-0007),
  - E2E/doc parity (`README.md`, `tests/run-tests.sh`, `tests/run-tests.bat`) when user-facing behavior changes.
- Skip lockfiles (`packages.lock.json`), generated artifacts, and anything CI already enforces (formatting, analyzers, link checks, test execution).
- Style and naming are a **Nit**. Report five of those at most.
