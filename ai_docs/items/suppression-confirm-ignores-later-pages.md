# suppression-confirm-ignores-later-pages — Confirm a suppression across all diagnostic pages

**row:** `suppression-confirm-ignores-later-pages` · **pri:** `Medium` · **size:** `S` · **verified:** `e8bff1bdf19378bf50c01d1a477e58eff780536d`

## Anchors

- `src/RoslynMcp.Roslyn/Services/SuppressionService.cs:799` — compile check with `Limit: 200`, `HasMore` ignored.

## Acceptance

- [ ] A file with more than 200 diagnostics whose queried diagnostic is past page 1 is reported as firing, or as `confirmation-failed`.

## Evidence

- `verify_pragma_suppresses` says it does not fire. P2, L2, pre-existing, I5. Source reading only.
