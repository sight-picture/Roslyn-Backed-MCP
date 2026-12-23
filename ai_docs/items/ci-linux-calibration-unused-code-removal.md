# ci-linux-calibration-unused-code-removal — Remove the unused Linux calibration code

**row:** `ci-linux-calibration-unused-code-removal` · **pri:** `Medium` · **size:** `M` · **verified:** `f3d9baddf6ee8a3fdb03d07bdbed1caceaed70c5` · **deps:** `ci-shard-duration-profile-hosted`

## Anchors

- `eng/resolve-linux-shard-build-times.ps1` — no caller since the workflow stopped calibrating.
- `eng/verify-release.ps1` — parameters `-CalibrateLinuxShardBuild` and `-ShardBuildSeconds` and their branches; no caller.
- `eng/get-test-shard-plan.ps1` — parameter `-ShardBuildSeconds`, the build-time offsets and the log-space scoring branch; no caller.
- `tests/RoslynMcp.Tests/LinuxShardBuildTimesContractTests.cs` — tests only the unused resolver.
- `tests/RoslynMcp.Tests/TestShardPlanContractTests.cs` — build-time cases (`Planner_InvalidBuildTimes_FailClosedAsync` and the weighted-plan case).
- `tests/RoslynMcp.Tests/VerifyReleaseChildScriptTests.cs` — the fake planner still declares `ShardBuildSeconds`.

## Acceptance

- [ ] Five green first-attempt code runs after the workflow change are measured: slowest Linux leg per run and the equal partition hash across the Linux legs of each run are recorded in `ai_docs/references/ci-topology-decision-log.md`.
- [ ] If no Linux leg exceeded 25 minutes: the resolver script, the two verifier parameters, the planner parameter with its scoring branch, and the tests that cover only them are deleted in one PR; `rg -n "ShardBuildSeconds|CalibrateLinuxShardBuild|resolve-linux-shard-build-times"` finds nothing outside history files.
- [ ] If a Linux leg exceeded 25 minutes: the row stops and reports to the operator with the measurements; nothing is deleted.
- [ ] `CI_POLICY.md` § Cross-leg independence and `ai_docs/references/ci-internals.md` no longer list the unused code.

## Evidence

- Finding: the workflow change that closed `ci-linux-calibration-sibling-wait-coupling` (2026-12-22) removed the only caller of this code and left it in place on purpose, so the balance decision can be measured before the planner capability is deleted.
- Impact: P3-shaped until removed (unused, still tested code); it is a required remainder of that change, so it is tracked. Reach: maintainers of the shard planner. Origin: introduced by the 2026-12-22 workflow change.
- Estimate behind the decision: `ai_docs/references/ci-topology-decision-log.md` § 2026-12-22.

## Context

- Removing tests here is removing tests of deleted code, not consolidating coverage: name that in the PR.
- `-ShardBuildSeconds` cases in `TestShardPlanContractTests` also assert the default (profile-only) plan; keep those assertions.
