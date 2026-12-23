# msbuild-evaluation-duplicate-project-name-first-match — Do not silently pick the first project when evaluation tools get a duplicate name

**row:** `msbuild-evaluation-duplicate-project-name-first-match` · **pri:** `Low` · **size:** `M`

## Anchors

- `src/RoslynMcp.Roslyn/Services/MsBuildEvaluationService.cs:262-290`
- `src/RoslynMcp.Roslyn/Helpers/ProjectFilterHelper.cs:8-14`
- `tests/RoslynMcp.Tests/MsBuildEvaluationServiceTests.cs`

## Acceptance

- [ ] A public evaluation tool given a `projectName` shared by two different project files does not answer from an arbitrary one; multi-targeted entries of one file still resolve; red-first test.

## Evidence

- `ProjectFilterHelper.FilterProjects(...).FirstOrDefault()` matches by name only. Read from source; not reproduced. P2, reach L2, origin pre-existing (I5).
