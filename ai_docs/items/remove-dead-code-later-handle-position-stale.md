# remove-dead-code-later-handle-position-stale — A later handle in the same file fails to resolve after an earlier removal

**row:** `remove-dead-code-later-handle-position-stale` · **pri:** `Low` · **size:** `M` · **verified:** `db33120ea228aed2a3c4de934e9dda1b90de3cc1`

## Anchors

- `src/RoslynMcp.Roslyn/Services/DeadCodeService.cs:42`
- `src/RoslynMcp.Roslyn/Helpers/SymbolHandleSerializer.cs:111`
- `tests/RoslynMcp.Tests/DeadCodeIntegrationTests.cs`

## Acceptance

- [ ] One `remove_dead_code_preview` call with two member handles in one file (and two variables of one field declaration) previews both removals in either order; red-first test.

## Evidence

- Trigger -> harm: handles are resolved against the already-edited solution, and non-type handles locate by the original line and column -> the call fails with `Symbol handle could not be resolved`.
- Call path by source read, not reproduced. Fail-closed (no wrong deletion: display name must match). P2, reach L1, origin pre-existing, I5.
