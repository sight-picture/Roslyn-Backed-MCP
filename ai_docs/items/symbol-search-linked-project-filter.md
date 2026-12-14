# symbol-search-linked-project-filter — Filter linked symbol search results by declaring project

**row:** `symbol-search-linked-project-filter` · **pri:** `Low` · **size:** `S` · **verified:** `ce0292cbc16cf4ba0f5976fed6153b39c3ff0e4c`

## Anchors

- `src/RoslynMcp.Roslyn/Services/SymbolSearchService.cs:194-201`
- `tests/RoslynMcp.Tests/SymbolSearchPaginationTests.cs`

## Acceptance

- [ ] Compile one linked file in sibling projects with different preprocessor symbols. Both filtered directions must exclude declarations owned only by the sibling. Preserve unfiltered eligibility, limits and metadata filtering across both passes.

## Evidence

- L2 pre-existing P2 I5. At 3c090085, ResolveAllowedProjectPaths lines 66–79 admits the shared path for either project. TryAddSymbol checks that path, so a B-only conditional declaration can appear under A. Address before cross-assembly deduplication exposes both owners for the same spelling.
