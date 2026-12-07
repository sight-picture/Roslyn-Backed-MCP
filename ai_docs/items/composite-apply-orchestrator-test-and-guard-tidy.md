# composite-apply-orchestrator-test-and-guard-tidy — Tidy ApplyComposite_UnadmittedSession persistent rows

**row:** `composite-apply-orchestrator-test-and-guard-tidy` · **pri:** `Low` · **size:** `S`

## Anchors

- `tests/RoslynMcp.Tests/CompositeApplyOrchestratorTests.cs`
- `src/RoslynMcp.Roslyn/Services/CompositeApplyOrchestrator.cs`

## Acceptance

- [ ] The vacuous `withUndoService` rows and stale doc comment are fixed, and a decision is recorded on whether the `ContainsWorkspace` guard moves pre-claim.

## Evidence

- Row text from PR 2006 follow-up filing. Detail file added 2026-12-05 because the lint requires one for a code-touching row; the premise was not re-derived.
