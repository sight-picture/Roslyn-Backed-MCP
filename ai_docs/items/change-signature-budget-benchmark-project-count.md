# change-signature-budget-benchmark-project-count — Fix the stale project count in ChangeSignature budget benchmarks

**row:** `change-signature-budget-benchmark-project-count` · **pri:** `Medium` · **size:** `S` · **verified:** `ed35ec1bda3ec973c9084452a2024808cffb0a22`

## Anchors

- `tests/RoslynMcp.Tests/ChangeSignatureTestBase.cs:108`
- `tests/RoslynMcp.Tests/ChangeSignatureBindingsTests.cs:646`
- `RoslynMcp.slnx`

## Acceptance

- [ ] The four ChangeSignaturePreview_RepositoryBudget_* tests pass, with the expected count derived from the solution rather than a literal.

## Evidence

- I5: P2, origin pre-existing since 5e366ec0 (PR 2308). All four red on base 53ed7a4e (expected 9, actual 10).

## Notes

2026-12-31 remediation: still red, all four, on base 55a4e163 (same assertion).
