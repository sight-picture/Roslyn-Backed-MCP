# nuget-lockfile-hash-hierarchical-cpm-and-project-filter — Fix ComputeLockfileHash parent Directory.Packages.props and projectFilter scope

**row:** `nuget-lockfile-hash-hierarchical-cpm-and-project-filter` · **pri:** `Medium` · **size:** `S` · **verified:** `9b003261bd5856ff5bc227734d3a7a817df1f488`

## Anchors

- `src/RoslynMcp.Roslyn/Services/NuGetDependencyService.cs:453-476`
- `tests/RoslynMcp.Tests/NuGetDependencySummaryTests.cs`

## Acceptance

- [ ] `NuGetDependencyService.ComputeLockfileHash` probes parent-directory `Directory.Packages.props` (matching MSBuild CPM resolution) and scopes `lockFileSearchRoot` when `projectFilter` is supplied instead of evaluating `rootDir : rootDir`.
- [ ] Failing-before/passing-after tests cover parent-directory `Directory.Packages.props` edits and `projectFilter` lockfile hashing.

## Evidence

- Observed in `src/RoslynMcp.Roslyn/Services/NuGetDependencyService.cs:453-476` during `msbuild-evaluated-policy` planning: probes only solution-root `Directory.Packages.props` and has identical ternary branches `string.IsNullOrWhiteSpace(projectFilter) ? rootDir : rootDir`. Impact: P2, Reach: L2, Origin: pre-existing.
