# preview-gates-skip-linked-owner-projects — Compile linked owner projects in the extract preview gates

**row:** `preview-gates-skip-linked-owner-projects` · **pri:** `Medium` · **size:** `M` · **verified:** `32ea454ac03cc0df40a93116b2305983a5122ad1`

## Anchors

- `src/RoslynMcp.Roslyn/Helpers/ExtractMethodSafety.cs:451` — only `changedProject` is passed to the diagnostic delta.
- `src/RoslynMcp.Roslyn/Helpers/SharedExpressionProjectionVerifier.cs:46` — same for the shared-expression gate.
- `src/RoslynMcp.Roslyn/Services/BulkRefactoringService.cs` — already propagates linked owners for verification; reuse that, no second mechanism.

## Acceptance

- [ ] A rewrite that compiles in the edited project and fails in a second project linking the file is refused by both previews.

## Evidence

- Trigger: the edited file is linked into a second project with different symbols or references. Harm: apply breaks that project. P2, L2, origin pre-existing, I-row I5. By reading, not reproduced.
