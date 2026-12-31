# position-lookup-by-line-and-symbol-name — Position tools refuse a line-and-name lookup

**row:** `position-lookup-by-line-and-symbol-name` · **pri:** `Medium` · **size:** `M` · **verified:** `505adc630fbb8078926b1d5087cd971cc836dca7`

## Anchors

- `src/RoslynMcp.Host.Stdio/Tools/SymbolLocatorFactory.cs:54-71`
- `src/RoslynMcp.Host.Stdio/Tools/SymbolTools.cs` (`symbol_info`, `find_references`, `find_implementations`)
- `src/RoslynMcp.Roslyn/Helpers/SymbolResolver.cs:272`
- `tests/RoslynMcp.Tests/SymbolLocatorTests.cs`

## Acceptance

- [ ] `filePath` + `line` + `symbolName` with no `column` resolves the identifier of that name on that line.
- [ ] Zero or several distinct symbols of that name on the line: refuse and name the columns to choose from.
- [ ] Calls that pass `column`, `metadataName` or `symbolHandle` behave as before.
- [ ] Changelog fragment as `Added` (release-policy: accepting previously refused input is additive).

## Evidence

- 14 days to 2026-12-31: 34 Antigravity sessions hit the missing-column refusal (77 `find_references` refusals); 30 failing calls sent the undeclared `symbolName`.
- One harness only. Reproduced refusal on server 5.6.0 (`filePath` + `line`, no `column`).

## Context

- Callers know the line and the name, not the column. 58 of 99 calls following a position refusal were another failed `find_references`.
- Other position tools may share the gap; extend only on observed use.
