---
category: Fixed
---

- **Fixed:** redeeming a solution preview whose new file's destination is occupied on disk or in the workspace, including a file created after the preview, now writes nothing; before, the existing file was overwritten. `apply_code_action` and the other `*_apply` routes for these previews return `success:false`; `apply_with_verify` returns `status:"apply_failed"` with `error` and an empty `appliedFiles`. `workspace_fork_apply` is unchanged: it replays into its fork copy without this check. Choose an unused destination and preview again. Closes `code-action-preview-destination-overwrite`.
