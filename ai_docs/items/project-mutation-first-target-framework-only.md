# project-mutation-first-target-framework-only — Consider every reference and target framework in package add and remove

**row:** `project-mutation-first-target-framework-only` · **pri:** `Medium` · **size:** `S` · **verified:** `b402c906866e2e82e2c8c234bde5e5719cab1ad2`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ProjectMutationService.cs`

## Acceptance

- [ ] Consider every reference and target framework in package add and remove; a test that fails on current code covers it.

## Evidence

- Reach, priority, origin: P2, L2, pre-existing.
- Code reading, central-package plan.

## Notes

2026-12-25: same first-match mechanism in `remove_project_reference_preview`: it removes only the first matching `ProjectReference` (`src/RoslynMcp.Roslyn/Services/ProjectMutationService.cs:183`). Code reading; not run.
