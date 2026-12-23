# ci-weekly-schedule-duplicates-daily-base-suite — BLOCKED: operator decision on the weekly ci suite leg

**row:** `ci-weekly-schedule-duplicates-daily-base-suite` · **pri:** `Low` · **size:** `M` · **verified:** `b13d25947d983b6b22e5108fc834b8e5cce75e8b`

## Anchors

- `.github/workflows/ci.yml` — `schedule: cron "45 5 * * 1"`; the dispatch/schedule leg runs `./eng/verify-release.ps1 -Configuration Release` (unsharded, coverage, network).
- `.github/workflows/verify-release-base.yml` — `cron "15 6 * * *"`; runs `./eng/verify-release.ps1 -Configuration Release -NoCoverage` (unsharded, network). Release evidence C1: not to be changed.
- `CI_POLICY.md` — § Trigger And Routing Contract, § Release Evidence C5, § Docs Route Test Selection (exposure rule names the Monday schedule).

## Acceptance

- [ ] Operator decides between: (a) keep both; (b) move the `ci` schedule's suite leg to the first Monday of the month and keep `quality` and `sdk-floor` weekly; (c) drop scheduled coverage and keep it on manual dispatch only.
- [ ] `verify-release-base.yml` and the release-evidence checker are unchanged by the chosen option.
- [ ] If (b) or (c): `CI_POLICY.md` names the daily `verify-release-base` run, not the Monday schedule, as the whole-suite backstop for docs-route exposure, and the trigger table states the new cadence.

## Evidence

- Monday 2026-12-21, commit a87d404f: `ci` schedule run 50737834477 (05:46 to 06:48 UTC, 61 min) and `verify-release-base` schedule run 50743595145 (06:31 to 07:49 UTC, 78 min) both ran the unsharded suite with network tests on `ubuntu-latest`.
- The only product of the weekly suite leg that the daily run lacks is the coverage artifact; coverage is informational with no threshold (`eng/verify-release.ps1` comment at the coverage block; `CI_POLICY.md` § Required Checks And Artifacts).
- The weekly `quality` job (NuGet audit against fresh advisories) and `sdk-floor` job have no daily equivalent.
- Estimated saving for (b): three of four weekly suite legs, about 3 hours of runner time a month.
- Impact: compute cost only. Reach: weekly. Origin: pre-existing since release evidence D8-B (2026-11-29) added the daily run.

## Context

- The daily run de-duplicates only against its own earlier proof of the same commit (`existing-proof` job); it cannot count the weekly coverage run, because C1 pins the exact command.
