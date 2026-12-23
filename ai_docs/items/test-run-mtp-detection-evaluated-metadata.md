# test-run-mtp-detection-evaluated-metadata — Detect MTP/TUnit from evaluated project metadata

**row:** `test-run-mtp-detection-evaluated-metadata` · **pri:** `Medium` · **size:** `S` · **verified:** `9d94d4619ccf0bc6580748b80af60e50d7411298`

## Anchors

- `src/RoslynMcp.Roslyn/Services/TestRunnerService.cs:293-295`
- `tests/RoslynMcp.Tests/TUnitMtpNativeTestRunTests.cs`

## Acceptance

- [ ] `TestRunnerService.ProjectRequiresMtpNativeExecution` decides from evaluated MSBuild properties and package references, not from `ProjectMetadataParser.LoadProjectDocument` XML, including values inherited from `Directory.Build.props`.
- [ ] Red-first test: a TUnit/MTP setting inherited from `Directory.Build.props` selects the MTP-native argument shape.

## Evidence

- Same raw-`.csproj` mechanism as `test-coverage-coverlet-evaluated-detection`; found by that row's sweep (remediation 2026-12-23). Read from source, not reproduced. P2, reach L1, origin pre-existing (I5).
