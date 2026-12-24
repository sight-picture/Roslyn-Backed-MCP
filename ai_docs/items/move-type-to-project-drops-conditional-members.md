# move-type-to-project-drops-conditional-members — Keep conditional members active when moving a type

**row:** `move-type-to-project-drops-conditional-members` · **pri:** `Medium` · **size:** `M` · **verified:** `f45968955835e274198140aeebccec47e9ec31c1` · **deps:** `move-type-to-project-receiving-language-gate`

## Anchors

- `src/RoslynMcp.Roslyn/Services/CrossProjectRefactoringService.cs:39` — `PreviewMoveTypeToProjectAsync`; no member-level activation check.
- `src/RoslynMcp.Roslyn/Services/CrossProjectRefactoringService.cs:109` — the moved file is built from the whole declaration.

## Acceptance

- [ ] Moving a type with an `#if X` member into a destination without X refuses before storing a token; red-first test.
- [ ] A destination that defines X, and a member disabled in both projects, still preview.

## Evidence

- Trigger: the source defines a symbol a destination head lacks and a member of the moved type depends on it. Harm: apply removes the member from the build without an error when nothing references it. P2, L2, origin pre-existing, I-row I5. By reading, not reproduced.
- The receiving-language gate row checks the moved declaration, not its members.
