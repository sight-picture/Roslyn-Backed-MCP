# scaffolding-test-project-evaluated-detection — Detect test projects and frameworks in ScaffoldingService from evaluated metadata

**row:** `scaffolding-test-project-evaluated-detection` · **pri:** `Medium` · **size:** `S` · **verified:** `9b003261bd5856ff5bc227734d3a7a817df1f488`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ScaffoldingService.cs:76-104,109-150`
- `tests/RoslynMcp.Tests/ScaffoldingIntegrationTests.cs`

## Acceptance

- [ ] `ScaffoldingService.ValidateIsTestProject` and `DetectTestFrameworkFromProjectFile` use evaluated project metadata (`ProjectStatusDto.IsTestProject` / evaluated package references) instead of raw `.csproj` XML, supporting `Directory.Build.props`, MSBuild conditions, and `TUnit`.
- [ ] Failing-before/passing-after regression tests cover `Directory.Build.props`-inherited test SDKs and `TUnit`.

## Evidence

- Observed in `src/RoslynMcp.Roslyn/Services/ScaffoldingService.cs:76-104,109-150` during `msbuild-evaluated-policy` planning: raw `.csproj` XML scan ignores `Directory.Build.props`, MSBuild conditions, and `TUnit`. Impact: P2, Reach: L1, Origin: pre-existing.
