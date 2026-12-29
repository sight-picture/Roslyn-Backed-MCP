# split-service-facade-breaks-direct-construction — Keep direct construction compiling

**row:** `split-service-facade-breaks-direct-construction` · **pri:** `Medium` · **size:** `S` · **verified:** `b815dd9bdb02314d13ff8c428408f0f13df7a61c`

## Anchors

- `src/RoslynMcp.Roslyn/Services/SymbolRefactorService.cs:1440`
- `tests/RoslynMcp.Tests/CompositeSplitServiceDiPreviewTests.cs`

## Acceptance

- [ ] A source `new Svc(...)` caller (including retained factories) still compiles after the split, or the preview refuses and names it.

## Evidence

- P1, L2, pre-existing, by source read only (not run). Trigger: the facade constructor changes to take partitions; harm: direct callers stop compiling.
