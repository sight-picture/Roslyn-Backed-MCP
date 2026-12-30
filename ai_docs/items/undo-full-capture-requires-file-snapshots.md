# undo-full-capture-requires-file-snapshots — Delete the solution-diff undo restore path

**row:** `undo-full-capture-requires-file-snapshots` · **pri:** `Medium` · **size:** `M` · **verified:** `0417d49ad80dad80d209612d04143ef05671255f`

## Anchors

- `src/RoslynMcp.Roslyn/Services/UndoService.cs` (`Publish`, `RevertFromSolutionSnapshotAsync` and its phase helpers)
- `src/RoslynMcp.Roslyn/Services/RefactoringService.cs:503`
- `tests/RoslynMcp.Tests/UndoServiceTests.cs`

## Acceptance

- [ ] First establish what RefactoringService publishes when an apply changes no document and no project reference (`hasFileChanges` false).
- [ ] A Full undo capture that carries a Solution and no file snapshots is refused at Publish; red-first test.
- [ ] RevertFromSolutionSnapshotAsync, its helpers and the solution-only test captures are deleted or rewritten.
- [ ] Do not land before additional and analyzer-config documents are captured as file images (apply-paths-skip-additional-documents, additional-document-writes-skip-preview-and-undo).

## Evidence

- Seven same-mechanism fixes, five between 2026-11-10 and 2026-12-07 (#2056, #2082, #2140, #2181, #2304; earlier #84, #1181).
- Production reach is narrow: composite, project mutation, editorconfig and text edits publish file snapshots; only RefactoringService can publish a Solution without them, when an apply has no file effect. Not reproduced. I-row: refactor, operator asked for the row.
- Stops the solution-path trickle only: fixes since 2026-12-07 are in the file-snapshot and reload paths.
- Would close as obsolete: undo-disk-walk-bom-and-physical-path-guard-shape, undo-tests-uncommitted-disk-drift-snapshots-audit.
