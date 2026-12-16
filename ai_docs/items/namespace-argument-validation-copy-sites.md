# namespace-argument-validation-copy-sites — Validate and escape namespace strings outside change_type_namespace

**row:** `namespace-argument-validation-copy-sites` · **pri:** `Medium` · **size:** `M` · **verified:** `12bc2c8b5395056e11d2772b593347500033e5b6` · **deps:** `relocation-destination-namespace-syntax-validation`

## Anchors

- `src/RoslynMcp.Roslyn/Services/FileOperationService.cs`:301,309,316-334 — folder names joined into a namespace (only spaces replaced) and parsed.
- `src/RoslynMcp.Roslyn/Services/CrossProjectRefactoringService.cs`:70-73 — caller `targetNamespace` only trimmed.
- `src/RoslynMcp.Roslyn/Services/StringLiteralReplaceService.cs`:212 — caller `UsingNamespace` (`A..B`) not validated.

## Acceptance

- [ ] Each producer refuses a malformed namespace before storing a token, and escapes keyword segments (`class` -> `@class`) or folder names that are not identifiers, with one shared helper (reuse `NamespaceNameIdentity`/`ReceivingNamespaceFactory`).
- [ ] Red-first tests through each public preview: folder `class` and `1x` for move_file, `A..B` for the other two.

## Evidence

- reloc-b report (PR 2144), sketch 6: "malformed StringLiteralReplacementDto.UsingNamespace (A..B) unvalidated; FileOperationService.cs:301,309 unescaped ParseName; CrossProjectRefactoringService.cs:70-73 unvalidated targetNamespace".
- Verified at 12bc2c8b: ComputeTargetNamespace (FileOperationService.cs:333) only replaces spaces.

## Context

- `relocation-destination-namespace-syntax-validation` covers change_type_namespace_preview only.

## Notes

2026-12-14 release screen at 09d4780e. Also include scaffold_type_preview. L2 pre-existing P2 I5 TypeScaffolder.cs:32–44,77,394 maps A..B to A/B while emitting namespace A..B into PreviewCreateFileAsync (FileOperationService.cs:45–54). Verify malformed and keyword cases through ScaffoldingIntegrationTests. Assess alongside relocation-destination-namespace-syntax-validation. Stable move_file_preview (ServerSurfaceCatalog.Editing.cs:15) currently stores a token for invalid generated names (FileOperationService.cs:152–175,301–334). Throwing instead is major under Rule 1. RefactoringPreviewDto has GuidanceMessage and no Success flag. ADR 0043 applicability to empty-token guidance is uncertain. Leave group unselected for this 5.x run. Revisit on explicit policy ruling or next approved major with ADR, migration and both protocol eras.

2026-12-16: same validation mechanism also emits unsanitized project/folder-derived namespaces at CrossProjectRefactoringService.cs:446-480 and the test scaffolders (project.Name, SingleTestScaffolder.cs:58), by reading only. A planner read folder-name sanitising as a Rule 1 correction (no throw needed); that reading is unconfirmed.
