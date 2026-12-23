# split-service-di-staging-hygiene — Tidy split-service DI staging

**row:** `split-service-di-staging-hygiene` · **pri:** `Low` · **size:** `S`

## Anchors

- `src/RoslynMcp.Roslyn/Services/SymbolRefactorService.cs`
- `tests/RoslynMcp.Tests/CompositeSplitServiceDiPreviewTests.cs`

## Acceptance

- [ ] Path comparisons use FileSystemPath.Comparer: claimedPartitionFiles and the source/workspace destination checks in SymbolRefactorService (~:400, ~:1345, ~:1355), and the test helper PathsEqual.

## Evidence

- Cold implementation review of the split-compose PR, follow-up 1 and 3; plan sketches.

## Notes

2026-12-16: PR #2360 delivered the other two items: no mutations.Single remains, and inserted registration lines follow the file line ending (LineBreakFor). Newlines in new partition files belong to synthesized-syntax-platform-newline.

2026-12-23: acceptance conflicts with PR 2409. claimedPartitionFiles (SymbolRefactorService.cs:406) stays OrdinalIgnoreCase on every platform on purpose: Foo and foo would declare the facade field _foo twice (CS0102). Do not switch it to FileSystemPath.Comparer. PR 2409 already made the source-file check use FileSystemPath.Comparison and the existing-file check DestinationFileCollision. Remaining delta: test helper PathsEqual (CompositeSplitServiceDiPreviewTests.cs:1722) still ignores case.
