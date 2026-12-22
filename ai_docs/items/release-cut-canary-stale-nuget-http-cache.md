# release-cut-canary-stale-nuget-http-cache — Bypass the NuGet HTTP cache in the install canary

**row:** `release-cut-canary-stale-nuget-http-cache` · **pri:** `Medium` · **size:** `S` · **verified:** `d849eb1f71e8fc58c0305b415116156c1db3767e`

## Anchors

- `.claude/skills/release-cut/SKILL.md`

## Acceptance

- [ ] The Step 6d pinned `dnx` canary reads current feed metadata (for example `--no-http-cache`), so a lookup made before indexing finished cannot fail it afterwards.
- [ ] The canary command is written out in the skill, including how it ends a stdio server and which response proves the version.

## Evidence

- P2, L1, pre-existing. Trigger: a `dnx` lookup of the new version runs before NuGet lists it. Harm: later canary runs report the published version as missing.
- v5.5.1 cut, 2026-12-22: `dnx Darylmcd.RoslynMcp@5.5.1 --yes --source https://api.nuget.org/v3/index.json` still printed `Version 5.5.1 of package darylmcd.roslynmcp is not found in NuGet feeds` after the flat-container index listed 5.5.1; the same command with `--no-http-cache` started and reported `5.5.1.0`. The stale-cache cause is inferred from that difference.
