# extract-type-late-bound-untraced-type-value — Refuse late-bound lookups on a locally traced source type

**row:** `extract-type-late-bound-untraced-type-value` · **pri:** `Medium` · **size:** `M` · **verified:** `5b870e0e21baed5068c019884c674a874ba1df90`

## Anchors

- `src/RoslynMcp.Roslyn/Services/TypeExtractionLateBoundAnalysis.cs`

## Evidence

Code trace only, not run (PR 2540 implementation). Remainder of `extract-type-late-bound-member-identity`.

- A lookup with no constant name on a target the analysis cannot identify still previews.
- Shapes: `object o = this; o.GetType().GetProperties()`; `var t = GetType(); t.GetProperties()`; `Type t = typeof(Src); t.GetProperties()`.
- Impact: the preview succeeds and the lookup silently misses the moved member (P1). Reach: L1-L2. Origin: pre-existing.

## Acceptance

- Each shape above, after extracting a member it enumerates, refuses before any preview token; seen red first.
- A lookup on a value proven not to be the source type stays eligible.
