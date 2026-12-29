# split-service-copy-namespace-scoped-usings — Copy namespace-scoped usings into split_service_with_di partition files

**row:** `split-service-copy-namespace-scoped-usings` · **pri:** `Medium` · **size:** `M` · **deps:** `split-service-forward-ref-out-in-arguments`

## Anchors

- `src/RoslynMcp.Roslyn/Services/SymbolRefactorService.cs:417`
- `src/RoslynMcp.Roslyn/Services/SymbolRefactorService.cs:768`
- `src/RoslynMcp.Roslyn/Services/ClassSplitOrchestrator.cs:125-140`
- `tests/RoslynMcp.Tests/CompositeSplitServiceDiPreviewTests.cs`
- `tests/RoslynMcp.Tests/ClassSplitReceivingNamespaceIntegrationTests.cs`

## Acceptance

- [ ] Generated service partitions and class partials retain the namespace-scoped usings needed to preserve moved member binding. Preserve scope and ordering of aliases and ordinary imports.
- [ ] Public preview, apply and reload retain the original binding for a moved member using a namespace-scoped alias or import in each split route.

## Evidence

- Cold review of `split-service-with-di-facade-drops-sibling-types` (2026-09-25, finding 6; 2026-09-25 ctor-injection-precision review). Pre-existing on `main`: `BuildPartitionFile` (`SymbolRefactorService.cs:768`) emits only moved methods plus instance fields; `BuildForwardingMethod` (`:1254`) builds forwarding stubs. The defects are visible (non-compiling previews), not silent, hence Medium.

## Context

- Split child of `split-service-with-di-refuse-unsupported-method-shapes` (plan 20261001T034545Z; one regression shape each). Siblings share `SymbolRefactorService.cs` and `tests/RoslynMcp.Tests/CompositeSplitServiceDiPreviewTests.cs`, so they are chained by `deps`. Each ships independently: a refusal or a correct forward, never a half-supported shape.

## Notes

2026-12-29, after PR 2500/2501 (ownership split): re-derive before planning. The facade keeps its constructor and creates its partitions; coupled groups are refused; a compile and binding gate refuses shapes whose output would not compile. Anchors and the deferred-composition notes above predate this. Remaining here: specific reasons or correct forwarding for the refused shapes (signatures, ref/out/in), namespace-scoped using preservation including the class-split route, and record/this/struct-copy support (identity).
