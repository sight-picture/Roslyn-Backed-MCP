---
category: Fixed
---

- **Fixed:** `evaluate_msbuild_property`, `evaluate_msbuild_items`, and `get_msbuild_properties` now bind MSBuild evaluation and cache identity to the loaded project's workspace global properties and inner-build `TargetFramework`, and evict failed MSBuild project loads from cache so repaired project files can be re-evaluated at the same workspace version. Closes `msbuild-evaluation-caches-failed-project-load` and `msbuild-evaluation-project-context-cache`.
