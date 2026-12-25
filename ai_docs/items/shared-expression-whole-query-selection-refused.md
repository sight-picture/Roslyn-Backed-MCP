# shared-expression-whole-query-selection-refused — Accept a selection that contains a whole query expression

**row:** `shared-expression-whole-query-selection-refused` · **pri:** `Medium` · **size:** `S` · **verified:** `5a8f8bda0928a4113ad2ffcf011a1067f00583b8`

## Anchors

- `src/RoslynMcp.Roslyn/Helpers/SharedExpressionBindings.cs:270` — `MatchesLambda`.
- `src/RoslynMcp.Roslyn/Helpers/SharedExpressionBindings.cs:291` — `MatchesValueSymbol`.

## Acceptance

- [ ] Two matching sites of `string.Join(',', from x in xs select x * 3)` preview, apply and keep behavior, or the refusal states the real limit; a test that fails on current code covers it.

## Evidence

- Trigger -> harm: valid extraction refused "not provably equivalent bindings"; seen on base and change in PR 2461.
- P2, reach L1, origin pre-existing, I5. Cause read, not instrumented: synthesized query lambda parameters have no declaration slot.
