# new-file-routes-drop-conditional-guard — Keep the enclosing #if on files split_service creates

**row:** `new-file-routes-drop-conditional-guard` · **pri:** `Medium` · **size:** `M`

## Anchors

- `src/RoslynMcp.Roslyn/Services/SymbolRefactorService.cs:505`

## Acceptance

- [ ] Splitting a service wrapped in `#if X` compiles with and without X; red-first test.
- [ ] Decide whether a generated interface file should carry the guard (guarding a public interface can break unguarded consumers).

## Evidence

- By reading (bulk plan 2026-12-31), not reproduced. P2, reach L2, origin pre-existing, I5.
- The extract_type half shipped in PR 2560.
