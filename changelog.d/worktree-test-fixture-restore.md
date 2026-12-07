---
category: Maintenance
---

- **Maintenance:** Restore `RoslynMcp.ShardDiscoveryFixtures` in `eng/prepare-test-fixtures.ps1` and lock the behavior with a contract test so fresh worktrees and planner parity tests get `project.assets.json`. Closes `worktree-test-fixture-restore`.