---
category: Fixed
---

- **Fixed:** `workspace_fork_apply` restores the fork into the package folders the source was restored with, instead of the default NuGet cache. Folders recorded in the source's `project.assets.json` files are read before the copy; one restore runs when every project records the same folder, otherwise projects restore in dependency order with `--no-dependencies`. A folder inside the source tree is redirected to the same place inside the fork. An unreadable source assets file, or restore contexts that record different folders in one assets file, now refuse the fork before anything is copied. `test_run` restore and the automatic restore on load no longer refuse a graph that references a project without an assets location.
