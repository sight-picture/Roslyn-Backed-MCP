# test-coverage-coverlet-evaluated-detection — Partition test projects by coverlet from evaluated package references

**row:** `test-coverage-coverlet-evaluated-detection` · **pri:** `Medium` · **size:** `S` · **verified:** `9b003261bd5856ff5bc227734d3a7a817df1f488`

## Anchors

- `src/RoslynMcp.Roslyn/Services/TestCoverageCoordinator.cs:46-50`
- `tests/RoslynMcp.Tests/TestCoveragePartialCoverletTests.cs`

## Acceptance

- [ ] `TestCoverageCoordinator.PartitionTestProjectsByCoverlet` determines `coverlet.collector` membership from evaluated MSBuild project items/references rather than raw file substring matching.
- [ ] Failing-before/passing-after tests cover `Directory.Build.props`-inherited `coverlet.collector` and commented/conditioned-out false positives.

## Evidence

- Observed in `src/RoslynMcp.Roslyn/Services/TestCoverageCoordinator.cs:46-50` during `msbuild-evaluated-policy` planning: `File.ReadAllText(project.FilePath).Contains("coverlet.collector")` misses `Directory.Build.props` inheritance and false-matches comments/inactive conditions. Impact: P2, Reach: L1, Origin: pre-existing.
