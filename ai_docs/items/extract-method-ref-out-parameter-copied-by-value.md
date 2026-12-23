# extract-method-ref-out-parameter-copied-by-value — Carry ref/out parameters by reference in extract_method

**row:** `extract-method-ref-out-parameter-copied-by-value` · **pri:** `High` · **size:** `S` · **verified:** `a3bd3a9b09dff3e618c4f0b7feebd2faa36722d4` · **deps:** `extract-method-outer-local-function-not-carried`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ExtractMethodService.cs:290-296`
- `src/RoslynMcp.Roslyn/Services/ExtractMethodService.cs:375-381`
- `src/RoslynMcp.Roslyn/Services/ExtractMethodService.cs:438-441`
- `tests/RoslynMcp.Tests/ExtractMethodTests.cs`

## Acceptance

- [ ] A selection reading a `ref`/`out` parameter of the enclosing member after mutating its aliased storage (`M(ref _field)`; `_field++; Log(p);`) keeps the original behavior: the parameter and argument carry `ref`/`out` (`in` for `in`/`ref readonly`, restoring the shapes PR 2414 refuses), or the preview is refused with a specific reason.
- [ ] Red-first test shows the stale read on the old code.

## Evidence

- `DataFlowsIn` parameters are emitted as `Parameter(Identifier)` + `Argument(IdentifierName)` with no modifier, whatever their `RefKind`. Read from source, not reproduced. P0 (behavior change in applied code), reach L2, origin pre-existing.

## Context

- Remainder of the by-reference mechanism handled by PR 2414 (rows `extract-method-*`, open at filing): PR 2414 refuses ref locals and `in`/`ref readonly` parameters in `Helpers/ExtractMethodSafety.cs` `FindByReferenceRefusal`; `ref`/`out` parameters stay copied by value. Line numbers are from `main` before that merge (on its head `a7f3254f` the parameter list is near `:421`, arguments near `:486`).
- `deps` points at `extract-method-outer-local-function-not-carried` so work starts from the merged PR 2414 code.
