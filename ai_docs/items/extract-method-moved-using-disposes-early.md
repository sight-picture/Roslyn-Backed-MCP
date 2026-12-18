# extract-method-moved-using-disposes-early — Do not shorten a using declaration's lifetime on extraction

**row:** `extract-method-moved-using-disposes-early` · **pri:** `Medium` · **size:** `S` · **verified:** `dca570640b18f3ac7ae4b660f5fd75e0ce08cd91`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ExtractMethodService.cs:360`
- `tests/RoslynMcp.Tests/ExtractMethodTests.cs`

## Acceptance

- [ ] Extracting a using declaration whose variable scope continues past the selection keeps disposal timing or refuses; red-first test.

## Evidence

- Code reading, not probed. P2, reach L1, origin pre-existing, I5.
