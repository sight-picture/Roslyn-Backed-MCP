# move-type-to-project-activates-disabled-sibling — Keep disabled siblings inactive when moving a type

**row:** `move-type-to-project-activates-disabled-sibling` · **pri:** `Medium` · **size:** `M` · **verified:** `32ea454ac03cc0df40a93116b2305983a5122ad1` · **deps:** `move-type-to-project-receiving-language-gate`

## Anchors

- `src/RoslynMcp.Roslyn/Helpers/MovedDeclarationFileWriter.cs:130` — surrounding directives travel with the moved member.
- `src/RoslynMcp.Roslyn/Services/CrossProjectRefactoringService.cs` — move preview.

## Acceptance

- [ ] With `#if !DST class Helper {}` before the moved type, a destination head without `DST` refuses or moves only the intended type, with no raw internal error.
- [ ] A destination where the block stays disabled is still accepted.

## Evidence

- Trigger: the source defines a symbol that a destination head lacks. Harm: the move adds `Helper` to the destination and removes its text from the source, or fails with a generic error. P2, L2, origin pre-existing, I-row I5. Probed on an earlier 5.x build during planning.
