---
category: Fixed
---

- **Fixed:** `get_nuget_dependencies` now resolves central package management policy (`ManagePackageVersionsCentrally`, `CentralPackageVersionOverrideEnabled`, `VersionOverride`, and `PackageVersion` items) from the project's active evaluated MSBuild context rather than a raw XML read of a single `Directory.Packages.props`. Closes `central-package-query-evaluated-policy`.
