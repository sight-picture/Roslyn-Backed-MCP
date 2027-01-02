---
category: Fixed
---

- **Fixed:** `apply_text_edit`, `apply_multi_file_edit`, `add_pragma_suppression` and `pragma_scope_widen` now report the outcome the file holds when the second disk write fails: an edit already on disk is reported as applied with its diff, and an edit that left the file unchanged adds no `workspace_changes` entry and no longer displaces the previous undo target. Batch undo and ledger descriptions now count the files they cover. The `apply_multi_file_edit` description no longer calls the batch atomic.
