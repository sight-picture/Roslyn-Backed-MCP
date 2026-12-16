# move-type-destination-links-source-refused — Allow a move when the destination links the source file

**row:** `move-type-destination-links-source-refused` · **pri:** `Low` · **size:** `M` · **verified:** `be5b30ccdf5de43f9501329c71fc40735f873496`

## Anchors

- `src/RoslynMcp.Roslyn/Helpers/MovedTypeDestinationIdentity.cs:71`
- `src/RoslynMcp.Roslyn/Services/CrossProjectRefactoringService.cs:623`
- `tests/RoslynMcp.Tests/CrossProjectRefactoringIntegrationTests.cs`

## Acceptance

- [ ] A destination that links the source file, moving with the same namespace, gets a preview that compiles; a real duplicate type is still refused. Red-first test.

## Evidence

- Trigger -> harm: destination links the source file -> refused "already contains a type", although the move removes that copy. A user-written original declaration always counts as persisting.
- P2, reach L2, origin pre-existing, I5. Seen during PR #2365.
