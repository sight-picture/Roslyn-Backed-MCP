# roslyn-5-13-upgrade-unignore — Take Roslyn 5.13.0 once the Features packages publish

**row:** `roslyn-5-13-upgrade-unignore` · **pri:** `Low` · **size:** `S` · **verified:** `a30a00ceddf3ceb51cece5c7c55d9e276b5284d8`

## Anchors

- `Directory.Packages.props`
- `.github/dependabot.yml`

## Impact

Operator-deferred (2026-12-30): ignore the 5.13.x updates until the dependencies are available. Nothing re-offers the ignored updates automatically.

## Blocked by

`Microsoft.CodeAnalysis.Features` and `Microsoft.CodeAnalysis.CSharp.Features` 5.13.0 are not on nuget.org (checked 2026-12-30). Their 5.12.0 releases require exactly 5.12.0 of the rest of the family (`NU1107`). The two are deliberately not ignored, so a Dependabot PR for them signals availability.

## Acceptance

- [ ] Both Features packages publish 5.13.0, or a later release ships all seven packages of the `roslyn-api-family` group together.
- [ ] All seven move together and `validate` passes.
- [ ] The ignores are cleared (`@dependabot unignore <name>` on a group PR): `Microsoft.CodeAnalysis.Analyzers`, `.CSharp`, `.CSharp.Scripting`, `.CSharp.Workspaces`, `.Workspaces.MSBuild`, each 5.13.x.

## Evidence

- Closed PRs 2491 and 2507; Dependabot confirmed all five ignores on them.
