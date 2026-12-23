---
category: Fixed
---

- **Fixed:** `apply_text_edit` and `apply_multi_file_edit` with `verify=true` compiled only the edited document's own project, so an edit that broke a dependent project or another project linking the same file was reported `clean` and `autoRevertOnError` did not roll it back. Verify now compiles the whole solution whenever more than one project can be affected, and `Verification.ProjectFilter` is `null` in that case. A `verify=true` compile cut off by the request timeout (or a client cancellation) was read as a complete result and could report `clean`, keeping a broken edit. The call now fails instead of returning a result (a timeout surfaces as the `Timeout` error). Cut off during the pre-edit compile, nothing is written. Cut off after the edit, `autoRevertOnError=true` rolls the edit back (bounded by `ROSLYNMCP_APPLY_REVERT_TIMEOUT_SECONDS`; a failed rollback is logged); with `false` the edit stays on disk, so call `revert_last_apply` to remove it.
