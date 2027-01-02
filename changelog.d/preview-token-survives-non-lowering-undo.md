---
category: Fixed
---

- **Fixed:** an undo no longer leaves a preview token able to write the undone content back. `revert_last_apply` and `revert_apply_by_sequence` could rewrite files without lowering the workspace version (a partial restore, foreign file changes, or a failed recovery reload); any undo that reaches its restore now revokes the workspace's held preview tokens first, and applying one returns the existing stale-token refusal. `apply_composite` also refuses a preview that creates a file when another of its targets already holds the planned content, which an undo can produce. Re-issue the preview.
