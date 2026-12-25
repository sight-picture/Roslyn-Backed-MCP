---
category: Fixed
---

- **Fixed:** `workspace_drift_check` (and the `drift` section of `workspace_support_bundle`) compares file content instead of write times: it now reports added source, project, props, targets, solution and `.editorconfig` files under the workspace root, removed or changed project, props, targets, solution and `.editorconfig` files, and content changes that keep an older write time, and no longer reports files that were only touched.
