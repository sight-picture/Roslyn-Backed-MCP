# dead-code-remove-empty-files-deletes-global-usings — Keep files whose global using directives still apply

**row:** `dead-code-remove-empty-files-deletes-global-usings` · **pri:** `Medium` · **size:** `M` · **verified:** `bae0f4e6467cde7738fde2560f6296a3b44f2084`

## Anchors

- `src/RoslynMcp.Roslyn/Helpers/NamespaceMemberClassifier.cs:92-99` — `HasRemainingContent` keeps a file only for attributes, non-namespace members or disabled text; `global using` directives count as removable. Its three callers (see Evidence) get the fix through this helper.
- `src/RoslynMcp.Host.Stdio/Tools/DeadCodeTools.cs:28,34` — the `removeEmptyFiles` description says files holding only using directives are deleted.
- `tests/RoslynMcp.Tests/NamespaceMemberClassifierTests.cs`
- `tests/RoslynMcp.Tests/DeadCodeRemainingContentTests.cs`

## Acceptance

- [ ] A file whose only remaining content is one or more `global using` directives (namespace, static or alias) is kept by `remove_dead_code_preview` with `removeEmptyFiles=true`, and by the move and relocation source-removal paths; red-first test where a dependent file stops compiling on the current code.
- [ ] Files left with only non-global `using`/`extern alias` directives are still deleted (existing behavior kept).
- [ ] The `removeEmptyFiles` description names global using directives as content that keeps a file, within the description length cap; the surface-catalog drift gate passes.

## Evidence

- Trigger -> harm: dead-code removal (or a type move) empties a file that also declares `global using X;` -> the file is deleted with the directive -> every other file in the project that relied on the global import fails to compile after apply.
- Source re-derive at bae0f4e6: `HasRemainingContent` checks `CompilationUnitSyntax.AttributeLists`, non-namespace `MemberDeclarationSyntax` and `DisabledTextTrivia` only (`NamespaceMemberClassifier.cs:94-98`); `UsingDirectiveSyntax.GlobalKeyword` is never consulted. Callers that delete on false: `DeadCodeService.cs:89` (`removeEmptyFiles`), `CrossProjectRefactoringService.cs:116` (`move_type_to_project` source removal), `NamespaceRelocationService.cs:372` (relocation source removal). Source evidence only; no regression run.
- P2, L2 (a type plus global usings in one file is uncommon but valid), pre-existing. Found during the K2 plan review of PR #2291, which tightened the description only.
