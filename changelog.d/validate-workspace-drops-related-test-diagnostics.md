---
category: Fixed
---

- **Fixed:** `validate_workspace`, `validate_recent_git_changes` and `workspace_fork_apply` no longer report `clean` over a partial related-test set: a failed reference sweep, a skipped test project, or an executed filter capped at 50 tests now yields the new `overallStatus` value `test-discovery-incomplete`, which must be treated as not passing. Above the cap, pass `workspace_fork_apply` a `testFilter`, or run `validate_*` with `runTests=false` and then `test_run`. Closes `validate-workspace-drops-related-test-diagnostics`.
