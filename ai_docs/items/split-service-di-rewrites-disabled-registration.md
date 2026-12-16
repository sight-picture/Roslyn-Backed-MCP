# split-service-di-rewrites-disabled-registration — Leave #if-disabled registrations alone when splitting a service

**row:** `split-service-di-rewrites-disabled-registration` · **pri:** `Medium` · **size:** `S` · **verified:** `a88637a741c049878d436f88b9354e302288c160`

## Anchors

- `src/RoslynMcp.Roslyn/Services/SymbolRefactorService.cs` — the registration `Regex.Replace` over the whole file text.

## Acceptance

- [ ] Disabled text is byte-identical after the preview; only active registrations are rewritten.
- [ ] A regression test with a disabled registration is seen failing on the current code.

## Evidence

- Source reading on main @9a741cc3, no runtime probe.
- P2, reach L2, origin pre-existing. Related: `split-service-di-rewrite-regex-to-syntax`.

## Notes

2026-12-16: PR #2360 delivered the behaviour (syntax-based match; disabled text cannot match). Row stays OPEN: the committed guard test failed on the old code only through other assertions, because a same-named decoy file diverted the old code. The disabled-text assertion was seen failing on old code only with the decoy removed (uncommitted variant). Remaining: a test-only change that removes the decoy file from that test and shows it red on the old rewrite.
