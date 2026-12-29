# test-run-unnamed-skips-imported-tunit — An unnamed `test_run` can skip a TUnit project that is a test only through an import

**row:** `test-run-unnamed-skips-imported-tunit` · **pri:** `Medium` · **size:** `M` · **verified:** `93c602ecf1c2d1626264bdab35f0cb1a1e4eebbc`

## Anchors

- `src/RoslynMcp.Roslyn/Services/TestRunnerService.cs`

## Impact

P2 · L2 · pre-existing. In a solution that mixes authored test projects with an import-only TUnit project, a run without a project name can leave the imported TUnit tests unrun.

## Evidence

- 2026-12-29 planning and implementation of `evaluated-test-project-classification` (PR 2503); source reading, not reproduced.

## Acceptance

- [ ] An unnamed run either runs the imported TUnit project's tests or reports that it did not, without turning a call that succeeds today into an error.
- [ ] Red-first test.
