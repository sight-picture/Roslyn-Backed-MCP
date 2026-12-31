# go-to-definition-metadata-symbol-reported-not-found — A referenced-assembly symbol reads as not found

**row:** `go-to-definition-metadata-symbol-reported-not-found` · **pri:** `Low` · **size:** `M` · **verified:** `505adc630fbb8078926b1d5087cd971cc836dca7`

## Anchors

- `src/RoslynMcp.Roslyn/Services/SymbolNavigationService.cs:23-41`
- `src/RoslynMcp.Host.Stdio/Tools/SymbolTools.cs:230-236`
- `tests/RoslynMcp.Tests/IntegrationTests.SymbolNavigation.cs`

## Acceptance

- [ ] `go_to_definition` on a symbol that resolves but has no source location tells the caller it comes from metadata.
- [ ] An unresolvable name still fails as not found.
- [ ] `goto_type_definition` already reports metadata-only symbols; see `not-found-metadata-only-message-classification` for how that text is chosen and keep the two consistent.
- [ ] Pick a shape release-policy allows in a minor: a success reply with no locations is additive; changing the published refusal text on this stable tool is major-only.

## Evidence

- Server 5.6.0: `go_to_definition` with `metadataName: System.Console` returns "The requested item was not found. Ensure the workspace is loaded and the identifier is correct."
- Weaker evidence: one Codex session in the 14 days to 2026-12-31.

## Context

- The symbol resolves; `Locations.Where(l => l.IsInSource)` empties the result, which the tool turns into `KeyNotFoundException`, then a generic message.
