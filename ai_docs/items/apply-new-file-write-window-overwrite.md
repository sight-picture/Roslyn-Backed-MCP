# apply-new-file-write-window-overwrite — Create added documents without overwriting

**row:** `apply-new-file-write-window-overwrite` · **pri:** `Medium` · **size:** `M` · **verified:** `e8bff1bdf19378bf50c01d1a477e58eff780536d`

## Anchors

- `src/RoslynMcp.Roslyn/Services/DocumentSetPersistenceService.cs` — `PersistAddedDocumentsAsync`.
- `src/RoslynMcp.Roslyn/Services/RefactoringService.cs` — `AddsDocumentAtOccupiedPath` call site.

## Acceptance

- [ ] A file created at the destination between the check and the write survives apply and rollback.
- [ ] A failed exclusive create marks the path foreign before read-back.

## Evidence

- Trigger: another writer creates the destination in the window. Harm: apply overwrites it. P0, L3, pre-existing, I5. Source reading only.
