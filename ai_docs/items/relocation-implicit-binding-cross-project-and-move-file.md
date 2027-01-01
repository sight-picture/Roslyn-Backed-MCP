# relocation-implicit-binding-cross-project-and-move-file — Keep bindings in cross-project moves and move_file namespace updates

**row:** `relocation-implicit-binding-cross-project-and-move-file` · **pri:** `Medium` · **size:** `M` · **verified:** `24f07ddac36f7766c6d34a349a850ad8d4c1e0b8` · **deps:** `relocation-preserve-ambient-declaration-bindings`

## Anchors

- `src/RoslynMcp.Roslyn/Services/CrossProjectRefactoringService.cs:101`
- `src/RoslynMcp.Roslyn/Services/FileOperationService.cs:156`
- `src/RoslynMcp.Roslyn/Services/FileOperationService.cs:286`

## Acceptance

- [ ] move_type_to_project, cross-project interface extraction and dependency inversion preserve each bound symbol of the moved declaration, including implicit bindings, or refuse.
- [ ] move_file_preview with updateNamespace does the same; it is a stable tool, so a refusal uses existing response fields (ADR 0043), not a new throw.

## Evidence

- Trigger -> harm: the destination namespace holds a same-named type or extension -> the moved code binds the decoy with no compile error.
- P2, reach L2, origin pre-existing, I5. Code reading on 24f07dda; interface and inversion routes NOT VERIFIED.
