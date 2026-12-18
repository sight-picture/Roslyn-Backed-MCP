# extract-method-outer-local-function-not-carried — Handle local functions and const locals declared outside the selection

**row:** `extract-method-outer-local-function-not-carried` · **pri:** `Medium` · **size:** `S` · **verified:** `dca570640b18f3ac7ae4b660f5fd75e0ce08cd91`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ExtractMethodService.cs:275`
- `tests/RoslynMcp.Tests/ExtractMethodTests.cs`

## Acceptance

- [ ] A selection using a local function or const local declared outside it yields compiling code or a specific refusal; red-first test compiles the result.

## Evidence

- Code reading, not probed. P2, reach L1, origin pre-existing, I5.
