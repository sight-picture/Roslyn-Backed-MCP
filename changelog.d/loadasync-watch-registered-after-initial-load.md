---
category: Fixed
---

- **Fixed:** `workspace_load` starts watching files before it reads them, so an edit made while the load is running is no longer missed. The new workspace then reports `isStale: true` with `staleReason: "external-edit"` and the next workspace call reloads it. (`loadasync-watch-registered-after-initial-load`)
