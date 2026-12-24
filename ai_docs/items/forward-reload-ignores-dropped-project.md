# forward-reload-ignores-dropped-project — Fail a forward or compensation reload that drops a project

**row:** `forward-reload-ignores-dropped-project` · **pri:** `Medium` · **size:** `M` · **verified:** `e393f8420e3a6673385faee8688520920bef5bce`

## Anchors

- `src/RoslynMcp.Roslyn/Services/CompositeApplyOrchestrator.cs:229`
- `src/RoslynMcp.Roslyn/Services/ProjectMutationService.cs:587`
- `src/RoslynMcp.Roslyn/Services/DocumentSetPersistenceService.cs:864`

## Acceptance

- A forward or compensation reload that loses a project which was loaded before the apply does not report a synchronized success.

## Evidence

- Reach L2, origin pre-existing, P2 (I5). Trigger: a project file is unreadable or malformed during the post-apply reload. Harm: the workspace stays degraded with isStale false. Found by reading while fixing `revert-reload-locked-project-reports-success`; not reproduced.
