# extract-method-generic-method-type-parameters — Carry method type parameters into extracted methods

**row:** `extract-method-generic-method-type-parameters` · **pri:** `Medium` · **size:** `S` · **verified:** `32ea454ac03cc0df40a93116b2305983a5122ad1`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ExtractMethodService.cs:539` — the method declaration gets no type parameter list or constraints.

## Acceptance

- [ ] A selection using `T` inside `M<T>` previews with a generic extracted method, keeping constraints, and the applied result compiles.

## Evidence

- Trigger: the selection names a method type parameter. Harm: a valid extraction is refused with CS0246. P2, L1, origin pre-existing, I-row I5. Observed by probe during the captured-local fix; not rerun on this HEAD.
