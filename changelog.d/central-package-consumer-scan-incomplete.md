---
category: Fixed
---

- **Fixed:** the central-package consumer search behind `remove_central_package_version_preview` and `migrate_package_preview` no longer misses project files in hidden or system files and directories, or skips unreadable directories silently. Files and directories it cannot read are named in `warnings`, and `migrate_package_preview` then keeps the old central version. Link loops no longer fail the call, and the search honors cancellation.
