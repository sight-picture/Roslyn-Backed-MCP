# suppressor-parity-edit-paths — Run diagnostic suppressors on edit paths

**row:** `suppressor-parity-edit-paths` · **pri:** `Medium` · **size:** `L` · **verified:** `b815dd9bdb02314d13ff8c428408f0f13df7a61c` · **deps:** `compile-check-diagnostic-suppressor-parity`

## Anchors

- `src/RoslynMcp.Roslyn/Services/FixAllDiagnosticCollector.cs:80`
- `src/RoslynMcp.Roslyn/Services/CodeActionService.cs:220`
- `src/RoslynMcp.Roslyn/Services/RefactoringService.cs:756`
- `src/RoslynMcp.Roslyn/Helpers/PreviewCompilationDelta.cs:58`
- `tests/RoslynMcp.Tests/FixAllServiceIntegrationTests.cs`

## Acceptance

- [ ] fix_all, code actions and code_fix_preview do not act on suppressed diagnostics.
- [ ] Refactoring compile gates do not refuse on a suppressed diagnostic (ChangeSignatureAddRemovePreviewBuilder, SharedExpressionBindings, BulkRefactoringService, NamespaceRelocationService, InterfaceHandlerBindingValidator, InterfaceNullableProjection: verify each).

## Evidence

- P2, L2, pre-existing. Trigger: a DiagnosticSuppressor silences a warnaserror diagnostic; harm: edits to or refusals over diagnostics the build never reports. Split from `compile-check-diagnostic-suppressor-parity`; by source read, gate bodies not all read.
