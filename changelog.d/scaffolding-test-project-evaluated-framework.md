---
category: Fixed
---

- **Fixed:** `testFramework=auto` in the three test-scaffolding tools now uses the framework the project actually references, including imported package references and MSBuild conditions, instead of reading only the `.csproj` and defaulting to MSTest.
