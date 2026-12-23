---
category: Fixed
---

- **Fixed:** preview applies (`apply_code_action`, `code_fix_apply`, `fix_all_apply`, the other `*_apply` tools and `apply_with_verify`) now return `success:false` and write nothing when a new file's destination is occupied on disk or in the workspace, including a file created after the preview; before, the existing file was overwritten. Choose an unused destination and preview again. Closes `code-action-preview-destination-overwrite`.
