---
category: Fixed
---

- **Fixed:** `workspace_load` no longer reports a NuGet restore warning (for example NU1903, a vulnerable package) as a workspace error that makes `isReady` false. It is a `Warning` when the project's `project.assets.json` records that message as a warning; one escalated by `TreatWarningsAsErrors`, `WarningsAsErrors`, `MSBuildTreatWarningsAsErrors` or `MSBuildWarningsAsErrors` stays an `Error`.
