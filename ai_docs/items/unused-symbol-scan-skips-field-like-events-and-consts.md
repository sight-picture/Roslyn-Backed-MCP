# unused-symbol-scan-skips-field-like-events-and-consts — Unused field-like events and consts are never reported

**row:** `unused-symbol-scan-skips-field-like-events-and-consts` · **pri:** `Low` · **size:** `S` · **deps:** `dead-field-interop-layout-safely-removable`

## Anchors

- `src/RoslynMcp.Roslyn/Services/UnusedCodeAnalyzer.cs:118`
- `src/RoslynMcp.Roslyn/Services/UnusedCodeAnalyzer.cs:324`
- `tests/RoslynMcp.Tests/UnusedSymbolScanFailSafeTests.cs`

## Acceptance

- [ ] `find_unused_symbols` reports an unused ordinary field, field-like event and const, or each exclusion is stated in the tool description (`find_dead_fields` already covers non-const fields).
- [ ] Override events are skipped like other overrides (`IsOverrideMember` has no `IEventSymbol` case).
- [ ] Layout-significant struct fields are never reported as removable.

## Evidence

- Impact: silent false negatives. Reach L1. Origin pre-existing. P2, I5. `GetDeclaredSymbol` is null for field containers, and `find_dead_fields` accepts only non-const `IFieldSymbol`, so neither tool covers them.
- Found by cold review of the `analyze-snippet-declared-symbols-drop-fields` fix. Intent not verified: confirm the exclusion is not deliberate before changing behavior.

## Notes

2026-12-16: same mechanism as the semantic_search field fix in PR 2353 (GetDeclaredSymbol is null for any field declaration), so ordinary fields are skipped here too.
