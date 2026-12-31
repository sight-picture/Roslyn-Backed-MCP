# new-file-routes-drop-conditional-guard — Keep the enclosing #if on files extract_type and split_service create

**row:** `new-file-routes-drop-conditional-guard` · **pri:** `Medium` · **size:** `M` · **verified:** `ede86ab2942c7ad622d02fdb8522c6436f90c733` · **deps:** `split-class-new-part-drops-enclosing-conditional`

## Anchors

- `src/RoslynMcp.Roslyn/Services/TypeExtractionService.cs:1216`
- `src/RoslynMcp.Roslyn/Services/SymbolRefactorService.cs:505`

## Acceptance

- [ ] Extracting from or splitting a type wrapped in `#if X` compiles with and without X; red-first test per route.
- [ ] Decide whether a generated interface file should carry the guard (guarding a public interface can break unguarded consumers).

## Evidence

- By reading (bulk plan 2026-12-31), not reproduced. P2, reach L2, origin pre-existing, I5.
