---
category: Fixed
---

- **Fixed:** Undo no longer reports success when the workspace reload or the workspace version restore fails during the revert. `revert_last_apply`, `revert_apply_by_sequence` and the automatic rollbacks of `apply_with_verify`, `apply_text_edit` and `apply_multi_file_edit` now return their existing failure result and keep the undo target, so retrying the revert completes the synchronization. (`undo-reload-failure-reports-success`)
