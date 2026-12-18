---
category: Fixed
---

- **Fixed:** `DocumentSetPersistenceService.PersistAsync` and `RefactoringService` rebase now refuse added, changed, and removed documents with a `null` or whitespace `FilePath` (returning `ApplyResultDto` `success: false` with zero disk or workspace side effects instead of silently skipping or restoring an old path). Closes `persistence-null-filepath-silent-skip`.
