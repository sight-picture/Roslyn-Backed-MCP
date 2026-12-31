# move-file-linked-source-departed-path — Keep other owners building when a linked source is moved or deleted

**row:** `move-file-linked-source-departed-path` · **pri:** `Medium` · **size:** `M` · **verified:** `ede86ab2942c7ad622d02fdb8522c6436f90c733`

## Anchors

- `src/RoslynMcp.Roslyn/Services/FileOperationService.cs:170`
- `src/RoslynMcp.Roslyn/Services/DocumentSetPersistenceService.cs:379`

## Acceptance

- [ ] move_file and delete_file on a source another project includes either keep every owner building or return a classified refusal; red-first test.

## Evidence

- Reproduced for move_file (plan review): A owns A/Types.cs, B links it; move to A/Sub/Types.cs applies; B fails `CS2001 Source file A/Types.cs could not be found`.
- delete_file: same shape by reading, not run.
- P2, reach L2, origin pre-existing, I5.

## Notes

NOT VERIFIED (2026-12-31): move_type_to_project and the cross-project interface routes on a linked source were not checked for other owners keeping the type.
