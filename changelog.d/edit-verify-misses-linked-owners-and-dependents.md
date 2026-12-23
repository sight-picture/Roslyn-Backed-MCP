---
category: Fixed
---

- **Fixed:** `apply_text_edit` and `apply_multi_file_edit` with `verify=true` compiled only the edited document's own project, so an edit that broke a dependent project or another project linking the same file was reported `clean` and `autoRevertOnError` did not roll it back. Verify now compiles the whole solution whenever more than one project can be affected, and `Verification.ProjectFilter` is `null` in that case.
