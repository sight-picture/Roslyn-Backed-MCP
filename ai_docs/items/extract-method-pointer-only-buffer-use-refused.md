# extract-method-pointer-only-buffer-use-refused — Carry a struct that a selection uses only as a fixed-buffer pointer

**row:** `extract-method-pointer-only-buffer-use-refused` · **pri:** `Medium` · **size:** `M` · **verified:** `5a8f8bda0928a4113ad2ffcf011a1067f00583b8`

## Anchors

- `src/RoslynMcp.Roslyn/Helpers/ExtractMethodSafety.cs:571` — `FindUncarriedSymbolRefusal`.
- `src/RoslynMcp.Roslyn/Services/ExtractMethodService.cs`

## Acceptance

- [ ] `{ int* p = h.Items; Write(p); }` with no other use of `h` in the selection previews, applies and keeps behavior, or is refused with the true reason; a test that fails on current code covers it.

## Evidence

- Trigger -> harm: that selection is refused "the selection uses the local 'h' ... Include its declaration in the selection"; valid input refused, no wrong result.
- P2, reach L2, origin pre-existing, I5. Seen on the wire during PR 2457; cause (the decay is not a data-flow read) not instrumented.
