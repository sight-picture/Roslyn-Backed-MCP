---
category: Fixed
---

- **Fixed:** `nuget_vulnerability_scan` no longer returns a stale cached result after a change to a `Directory.Packages.props` above the loaded directory or to the NuGet lock file of a project outside it, and no longer caches a result when those inputs cannot be read.
