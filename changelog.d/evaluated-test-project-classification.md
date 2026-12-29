---
category: Fixed
---

- **Fixed:** `IsTestProject` now follows MSBuild evaluation of the loaded target framework and global properties, so imports and conditions count; `excludeTestProjects`, test discovery and the test reference map follow it, and `test_run` and `test_coverage` also run projects that are test projects only through imports while still accepting authored ones. A restored project that sets `IsTestProject=false` now reports `false`, unless it references TUnit; an unnamed `test_run` can cover more test projects than before.
