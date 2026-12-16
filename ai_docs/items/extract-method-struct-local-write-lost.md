# extract-method-struct-local-write-lost — Keep writes to a struct local mutated in the extracted region

**row:** `extract-method-struct-local-write-lost` · **pri:** `Medium` · **size:** `S` · **verified:** `76297c9a9f67074b4619c9d133412000ad892f43`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ExtractMethodService.cs:268`
- `tests/RoslynMcp.Tests/ExtractMethodTests.cs`

## Acceptance

- [ ] A region mutating a struct local read afterwards yields the same runtime value after extraction, or a specific refusal; red-first test.

## Evidence

- Code reading, not probed; sibling of the ref-local case. P2, reach L2, origin pre-existing, I5.
