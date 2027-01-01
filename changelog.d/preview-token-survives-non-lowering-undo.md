---
category: Fixed
---

- **Undo now always revokes outstanding preview tokens.** `revert_last_apply` and `revert_apply_by_sequence` could rewrite files without lowering the workspace version (a partial restore, foreign file changes, or a failed recovery reload). A preview token taken after the reverted apply stayed redeemable and could write the undone content back. Any undo that reaches its restore now revokes the workspace's held preview tokens first; applying one returns the existing stale-token refusal. Re-issue the preview.
