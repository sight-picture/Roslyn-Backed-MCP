# linked-owner-unchanged-preview-routes — Unchanged linked owners are not reconciled by other preview routes

**row:** `linked-owner-unchanged-preview-routes` · **pri:** `Medium` · **size:** `M` · **verified:** `db33120ea228aed2a3c4de934e9dda1b90de3cc1` · **deps:** `parameter-object-physical-diff-reconciliation`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ChangeSignatureAddRemovePreviewBuilder.cs:735`
- `src/RoslynMcp.Roslyn/Helpers/SolutionDiffHelper.cs:110`
- `src/RoslynMcp.Roslyn/Services/ExtractMethodService.cs:791`
- `tests/RoslynMcp.Tests/CaseDistinctCallsitePreviewTests.cs`

## Acceptance

- [ ] Each route inspects every document sharing a changed physical path, propagates an identical safe edit to all owners or refuses before storing a token; red-first linked-document test per route.
- [ ] Classify release impact per tool (`change_signature_preview` and `bulk_replace_type_preview` included) before adding any refusal.

## Evidence

- Trigger -> harm: a file linked into a second project that does not bind the target is rewritten once, and that other project stops compiling.
- Call paths: `ChangeSignatureAddRemovePreviewBuilder` edits per `DocumentId` and emits one change per changed document; `SolutionDiffHelper.ComputeChangesAsync` refuses only when two owners both changed; `extract_shared_expression_to_helper_preview` scans one project.
- Source read, not reproduced for these routes (the parameter-object sibling was reproduced on 5.4.1). P1, reach L2, origin pre-existing, I5.
