# Raw Collections implementation handoff

Every implementing agent must read this file before edits. Work only in `.worktrees/raw-collection-principle` on `docs/raw-collection-principle`. Run commands from that worktree root. Use one writer at a time. Check `git status -sb` and `git log -5 --oneline` before resuming. Keep unrelated work intact. Record the proof, limitations and next action here with each small local commit. Do not rely on files in /tmp for continuity.

## Scope

[Parent #1831](https://github.com/dwojtaszek/zipper/issues/1831) defines M0–M4. Read the live owning issue with `gh issue view NUMBER --json body`. Start with #1848, #1832 and #1843. Keep feasibility code separate from production until M0 passes. Respect #1857 independent scoring and #1858 dependency gates. #1847 is optional. No CLI, Load File, Audit File or Production Set changes yet.

## Checkpoints

- Base 0179a958. The existing architecture principle is a proposal pending approval. The separate dispatch decision has explicit approval in #1848. Prior research results are in the tickets. Reproduce them before treating them as passing release evidence.
- 11d0ffdf established the handoff. DocsDriftTests passed 23/23. ADR-0011 now records the approved #1848 boundary. Keep the module count unchanged until #1835 lands.
- Next, reproduce paired PST readback in tests/raw-pst. Continue with the remaining #1848 checks before integration.
