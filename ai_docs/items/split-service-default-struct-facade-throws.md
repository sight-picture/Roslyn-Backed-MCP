# split-service-default-struct-facade-throws — `default` of a split struct throws

**row:** `split-service-default-struct-facade-throws` · **pri:** `Low` · **size:** `S` · **verified:** `b2e753b5dcf423456005496add506136dd4b430d`

## Anchors

- `src/RoslynMcp.Roslyn/Services/SymbolRefactorService.cs` — the split facade creates its partitions in constructors, so `default(S)` has none.

## Impact

P2 · L2 · pre-existing before PR 2500 (at fb4e255c the facade received its partitions through a constructor, so `default(S)` threw the same way). Calling a forwarded method on `default(S)` of a split struct throws `NullReferenceException`; the original struct worked.

## Evidence

- 2026-12-29 plan probe `struct-default` and plan review: hand-written output shapes, run for both the old and new facade.

## Acceptance

- [ ] A split of a struct whose forwarded methods are reachable on `default` either behaves like the original there or is refused with a reason.
- [ ] A regression test fails on the current code.
