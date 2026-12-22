# publish-registry-nuget-wait-too-short — Outlast NuGet indexing before registry publish

**row:** `publish-registry-nuget-wait-too-short` · **pri:** `Medium` · **size:** `S` · **verified:** `d849eb1f71e8fc58c0305b415116156c1db3767e`

## Anchors

- `.github/workflows/publish-nuget.yml`
- `tests/RoslynMcp.Tests/PublishWorkflowContractTests.cs`

## Acceptance

- [ ] The `publish-registry` README wait covers the observed NuGet validation and indexing latency (about 48 minutes on 5.5.1) with margin, and the job's `timeout-minutes` is larger than the wait budget.
- [ ] The job comment that states the wait budget matches the new numbers, and the publish workflow contract tests hold the relation between wait budget and job timeout.

## Evidence

- P2, L2, pre-existing. Trigger: NuGet takes longer than 80 × 15 s to serve the packed README. Harm: the MCP Registry publish fails and needs a manual re-run.
- Run 51099636263 (v5.5.1): package pushed 2026-12-22T15:46:19Z; `publish-registry` failed at 16:06:45Z with `Timed out waiting for the NuGet package README to become available`; the README first answered 200 at about 16:33Z; `gh run rerun --failed` then passed.
