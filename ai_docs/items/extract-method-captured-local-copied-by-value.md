# extract-method-captured-local-copied-by-value — Do not copy a captured local into the extracted method

**row:** `extract-method-captured-local-copied-by-value` · **pri:** `High` · **size:** `M` · **verified:** `b4e670709bd864894c93295dbb601e3e25f3a449`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ExtractMethodService.cs:326-333` — `DataFlowsIn` becomes by-value parameters; `Captured` is never read.
- `src/RoslynMcp.Roslyn/Helpers/ExtractMethodSafety.cs:107` — `FindByReferenceRefusal` covers ref locals and `in` parameters only.
- `tests/RoslynMcp.Tests/ExtractMethodTests.cs`

## Acceptance

- [ ] `int n = 0; Action inc = () => n++; inc(); Console.WriteLine(n);` with `inc(); Console.WriteLine(n);` selected keeps printing 1 after apply, or the preview refuses with a specific reason.
- [ ] Sweep the same mechanism: captured parameters, local-function captures, and a lambda created inside the selection that captures an outer local (it would capture the parameter copy).
- [ ] Red-first runtime test shows the stale read on the old code.

## Evidence

- Impact: applied code compiles and reads a stale value (silent behavior change), P0. Reach L2. Origin pre-existing. Route: I3 (pre-existing P0, L0-L2).
- Probe at main `b4e67070` (Roslyn 5.12.0, `AnalyzeDataFlow` on the selection): `in=[n,inc] out=[] writtenInside=[] captured=[n]`, so `n` is passed by value and not returned. The diagnostic gate cannot see it (the result compiles). Not run through `extract_method_preview` end to end.
- Mutable struct mutated by a method call (`s.Bump(); Console.WriteLine(s.N);`, `s.Bump()` selected) is not reproduced: the same probe gives `out=[s]`, so it is returned. Not part of this row.

## Context

- Found while planning PR #2420, which passes `ref`/`out` parameters by reference; captured variables are a different mechanism.
