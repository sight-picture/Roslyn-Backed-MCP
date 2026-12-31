# find-references-symbolhandle-not-found - Resolve symbolHandle returned by symbol_search in find_references

**row:** `find-references-symbolhandle-not-found` · **pri:** `Medium` · **size:** `S` · **verified:** `4bd4b364ed0f180aab2304aed1515f68224bdc94` · **deps:** `—`

## Anchors

- `src/RoslynMcp.Host.Stdio/Tools/SymbolTools.cs` (`find_references` tool entry point)
- `src/RoslynMcp.Roslyn/Services/ReferenceService.cs` (symbol resolution for `find_references`)
- `src/RoslynMcp.Host.Stdio/Tools/ToolErrorHandler.cs:534` (sanitized `NotFound` message)

## Acceptance

- [ ] Passing a `symbolHandle` returned by `symbol_search` on the same loaded `workspaceId` to `find_references` resolves the symbol and returns its references instead of throwing `KeyNotFoundException` (`NotFound`).
- [ ] Regression test exercises `symbol_search` -> `find_references(symbolHandle)` on a record property (such as `NightlyCorporateActionReconciliationResult.QuarantinedActionGroups`) and confirms parity with `find_references(filePath, line, column)`.

## Evidence

- Observed twice in TradeWise remediation (`2026-12-31`, `roslyn-mcp` `5.6.0+90ca140214e732dc4523b3982c4543b80eeb62ca`), both on un-restored workspace `1394703aeba64cee82556d5cfadf8fbf` (`bl-3207` planner) and on restored workspace `a633023ddaf5452690e1e78aa31f6295` (`bl-3207` implementer): `find_references` returned `NotFound` / `KeyNotFoundException` (`"The requested item was not found. Ensure the workspace is loaded and the identifier is correct."`) when given the exact `symbolHandle` returned by `symbol_search` for `NightlyCorporateActionReconciliationResult.QuarantinedActionGroups`.
- Passing `filePath`, `line: 21`, `column: 9` to `find_references` on the same workspace succeeded (`count: 7`).
