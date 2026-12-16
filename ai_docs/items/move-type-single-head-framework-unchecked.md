# move-type-single-head-framework-unchecked — Check framework compatibility for a single-target destination

**row:** `move-type-single-head-framework-unchecked` · **pri:** `Medium` · **size:** `S` · **verified:** `be5b30ccdf5de43f9501329c71fc40735f873496`

## Anchors

- `src/RoslynMcp.Roslyn/Services/CrossProjectRefactoringService.cs:429`
- `tests/RoslynMcp.Tests/CrossProjectRefactoringIntegrationTests.cs`

## Acceptance

- [ ] Source `net8.0`, destination `net10.0` only: the preview refuses with a named reason; red-first test. Same for the project edges added by `EnsureSignatureReferencesAsync`.

## Evidence

- Trigger -> harm: single-target incompatible dependency -> `CompatibleHead` returns it unchecked, a preview is offered and the build fails after apply.
- P2, reach L2, origin pre-existing, I5. By source read at be5b30cc; not reproduced (the in-memory compile gate may refuse some shapes).
