# move-type-linked-item-from-import-left-behind — Handle Compile items not written literally in the project file

**row:** `move-type-linked-item-from-import-left-behind` · **pri:** `Medium` · **size:** `S` · **verified:** `be5b30ccdf5de43f9501329c71fc40735f873496`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ProjectReferenceMutationRenderer.cs:179`
- `tests/RoslynMcp.Tests/CrossProjectRefactoringIntegrationTests.cs`

## Acceptance

- [ ] A source file included by a `Compile` item from an imported file or a property, and emptied by the move, is refused or the item is handled; red-first test.

## Evidence

- Trigger -> harm: item defined outside the project file -> the file is deleted, the item stays, build fails (CS2001). The renderer removes only literal `Compile` elements of the project document and reports nothing when none matches.
- P2, reach L2, origin pre-existing, I5. By source read at be5b30cc; not reproduced.
