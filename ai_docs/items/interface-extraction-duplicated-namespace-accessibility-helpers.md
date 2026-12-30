# interface-extraction-duplicated-namespace-accessibility-helpers — Share DeriveTargetNamespace and GetAccessibilityToken

**row:** `interface-extraction-duplicated-namespace-accessibility-helpers` · **pri:** `Medium` · **size:** `M`

## Anchors

- `src/RoslynMcp.Roslyn/Services/CrossProjectRefactoringService.cs`
- `src/RoslynMcp.Roslyn/Services/InterfaceExtractionService.cs`

## Acceptance

- [ ] `DeriveTargetNamespace`, `GetAccessibilityToken` and the interface-file assembly flow (AddDocument, nullable apply, base list) have one implementation shared by both services.

## Evidence

- Row text from PR 2006 follow-up filing. Detail file added 2026-12-05 because the lint requires one for a code-touching row; the premise was not re-derived.

## Notes

2026-12-30 recurrence audit: raised to Medium by operator decision. Premise re-derived at 0417d49a and holds: the helper calls and interface-file assembly are written twice (InterfaceExtractionService.cs:225-265 and :122-133 against CrossProjectRefactoringService.cs:1010-1029 and ApplyGeneratedInterfaceAsync). Intended differences to keep: preserveGlobalUsings, public accessibility, receiving-namespace factory, multilineContinuation. Eight same-family fixes 2026-04-07 to 2026-12-25.
