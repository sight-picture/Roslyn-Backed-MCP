---
category: Fixed
---

- **Fixed:** Restore-staleness and missing-assets detection (`workspace_load` / `workspace_status`) now evaluate active MSBuild `PackageReference` and `PackageVersion` items (including conditions, imports, property expansions, multi-target inner TFMs, and central package management settings) instead of scanning raw XML. Closes `restore-drift-inactive-package-reference-conditions`.
