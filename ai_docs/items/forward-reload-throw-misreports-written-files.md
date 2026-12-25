# forward-reload-throw-misreports-written-files — Report written files when the post-apply reload throws

**row:** `forward-reload-throw-misreports-written-files` · **pri:** `Medium` · **size:** `M` · **verified:** `b402c906866e2e82e2c8c234bde5e5719cab1ad2`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ProjectMutationService.cs`
- `src/RoslynMcp.Roslyn/Services/CompositeApplyOrchestrator.cs`

## Acceptance

- [ ] Report written files when the post-apply reload throws; a test that fails on current code covers it.

## Evidence

- Reach, priority, origin: P2, L2, pre-existing.
- Code reading, PR 2448 plan; not reproduced.
