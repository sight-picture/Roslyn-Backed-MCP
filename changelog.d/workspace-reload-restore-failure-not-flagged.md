---
category: Fixed
---

- **Fixed:** Workspace load/reload sets `restoreRequired` when the active `project.assets.json` records a NuGet restore error (for example NU1201), so `restoreHint` and auto-restore routing engage after a failed restore. A restore or package-signing warning escalated to an error does not set it. Closes `workspace-reload-restore-failure-not-flagged`.
