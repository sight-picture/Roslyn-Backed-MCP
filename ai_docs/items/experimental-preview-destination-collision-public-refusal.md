# experimental-preview-destination-collision-public-refusal — Surface PublicInvalidOperationException on destination collisions in experimental previews

**row:** `experimental-preview-destination-collision-public-refusal` · **pri:** `Medium` · **size:** `M` · **verified:** `9b003261bd5856ff5bc227734d3a7a817df1f488`

## Anchors

- `src/RoslynMcp.Roslyn/Services/SymbolRefactorService.cs:1333,1342,1356`
- `src/RoslynMcp.Roslyn/Services/ParameterObjectService.cs:1299,1304`
- `tests/RoslynMcp.Tests/ParameterObjectPreviewTests.cs`

## Acceptance

- [ ] `split_service_with_di_preview` (`SymbolRefactorService`) and `parameter_object_preview` (`ParameterObjectService`) throw `PublicInvalidOperationException` on destination file collisions and use `FileSystemPath.Comparer`.
- [ ] Failing-before/passing-after tests confirm public refusal messages on destination collisions.

## Evidence

- Observed in `SymbolRefactorService.cs:1333,1342,1356` and `ParameterObjectService.cs:1299,1304` during `services-bulk-s2` planning: destination collision guards throw internal/plain `InvalidOperationException` (and `SymbolRefactorService` uses `OrdinalIgnoreCase`). Impact: P2, Reach: L2, Origin: pre-existing.
