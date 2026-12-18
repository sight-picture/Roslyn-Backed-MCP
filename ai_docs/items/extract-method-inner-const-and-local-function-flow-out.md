# extract-method-inner-const-and-local-function-flow-out — Handle inner-declared const locals and local functions in extract_method

**row:** `extract-method-inner-const-and-local-function-flow-out` · **pri:** `Medium` · **size:** `S` · **verified:** `9b003261bd5856ff5bc227734d3a7a817df1f488`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ExtractMethodService.cs:297-301`
- `tests/RoslynMcp.Tests/ExtractMethodTests.cs`

## Acceptance

- [ ] `ExtractMethodService.AnalyzeFlowAndInferSignature` detects inner-declared `const` locals and local functions referenced by statements after the extracted selection.
- [ ] Failing-before/passing-after regression tests confirm extracted code compiles without `CS0103` when inner `const` locals or local functions are used after the selection.

## Evidence

- Observed in `src/RoslynMcp.Roslyn/Services/ExtractMethodService.cs:297-301` during `services-bulk-s2` planning: `DataFlowsOut` excludes `const` locals and `IMethodSymbol` local functions, leaving `CS0103` in the caller. Impact: P2, Reach: L1, Origin: pre-existing.
