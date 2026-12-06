# composite-claimed-write-set-solution-containment — Contain claimed composite write set to the solution

**row:** `composite-claimed-write-set-solution-containment` · **pri:** `Medium` · **size:** `M`

## Anchors

- `src/RoslynMcp.Host.Stdio/Tools/ToolDispatch.cs:458` — `AdmitClaimedWriteSetAsync`, the admission check that validates sanctioned roots only.

## Acceptance

- [ ] A claimed composite write-set path outside the receiving solution is refused before the claim move, with a specific refusal.
- [ ] A test covers an in-solution path (admitted) and an out-of-solution path (refused).

## Evidence

- Row text (PR 2006 follow-up): ADR 0032 path identity; admission checks sanctioned roots only. Detail file added 2026-12-05 because the row is code-touching and the lint requires one; premise not re-derived here.
