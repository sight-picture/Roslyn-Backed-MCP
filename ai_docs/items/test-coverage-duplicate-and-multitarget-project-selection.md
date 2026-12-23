# test-coverage-duplicate-and-multitarget-project-selection — Select coverage projects by identity, not by first name match

**row:** `test-coverage-duplicate-and-multitarget-project-selection` · **pri:** `Low` · **size:** `M` · **verified:** `a3bd3a9b09dff3e618c4f0b7feebd2faa36722d4`

## Anchors

- `src/RoslynMcp.Host.Stdio/Tools/TestCoverageTools.cs:205-260`
- `src/RoslynMcp.Roslyn/Services/TestCoverageCoordinator.cs:31-59`
- `tests/RoslynMcp.Tests/TestCoveragePartialCoverletTests.cs`

## Acceptance

- [ ] Classic path: `projectName` matching several loaded projects runs all of them or refuses, never only `status.Projects.FirstOrDefault`.
- [ ] Partial path: a multi-targeted project (one `.csproj`, several status entries) runs `dotnet test` once.

## Evidence

- Read from source during the `test-coverage-coverlet-evaluated-detection` sweep (PR 2412); not reproduced. P2, reach L2, origin pre-existing (I5). Two findings, one file (bundled per V4).
