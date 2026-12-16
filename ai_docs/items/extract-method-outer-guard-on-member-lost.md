# extract-method-outer-guard-on-member-lost — Keep nullable state for fields guarded outside the selection

**row:** `extract-method-outer-guard-on-member-lost` · **pri:** `Medium` · **size:** `S` · **verified:** `a88637a741c049878d436f88b9354e302288c160`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ExtractMethodService.cs` — data-flow inputs are parameters and locals only; a member path carries no entry state into the new method.

## Acceptance

- [ ] A region using a field guarded earlier in the member extracts with no new nullable warning, or is refused with a specific reason; no suppression is emitted.
- [ ] A regression test is seen failing on the current code.

## Evidence

- Code reading on main @9a741cc3 (before #2344, which adjusts parameter annotations only).
- P2, reach L1, origin pre-existing.
