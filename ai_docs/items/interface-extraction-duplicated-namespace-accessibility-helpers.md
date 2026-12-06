# interface-extraction-duplicated-namespace-accessibility-helpers — Share DeriveTargetNamespace and GetAccessibilityToken

**row:** `interface-extraction-duplicated-namespace-accessibility-helpers` · **pri:** `Low` · **size:** `M`

## Anchors

- `src/RoslynMcp.Roslyn/Services/CrossProjectRefactoringService.cs`
- `src/RoslynMcp.Roslyn/Services/InterfaceExtractionService.cs`

## Acceptance

- [ ] `DeriveTargetNamespace`, `GetAccessibilityToken` and the interface-file assembly flow (AddDocument, nullable apply, base list) have one implementation shared by both services.

## Evidence

- Row text from PR 2006 follow-up filing. Detail file added 2026-12-05 because the lint requires one for a code-touching row; the premise was not re-derived.
