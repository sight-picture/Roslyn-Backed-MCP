# move-type-drops-disabled-using-from-source — Keep a disabled conditional `using` in the source file when its first type moves

**row:** `move-type-drops-disabled-using-from-source` · **pri:** `Medium` · **size:** `S` · **verified:** `5e17a24be08aa6ff1d0aa5735131df3406ad7089`

## Anchors

- `src/RoslynMcp.Roslyn/Helpers/MovedDeclarationFileWriter.cs`

## Acceptance

- [ ] Source `#if DEBUG` / `using System.Diagnostics;` / `#endif` followed by two types, DEBUG undefined: removing the first type keeps the guarded `using` in the retained file; the test fails first.

## Evidence

- Reach L1 (conditional imports), P1 (the retained file loses the import in the other configuration). Origin: pre-existing; `SyntaxNode.RemoveNode(..., KeepDirectives)` drops disabled text in the removed node's trivia, in 5.3.0 and now.
- Observed 2026-12-10: `RemoveDeclaration` on that source returned a file with neither the `using` nor the directives.
