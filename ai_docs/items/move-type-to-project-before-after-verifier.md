# move-type-to-project-before-after-verifier — Verify a moved type before storing the preview

**row:** `move-type-to-project-before-after-verifier` · **pri:** `Medium` · **size:** `M` · **verified:** `0417d49ad80dad80d209612d04143ef05671255f`

## Anchors

- `src/RoslynMcp.Roslyn/Services/CrossProjectRefactoringService.cs:199` — beside the `MovedTypeProjectionGate.ValidateAsync` call.
- `src/RoslynMcp.Roslyn/Helpers/MovedTypeProjectionGate.cs`
- `tests/RoslynMcp.Tests/CrossProjectRefactoringIntegrationTests.cs`

## Acceptance

- [ ] One helper compares, per compilation head, the active declarations in the moved text and the type each consumer reference binds to, before and after, and refuses on any difference.
- [ ] Parameterized red-first cases: conditional member compiled out, disabled sibling switched on, consumer reference rebound to a same-named type.
- [ ] No rewrite of PreviewMoveTypeToProjectAsync.
- [ ] Close or narrow move-type-to-project-drops-conditional-members and the token-stored half of move-type-to-project-activates-disabled-sibling.

## Evidence

- Six same-family fixes in about six weeks (#2116, #2121, #2375, #2441 and parts of #2354, #2365), latest #2441 on 2026-12-24.
- Today the compile gate holds only "no new compiler error"; activity is checked only for the type identifier (IsCompiledOutAsync) and binding only case by case (FindUnresolvedSourceTypesAsync).
- A verifier turns a wrong preview into a refusal; it does not perform repairs. It does not address the false-refusal rows. The tool is experimental.
