# revert-reload-locked-project-reports-success — Do not report a revert as successful over a project that failed to reload

**row:** `revert-reload-locked-project-reports-success` · **pri:** `Medium` · **size:** `S`

## Anchors

- `src/RoslynMcp.Roslyn/Services/UndoService.cs:609-621`
- `tests/RoslynMcp.Tests/UndoIntegrationTests.cs`

## Acceptance

- [ ] With `SampleLib.csproj` held locked during `revert_last_apply`, the call does not return `reverted: true` over a project reloaded with 0 documents, and the undo target stays retryable.
- [ ] Red-first test.

## Evidence

- Probed 2026-12-23 on base and on the PR 2413 head: the reload succeeds with `SampleLib` at 0 documents, `targetFrameworks: unknown`, a `WORKSPACE_FAILURE` diagnostic and `isStale: false`; `revert_last_apply` returns `reverted: true`. P2, reach L2, origin pre-existing (I5).

## Context

- Repro: load `SampleSolution.slnx` (fresh copy), `apply_text_edit` on `SampleLib/Dog.cs`, open `SampleLib/SampleLib.csproj` with an exclusive lock, call `revert_last_apply`, then `workspace_status` verbose.
- Anchor is the reload call on the undo path; the degraded-load classification may belong to the workspace load path.
