# change-signature-budget-benchmarks-red — Fix the stale project count that fails the change-signature budget benchmarks

**row:** `change-signature-budget-benchmarks-red` · **pri:** `Medium` · **size:** `S` · **verified:** `ede86ab2942c7ad622d02fdb8522c6436f90c733`

## Anchors

- `tests/RoslynMcp.Tests/ChangeSignatureTestBase.cs:108`

## Acceptance

- [ ] The four `ChangeSignaturePreview_RepositoryBudget_*` tests pass without a hand-maintained project count.

## Evidence

- Implementer run 2026-12-31: all four fail on base `ede86ab2` at the `completedProjects == 9` assertion; with a temporary edit to 10 all four pass. P2, pre-existing, I4/I5: proven red on base, row filed.
