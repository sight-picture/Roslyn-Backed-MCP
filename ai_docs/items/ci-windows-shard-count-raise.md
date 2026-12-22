# ci-windows-shard-count-raise — Raise the Windows PR shard count from six to eight

**row:** `ci-windows-shard-count-raise` · **pri:** `Medium` · **size:** `M` · **verified:** `a87d404fa482dadc7f9c35f33e64767fd74906cd` · **deps:** `ci-shard-duration-profile-hosted`

## Anchors

- `eng/resolve-ci-topology.ps1`
- `tests/RoslynMcp.Tests/CiTopologyDecisionContractTests.cs`
- `CI_POLICY.md`
- `.github/workflows/ci.yml`

## Acceptance

- [ ] Operator approves the count (`CI_POLICY.md` requires five complete green runs on the current topology first).
- [ ] Router, pinned contract test, `ci.yml` header, `CI_POLICY.md`, `ai_docs/runtime.md` and the decision log agree on eight.
- [ ] Five post-change runs record the slowest Windows leg and run wall-clock.

## Evidence

- 117 green first-attempt code runs, 2026-11-27..2026-12-21: slowest Windows leg median 1331 s, slowest Linux 952 s; Windows later in 116/117; run median 1358 s.
- Model (weak): slowest Windows leg about 1040-1050 s; assumes linear scaling and unchanged skew.
- No check is lost: the shard planner fails closed on an incomplete partition. Ruleset requires only `validate`; max shard count is 16.
- More legs raise exposure to load-sensitive flakes.
- Raising Linux too is not proposed: its slowest leg is already under the modelled Windows figure, and each sibling widens `ci-linux-calibration-sibling-wait-coupling`.
- Concurrency: org plan is enterprise; queue waits 2-10 s on run 50536353697.
