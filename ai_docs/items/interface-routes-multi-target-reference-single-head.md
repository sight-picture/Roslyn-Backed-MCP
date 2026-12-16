# interface-routes-multi-target-reference-single-head — Choose a compatible head for the interface-project edge

**row:** `interface-routes-multi-target-reference-single-head` · **pri:** `Medium` · **size:** `S` · **verified:** `be5b30ccdf5de43f9501329c71fc40735f873496`

## Anchors

- `src/RoslynMcp.Roslyn/Services/CrossProjectRefactoringService.cs:281`
- `src/RoslynMcp.Roslyn/Services/CrossProjectRefactoringService.cs:376`
- `src/RoslynMcp.Roslyn/Services/CrossProjectRefactoringService.cs:1028`
- `src/RoslynMcp.Roslyn/Services/CrossProjectRefactoringService.cs:692`
- `tests/RoslynMcp.Tests/InterfaceBaseTypeInsertionIntegrationTests.cs`

## Acceptance

- [ ] With a multi-targeted interface project, the source and consumer edges use the head compatible with each referencing project, or refuse; red-first test.

## Evidence

- Trigger -> harm: interface project multi-targeted -> the edge uses whichever head `ResolveProject` returned first, which the referencing project may not be able to build against.
- PR #2365 fixed the signature-dependency edges (`CompatibleHead` in `EnsureSignatureReferencesAsync`, shared with these routes) and the move route; the interface-project edge is unchanged. See also `InterfaceLinkedDocumentReconciler.cs:98`.
- P2, reach L2, origin pre-existing, I5. By source read; not reproduced.
