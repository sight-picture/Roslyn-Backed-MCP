# extract-method-valid-by-reference-selections-throw — Accept selections that by-reference parameters can express

**row:** `extract-method-valid-by-reference-selections-throw` · **pri:** `Low` · **size:** `S` · **verified:** `b4e670709bd864894c93295dbb601e3e25f3a449`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ExtractMethodService.cs:345` — more than one output throws, before by-reference parameters are removed from the outputs.
- `src/RoslynMcp.Roslyn/Services/ExtractMethodService.cs:380` — "not always assigned" throws for a conditionally written `ref` parameter.
- `src/RoslynMcp.Roslyn/Services/ExtractMethodService.cs:396` — by-reference handling runs after both checks.

## Acceptance

- [ ] `if (c) p = 5;` on a `ref int p` previews with `ref int p`.
- [ ] A selection writing two `ref`/`out` parameters previews with both by reference.
- [ ] A selection with two genuine value outputs still refuses.

## Evidence

- Impact: a valid selection is refused (no wrong code), P2. Reach L2. Origin pre-existing. Route: I5.
- Read from source at `b4e67070`: both output checks run over every output, and `ref`/`out` parameters leave `flowsOut` only afterwards. Recorded in PR #2420 "Not in this PR".

## Notes

2026-12-24: the two-output and conditional-write refusals also reach captured variables that are now passed by reference.
