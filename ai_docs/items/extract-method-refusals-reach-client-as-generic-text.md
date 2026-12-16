# extract-method-refusals-reach-client-as-generic-text — extract_method refusals reach the client as generic text

**row:** `extract-method-refusals-reach-client-as-generic-text` · **pri:** `Low` · **size:** `S` · **verified:** `db33120ea228aed2a3c4de934e9dda1b90de3cc1`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ExtractMethodService.cs:253`
- `tests/RoslynMcp.Tests/ExtractionArgumentRefusalWireTests.cs`

## Acceptance

- [ ] At the next operator-approved major: each caller-correctable selection refusal publishes safe specific text, with ADR, migration note and both protocol eras.

## Evidence

- Trigger -> harm: a selection with `yield break`, return statements or two flow-out variables throws plain `InvalidOperationException`, so the client gets no reason it can act on.
- Observed for `yield break` on 5.4.1; the other sites by source read. P2, reach L1, origin pre-existing, I5.
