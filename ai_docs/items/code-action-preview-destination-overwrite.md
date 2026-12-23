# code-action-preview-destination-overwrite — Refuse occupied destinations for provider-added documents

**row:** `code-action-preview-destination-overwrite` · **pri:** `Medium` · **size:** `M` · **verified:** `8c967ddba4d461bb3e481433583adbbf001373d8`

## Anchors

- `src/RoslynMcp.Roslyn/Services/CodeActionService.cs:181`
- `src/RoslynMcp.Roslyn/Services/DocumentSetPersistenceService.cs:310`

## Acceptance

- [ ] A code action that adds a document at an occupied path is refused before a token is stored, or apply refuses to overwrite.
- [ ] `RefactoringService.cs` (~611, ~823) and `FixAllService.cs` (~306) are checked for the same document-add path.

## Evidence

- Pre-existing, severity P0 (file overwrite), reach L3, origin pre-existing (I5). Source reading only; not reproduced. Found while planning #2405.
