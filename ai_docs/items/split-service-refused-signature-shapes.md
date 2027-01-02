# split-service-refused-signature-shapes — Explain or forward the signatures split_service_with_di refuses

**row:** `split-service-refused-signature-shapes` · **pri:** `Low` · **size:** `M` · **verified:** `b429219eded2f022b7ee22676d69799a37372e7a`

## Anchors

- `src/RoslynMcp.Roslyn/Services/SymbolRefactorService.cs`

## Acceptance

- [ ] Each refused signature shape (including ref/out/in) gets a specific reason, or is forwarded correctly.

## Evidence

- Carried from the closed row split-service-copy-namespace-scoped-usings (Notes, 2026-12-29), outside its acceptance. Refusal is atomic today. Not re-run.
