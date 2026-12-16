# extract-method-moved-using-disposes-early — Do not shorten a using declaration's lifetime on extraction

**row:** `extract-method-moved-using-disposes-early` · **pri:** `Medium` · **size:** `S` · **verified:** `76297c9a9f67074b4619c9d133412000ad892f43`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ExtractMethodService.cs:360`
- `tests/RoslynMcp.Tests/ExtractMethodTests.cs`

## Acceptance

- [ ] Extracting a using declaration whose variable scope continues past the selection keeps disposal timing or refuses; red-first test.

## Evidence

- Code reading, not probed. P2, reach L1, origin pre-existing, I5.
