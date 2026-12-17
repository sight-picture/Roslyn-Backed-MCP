---
category: Fixed
---

- **Fixed:** `workspace_load` and `workspace_reload` now strip unresolved analyzer references in memory without writing `.csproj` files to disk, preventing false `isStale: true` states after reload.
