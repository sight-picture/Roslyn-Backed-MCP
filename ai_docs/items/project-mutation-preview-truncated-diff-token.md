# project-mutation-preview-truncated-diff-token — Refuse project-mutation previews whose diff is truncated

**row:** `project-mutation-preview-truncated-diff-token` · **pri:** `Medium` · **size:** `S`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ProjectMutationService.cs:647`

## Acceptance

- [ ] A truncated project-mutation preview is refused at apply unless `force: true` (operator decision 2026-12-25); a test that fails on current code covers it.

## Evidence

- Reach L2, origin pre-existing, P2 (I5). Trigger: a project file change whose unified diff exceeds the per-file cap. Harm: the token applies content the review did not show. Same mechanism as `composite-preview-complete-review-remaining-producers`; found by reading in its plan review, not reproduced. A refusal on stable tools follows the empty-token plus guidance shape.

## Notes

Parked 2026-12-25. The complete fix covers move, delete and large-refactor previews over 64 KiB, on stable tools with no force parameter. Choice: A accept the refusals; B add a force parameter (recommended); C leave.
