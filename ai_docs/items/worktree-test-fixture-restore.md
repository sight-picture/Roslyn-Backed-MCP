# worktree-test-fixture-restore — Planner_AdapterCatalogParity fails in a fresh worktree

**row:** `worktree-test-fixture-restore` · **pri:** `Low` · **size:** `S`

## Anchors

- `tests/RoslynMcp.Tests/TestShardPlanContractTests.cs`
- `eng/prepare-test-fixtures.ps1`

## Acceptance

- [ ] `Planner_AdapterCatalogParity` passes in a fresh worktree: the `RoslynMcp.ShardDiscoveryFixtures` restore (NETSDK1004, missing `project.assets.json`) happens in the test or in the fixture-preparation script.

## Evidence

- Row text from PR 2006 follow-up filing. Detail file added 2026-12-05 because the lint requires one for a code-touching row; the premise was not re-derived.
