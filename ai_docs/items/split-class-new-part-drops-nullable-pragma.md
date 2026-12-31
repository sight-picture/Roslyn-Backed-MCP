# split-class-new-part-drops-nullable-pragma — Carry preceding #nullable and #pragma warning state to the file split_class creates

**row:** `split-class-new-part-drops-nullable-pragma` · **pri:** `Medium` · **size:** `M` · **verified:** `ede86ab2942c7ad622d02fdb8522c6436f90c733`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ClassSplitOrchestrator.cs`
- `src/RoslynMcp.Roslyn/Helpers/MovedDeclarationFileWriter.cs`

## Acceptance

- [ ] Splitting a type below `#nullable disable` or `#pragma warning disable` keeps the same diagnostics for the moved members; red-first test.

## Evidence

- By reading (bulk implementer 2026-12-31), not reproduced. P2, reach L2, origin pre-existing, I5.
