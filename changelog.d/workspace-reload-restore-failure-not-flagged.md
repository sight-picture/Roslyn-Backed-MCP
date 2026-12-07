---
category: Fixed
---

- **Fixed:** Workspace load/reload sets `restoreRequired` when the active `project.assets.json` records NuGet restore error logs (for example NU1201), so `restoreHint` and auto-restore routing engage after a failed restore. Closes `workspace-reload-restore-failure-not-flagged`.