---
category: Maintenance
---

- **Maintenance:** The nested dependency-inversion MCP test now restores its added project before `workspace_load` and asserts `restoreRequired=false`, instead of depending on the best-effort load-time restore.
