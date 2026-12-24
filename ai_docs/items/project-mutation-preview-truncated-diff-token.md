# project-mutation-preview-truncated-diff-token — Refuse project-mutation previews whose diff is truncated

**row:** `project-mutation-preview-truncated-diff-token` · **pri:** `Medium` · **size:** `S` · **verified:** `e393f8420e3a6673385faee8688520920bef5bce`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ProjectMutationService.cs:647`

## Acceptance

- A project-mutation preview issues no token when its diff cannot show every write.

## Evidence

- Reach L2, origin pre-existing, P2 (I5). Trigger: a project file change whose unified diff exceeds the per-file cap. Harm: the token applies content the review did not show. Same mechanism as `composite-preview-complete-review-remaining-producers`; found by reading in its plan review, not reproduced. A refusal on stable tools follows the empty-token plus guidance shape.
