# Self-hosted GitHub Actions runner

This repository is public. Pull-request validation therefore runs only on ephemeral GitHub-hosted runners. The canonical topology and merge-gating contract is [`CI_POLICY.md`](../CI_POLICY.md).

## Current topology

| Situation | Windows | Linux |
|---|---|---|
| Code-bearing PR | Six hosted class shards | Five hosted class shards |
| Policy-only documentation PR | No Windows leg | One hosted leg: every release gate, and only the test classes that read documentation |
| Dispatch / weekly schedule | None | One unsharded hosted coverage/live-network leg |

Each code-route OS partition is complete and disjoint. `eng/get-test-shard-plan.ps1` derives exact class filters from the compiled MSTest assembly; the release verifier rejects invalid, empty, overlapping, or incomplete plans.

A documentation-only pull request does not run the whole suite. Its single leg runs the classes listed in `eng/docs-tier-test-consumers.json`, and a guard test (`DocsTierTestConsumerContractTests`) fails when a test starts reading a documentation file without being on that list. A documentation change that breaks a test the list misses is caught by the next code-bearing pull request or the weekly run, not on the documentation pull request itself. See [Docs Route Test Selection](../CI_POLICY.md#docs-route-test-selection).

The stable pull-request check remains `validate`. Dispatch and scheduled runs report `validate-informational`; they cannot substitute their single Linux leg for the event-specific routed pull-request matrix (eleven legs for code, one for policy-only documentation).

## Retired repository runner

GitHub warns that fork pull requests can modify workflow YAML and execute dangerous code on a public repository's self-hosted runner. An `if` predicate or hosted router inside that same mutable workflow is not an enforceable trust boundary. Approval settings reduce automatic execution but do not make an approved fork safe.

Runner id 22 (`darylmcd-windows-dev`) was deregistered on 2026-08-24. The repository runner API then reported zero registered runners, so public-repository workflow YAML can no longer select the local machine. Keep that inventory empty: do not re-register a repository-level runner. See GitHub's [secure-use reference](https://docs.github.com/en/actions/reference/security/secure-use) and [runner-group access controls](https://docs.github.com/en/actions/how-tos/manage-runners/self-hosted-runners/manage-access).

Remote deregistration stopped the corresponding Windows service. The retired installation's two dangling junctions and 1.21 GiB quarantine were removed after the repository runner inventory and runner-process set were verified empty. A post-reboot check on 2026-08-29 completed the retirement proof:

| Check | Result |
|---|---|
| Last boot (UTC) | `2026-08-29T06:49:09.5000000Z` |
| Service `actions.runner.darylmcd-Roslyn-Backed-MCP.darylmcd-windows-dev` | Absent |
| Repository runner API | `total_count=0` |
| `Runner.Listener.exe`, `Runner.Worker.exe`, `RunnerService.exe` | 0 processes |
| `%USERPROFILE%\actions-runner` | Absent |
| `%USERPROFILE%\actions-runner.retired-20260824` | Absent |

## Safe hybrid prerequisites

Do not restore a local Windows shard merely by adding `runs-on: [self-hosted, ...]`. Hybrid validation requires all of the following:

1. Move execution off the repository-level runner.
2. Use an isolated, disposable worker with no workstation credentials, persistent developer state, or trusted-network reachability; destroy it after one job.
3. Enforce base-controlled runner authorization. For an organization/enterprise repository, restrict a runner group to selected repositories and a dedicated workflow pinned to a base-branch ref or full SHA. For a personal repository, use a separate private control plane that provisions the disposable worker and reports status for an authorized commit.
4. Ensure fork-authored workflow YAML cannot select the runner.
5. Ensure only base-controlled automation can authorize a trusted same-repository head SHA.
6. Report the local shard against that exact SHA with a distinct required check; never let dispatch/schedule substitute for it.
7. Run the local and hosted Windows partitions concurrently. Keep the fully-hosted six-shard fallback until repeated TRX evidence proves the local path.

A personal-account repository cannot create an organization runner group. Moving the repository to an organization or using a separate private/isolation control plane is therefore an infrastructure prerequisite, not a workflow-only edit.

## Timing evidence

The 2026-08-24 pre-refactor baseline was test-bound:

| Metric | Repository-level Windows | Hosted Linux |
|---|---:|---:|
| Median full job (last five successful PRs) | 16m09s | 25m10s |
| Median tests | 15m23s | 23m40s |

The local machine exposes 24 logical processors and 32 GB RAM. GitHub's standard public-repository `windows-latest` and `ubuntu-latest` runners currently expose 4 CPUs and 16 GB RAM. Standard hosted runners are free and unlimited for public repositories. See [GitHub-hosted runner specifications](https://docs.github.com/en/actions/reference/runners/github-hosted-runners).

The first hosted two-shard calibration completed Windows in 19m50s and 16m29s, so it did not beat the repository-level median. Its TRX durations drove the four-shard topology. The 2026-10-29 recheck found material skew on both hosted images and calls for an image-specific duration profile: see the [CI topology decision log](../ai_docs/references/ci-topology-decision-log.md) for the measurements and [Hosted Shard Weighting Decision](../CI_POLICY.md#hosted-shard-weighting-decision) for the standing rule and re-check trigger. Revisit balancing only when that trigger is met, using fresh hosted per-leg TRX evidence.

## Troubleshooting

### A required check is pending after jobs finish

The default-branch ruleset must require exactly `validate`, emitted by `validate-gate` for pull requests and merge-queue groups (`merge_group`); dispatch and schedule runs emit `validate-informational`. Confirm `route` and every `validate-leg (...)` job completed. Do not require dynamic matrix leg names or `validate-informational`.

### A local runner appears in a pull-request run

Cancel the run immediately and treat it as a security incident. The checked-in workflow must contain no self-hosted pull-request route. Then confirm the repository runner is stopped/offline and review workflow changes in the pull request before any rerun.
