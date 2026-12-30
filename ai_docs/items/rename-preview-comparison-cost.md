# rename-preview-comparison-cost — Speed up the rename behaviour comparison

**row:** `rename-preview-comparison-cost` · **pri:** `Medium` · **size:** `M` · **verified:** `a1018bd4fdcb9f57691dbcbb9ddfa4ab85685cc3`

## Anchors

- `src/RoslynMcp.Roslyn/Services/RenameBehaviorVerification.cs:28` (`CompareAsync`), `:67` (first emit of both solutions)
- `src/RoslynMcp.Roslyn/Services/RefactoringService.cs:211`

## Acceptance

- [ ] rename_preview of SymbolLocator on RoslynMcp.slnx stays at or under 30 s on a loaded host, default GC, first call after load and warm.
- [ ] The set of refused behaviour changes does not shrink; no change needing a major version.

## Evidence

- I5: P2, L2. PR 2510 added a compiled-code comparison to rename_preview.
- SymbolLocator, 106 files, default (workstation) GC, shared 24-thread host: warm 18.9-26.8 s, first call 39-42 s. Before (a30a00ce): warm 1.8-4 s, first 13-20 s. Earlier runs of the same speed work reached 37 s warm on a saturated host.
- A slower preview can now hit a client request timeout, or run out of memory under a small managed-heap limit, where it succeeded before.
- Cause: every affected project is compiled twice (about 8.5 GB allocated per preview before the decode cache).
- `DOTNET_gcServer=1` about halves warm time but failed 3-4 of 5 previews under a 2 GB heap limit, so it stays opt-in (operator decision 2026-12-30).
- Measured no gain: concurrentBuild off, bounded emit parallelism, parallel image reads on the fast path, declarations overlapping compile. Untried: reusing the original side across previews.
