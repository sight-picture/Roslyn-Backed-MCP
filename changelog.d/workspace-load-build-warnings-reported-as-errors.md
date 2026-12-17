---
category: Fixed
---

- **Fixed:** Report unpromoted MSBuild `<Warning>` diagnostics raised during workspace load as `Warning` instead of `Error` (preserving `isReady: true` and retained-fork admission), while keeping MSBuild errors and promoted warnings (`MSBuildTreatWarningsAsErrors`, `WarningsAsErrors`, `MSBuildWarningsAsErrors`) as `Error`. Closes `workspace-load-build-warnings-reported-as-errors`.
