# move-type-internal-dependency-rebinding — Refuse a move that rebinds an internal dependency

**row:** `move-type-internal-dependency-rebinding` · **pri:** `Medium` · **size:** `S` · **verified:** `be5b30ccdf5de43f9501329c71fc40735f873496`

## Anchors

- `src/RoslynMcp.Roslyn/Services/CrossProjectRefactoringService.cs:587`
- `tests/RoslynMcp.Tests/CrossProjectRefactoringIntegrationTests.cs`

## Acceptance

- [ ] Moving a type that uses an inaccessible source type, into a project with its own different type of the same name, is refused; red-first test.
- [ ] A destination polyfill of an internal source type keeps working (the case the current exemption protects).

## Evidence

- Trigger -> harm: internal source type plus a same-named destination type -> the moved code silently binds the other type. `FindUnresolvedSourceTypesAsync` skips the refusal when the source definition is not reachable from the destination assembly.
- P2, reach L2, origin pre-existing, I5. Cold review of PR #2365; confirmed by source read at be5b30cc.
