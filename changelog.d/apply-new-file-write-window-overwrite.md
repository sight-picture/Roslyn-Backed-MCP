---
category: Fixed
---

- **Fixed:** Applying a preview that adds a file (for example `apply_code_action` or `create_file_apply`) no longer overwrites a file that another writer creates at that destination after the occupancy check. The apply now returns its existing failure result, leaves that file, and rolls back its own writes. (`apply-new-file-write-window-overwrite`)
