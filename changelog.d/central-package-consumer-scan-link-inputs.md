---
category: Added
---

- **Added:** `remove_central_package_version_preview` and `migrate_package_preview` now accept a tree that holds a link loop, a dangling link, or an unreadable or locked project file. The calls previously failed; they now return a preview, with a warning for each path that could not be searched.
