# extract-method-fixed-buffer-pointer-copied-by-value — Keep writes through a fixed-buffer pointer in extract_method

**row:** `extract-method-fixed-buffer-pointer-copied-by-value` · **pri:** `Medium` · **size:** `M` · **verified:** `5a8f8bda0928a4113ad2ffcf011a1067f00583b8`

## Anchors

- `src/RoslynMcp.Roslyn/Helpers/ExtractMethodSafety.cs:126` — `CopyCanDiverge` passes `decayedBufferCounts: false`.
- `src/RoslynMcp.Roslyn/Helpers/ExtractMethodSafety.cs:229` — `AliasesStorage`.

## Acceptance

- [ ] A selection that writes, or reads a stale copy of, a fixed buffer through a pointer keeps the original result or is refused; read-only uses such as `*h.Items` that are correct today stay accepted; a test that fails on current code covers it.

## Evidence

- Trigger -> harm: `int* p = h.Items;` before a selection `var r = Write(p) + Sum(h);` -> `extract_method_preview` passes `h` by value; original 10, extracted 5 (wire, both eras, on the pre-PR-2457 base).
- P2, reach L2, origin pre-existing, I5. Unsafe code only. Stable tool.
- Passing `ref h` does not compile (CS1666) when the pointer is taken inside the moved statements; refusing every decay also refuses correct read-only extractions. Commit 8f95cff3 on `rem/extract-captures-a1` history tried a callee-read-only analysis.
