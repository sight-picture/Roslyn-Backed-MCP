---
category: Fixed
---

- **Fixed:** `workspace_reload autoRestore=true` and `workspace_load` no longer leave `restoreRequired=true` (and the `restore-needed` readiness verdict) after a successful restore when the csproj spells a version differently from the range NuGet writes to `project.assets.json` (`13.0` vs `[13.0.0, )`, `[9.0,10.0)` vs `[9.0.0, 10.0.0)`, build metadata, four-part zero revisions). Versions are compared in NuGet's canonical form; a real version difference still reports drift. Closes #2334.
