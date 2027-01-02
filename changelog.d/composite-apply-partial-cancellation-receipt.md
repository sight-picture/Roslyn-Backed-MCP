---
category: Fixed
---

- **Fixed:** A canceled or failed apply (`apply_composite`, text edits, refactoring applies and project mutations) now lists in `workspace_changes` the files it left changed, so a caller that stopped listening can still find them. Composite outputs published before a failed create phase are listed and left on disk: that entry carries no undo, so `revert_apply_by_sequence` refuses it and `revert_last_apply` still targets the previous apply without deleting them. Failed edit, recovery and project-mutation entries can be reverted by `revert_apply_by_sequence`, and can block the revert of an earlier apply that touched the same files. A path missing from the list is not proof that it is unchanged.
