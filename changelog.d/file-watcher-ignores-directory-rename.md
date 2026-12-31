---
category: Fixed
---

- **Fixed:** Renaming a directory of sources under the workspace root, or moving one into or out of it, now marks the workspace stale (reason `external-edit`). Previously it was reported fresh and kept the old files. A directory without tracked files still marks nothing. (`file-watcher-ignores-directory-rename`)
