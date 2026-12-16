# unused-symbol-scan-skips-field-like-events-and-consts — Unused field-like events and consts are never reported

**row:** `unused-symbol-scan-skips-field-like-events-and-consts` · **pri:** `Low` · **size:** `S` · **verified:** `b838be239bfe6b20f382811f5deb70bdd7af888b` · **deps:** `document-symbols-member-kinds-omitted`

## Anchors

- `src/RoslynMcp.Roslyn/Services/UnusedCodeAnalyzer.cs:142`
- `tests/RoslynMcp.Tests/UnusedSymbolScanFailSafeTests.cs`

## Acceptance

- [ ] `find_unused_symbols` reports an unused field-like event and an unused const, or their exclusion is stated in the tool description.

## Evidence

- Impact: silent false negatives. Reach L1. Origin pre-existing. P2, I5. `GetDeclaredSymbol` is null for field containers, and `find_dead_fields` accepts only non-const `IFieldSymbol`, so neither tool covers them.
- Found by cold review of the `analyze-snippet-declared-symbols-drop-fields` fix. Intent not verified: confirm the exclusion is not deliberate before changing behavior.
