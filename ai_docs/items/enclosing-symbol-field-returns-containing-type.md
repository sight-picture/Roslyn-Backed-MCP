# enclosing-symbol-field-returns-containing-type — enclosing_symbol on a field returns the containing type

**row:** `enclosing-symbol-field-returns-containing-type` · **pri:** `Low` · **size:** `S` · **verified:** `db33120ea228aed2a3c4de934e9dda1b90de3cc1`

## Anchors

- `src/RoslynMcp.Roslyn/Services/SymbolNavigationService.cs:154`
- `tests/RoslynMcp.Tests/IntegrationTests.SymbolNavigation.cs`

## Acceptance

- [ ] A caret on a field or field-like event declaration returns that member; red-first test.

## Evidence

- Trigger -> harm: `GetDeclaredSymbol` is null for a field declaration, so the walk continues to the type and reports the wrong symbol.
- Source read. P2, reach L1, origin pre-existing, I5.
