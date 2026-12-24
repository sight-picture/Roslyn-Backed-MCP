# shared-expression-own-write-lost — Keep a write the shared expression makes to its own variable

**row:** `shared-expression-own-write-lost` · **pri:** `High` · **size:** `M` · **verified:** `e8bff1bdf19378bf50c01d1a477e58eff780536d`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ExtractMethodService.cs` — `VariableEntryFlow.Written` is computed but does not stop by-value parameter passing.

## Acceptance

- [ ] Extracting `n++ + 10` keeps the value of `n` after apply, or the preview refuses with a specific reason.

## Evidence

- Impact: applied code compiles and computes a different result (2 became 0), P0. Origin pre-existing. Route: I3. Tool `extract_shared_expression_to_helper_preview` (experimental). Reproduced during remediation 2026-12-23.
