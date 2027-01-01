# test-run-mtp-detection-evaluated-metadata — Detect MTP/TUnit from evaluated project metadata

**row:** `test-run-mtp-detection-evaluated-metadata` · **pri:** `Medium` · **size:** `S`

## Anchors

- `src/RoslynMcp.Roslyn/Services/TestRunnerService.cs:293-295`
- `tests/RoslynMcp.Tests/TUnitMtpNativeTestRunTests.cs`

## Acceptance

- [ ] `TestRunnerService.ProjectRequiresMtpNativeExecution` decides from evaluated MSBuild properties and package references, not from `ProjectMetadataParser.LoadProjectDocument` XML, including values inherited from `Directory.Build.props`.
- [ ] Red-first test: a TUnit/MTP setting inherited from `Directory.Build.props` selects the MTP-native argument shape.

## Evidence

- Same raw-`.csproj` mechanism as `test-coverage-coverlet-evaluated-detection`; found by that row's sweep (remediation 2026-12-23). Read from source, not reproduced. P2, reach L1, origin pre-existing (I5).

## Notes

2026-12 screen at 24f07dda (release-policy Rule 1: success to thrown refusal is major; not run). The named symptom is already fixed by 038b7cf6 (PR 2503): TestRunnerService.cs evaluates imported MTP settings, covered by EvaluatedTestProjectClassificationTests.TestRun_ImportedTUnit_WithNativeOptIn_PlansMtp. Remaining: the raw-XML reads (TestRunnerService.cs:276-366) preserve pinned VSTest behaviour, and with authored.Count > 0 the evaluated check is skipped (:310-311), so a mixed solution can run VSTest and omit TUnit tests. Both changes turn successful test_run calls into refusals or retargeted runs. Trigger: next operator-approved major.
