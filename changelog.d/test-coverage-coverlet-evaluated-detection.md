---
category: Fixed
---

- **Fixed:** `test_coverage` now decides whether a test project references `coverlet.collector` from its evaluated `PackageReference` items instead of searching the project file text. A collector inherited from `Directory.Build.props` is no longer reported as `CoverletMissing`, and a commented-out or condition-false reference no longer counts. (`test-coverage-coverlet-evaluated-detection`)
