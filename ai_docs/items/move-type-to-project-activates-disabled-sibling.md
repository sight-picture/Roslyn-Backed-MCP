# move-type-to-project-activates-disabled-sibling — Keep disabled siblings inactive when moving a type

**row:** `move-type-to-project-activates-disabled-sibling` · **pri:** `Medium` · **size:** `M` · **verified:** `32ea454ac03cc0df40a93116b2305983a5122ad1`

## Anchors

- `src/RoslynMcp.Roslyn/Helpers/MovedDeclarationFileWriter.cs:130` — surrounding directives travel with the moved member.
- `src/RoslynMcp.Roslyn/Services/CrossProjectRefactoringService.cs` — move preview.

## Acceptance

- [ ] With `#if !DST class Helper {}` before the moved type, a destination head without `DST` refuses or moves only the intended type, with no raw internal error.
- [ ] A destination where the block stays disabled is still accepted.

## Evidence

- Trigger: the source defines a symbol that a destination head lacks. Harm: the move adds `Helper` to the destination and removes its text from the source, or fails with a generic error. P2, L2, origin pre-existing, I-row I5. Probed on an earlier 5.x build during planning.

## Notes

2026-12-24, after PR #2441: case (1) (destination head without `DST`, `#if !DST class Helper {}` before the moved type) still ends in a raw `InvalidOperationException`; the probe was repeated on the PR branch and `MovedDeclarationFileWriter.cs:232` still requires a single type-like or namespace member. Related (L3, from review, not probed): a switched-on disabled global statement can now store a token when the destination is an `Exe` without warnings-as-errors.
