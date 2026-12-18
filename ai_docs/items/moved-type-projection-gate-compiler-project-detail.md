# moved-type-projection-gate-compiler-project-detail — Redact caller project and file names from MovedTypeProjectionGate compiler refusals

**row:** `moved-type-projection-gate-compiler-project-detail` · **pri:** `Medium` · **size:** `S` · **verified:** `9b003261bd5856ff5bc227734d3a7a817df1f488`

## Anchors

- `src/RoslynMcp.Roslyn/Helpers/MovedTypeProjectionGate.cs:27-38`
- `tests/RoslynMcp.Tests/MovedTypeDestinationCollisionIntegrationTests.cs`

## Acceptance

- [ ] `MovedTypeProjectionGate.ValidateAsync` omits caller project names and file names from `PublicInvalidOperationException` while preserving compiler diagnostic IDs and guidance.
- [ ] Failing-before/passing-after test verifies sensitive project/file names do not leak in public compiler refusals.

## Evidence

- Observed in `src/RoslynMcp.Roslyn/Helpers/MovedTypeProjectionGate.cs:27-38` during `receiving-language-gate` planning: sibling of `interface-preview-compiler-project-detail` formatting `"{group.Key} ({files}: {ids})"` in `PublicInvalidOperationException`. Impact: P2, Reach: L1, Origin: pre-existing.
