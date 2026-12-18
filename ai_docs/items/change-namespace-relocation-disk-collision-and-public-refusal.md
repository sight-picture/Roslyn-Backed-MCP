# change-namespace-relocation-disk-collision-and-public-refusal — Check on-disk destination collisions and throw PublicInvalidOperationException in namespace relocation

**row:** `change-namespace-relocation-disk-collision-and-public-refusal` · **pri:** `Medium` · **size:** `S` · **verified:** `9b003261bd5856ff5bc227734d3a7a817df1f488`

## Anchors

- `src/RoslynMcp.Roslyn/Services/NamespaceRelocationService.cs:108-117`
- `tests/RoslynMcp.Tests/NamespaceRelocationTests.cs`

## Acceptance

- [ ] `NamespaceRelocationService.PreviewChangeTypeNamespaceAsync` checks both workspace documents and on-disk files via `DestinationFileCollision.ThrowIfOccupied` (using `FileSystemPath.Comparer`) and throws `PublicInvalidOperationException`.
- [ ] Failing-before/passing-after regression tests verify on-disk collision refusal and public error surfacing.

## Evidence

- Observed in `src/RoslynMcp.Roslyn/Services/NamespaceRelocationService.cs:108-117` during `services-bulk-s2` planning: checks workspace documents only with hardcoded `OrdinalIgnoreCase` and throws plain `InvalidOperationException`. Impact: P2, Reach: L2, Origin: pre-existing.
