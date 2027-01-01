---
category: Fixed
---

- **Fixed:** `apply_project_mutation` now refuses, writing nothing, when the project or `Directory.Packages.props` file changed or was deleted after the preview (an outside edit, or an earlier apply of this server), instead of overwriting that change and reporting success. The refusal is `success: false` with the file name in `error`; the preview token stays redeemable if the previewed bytes are restored. Migration: preview again after each apply that wrote the same file (ADR 0057 amendment).
