# document-symbols-member-kinds-omitted — Include omitted member declarations in document outlines

**row:** `document-symbols-member-kinds-omitted` · **pri:** `Low` · **size:** `S` · **verified:** `3c090085787ebd0c3751bfdf241f42268e33c44f`

## Anchors

- `src/RoslynMcp.Roslyn/Services/SymbolSearchService.cs:338-412`
- `tests/RoslynMcp.Tests/DocumentSymbolsSymbolHandleTests.cs`

## Acceptance

- [ ] Exercise document_symbols on a type containing nested enums and delegates, field-like events with multiple variables, an indexer and operators. Return each declaration under its owner with correct names, kinds and spans. Preserve ordering, handles and existing declarations.
- [ ] Audit the top-level and nested switches for the same omission. Check stable wire compatibility with both protocol eras before shipping.

## Evidence

- L1, pre-existing at 3c090085, P2, I5. SymbolTools.cs:384,417,423 routes document_symbols to the outline collector. CollectMembers omits these declaration kinds from a valid type, so a caller relying on the hierarchy misses members. Compare a field-like event with the explicit-accessor event case.
