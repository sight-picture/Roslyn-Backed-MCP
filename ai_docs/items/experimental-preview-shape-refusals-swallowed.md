# experimental-preview-shape-refusals-swallowed — Surface public refusals for non-collision shape guards

**row:** `experimental-preview-shape-refusals-swallowed` · **pri:** `Medium` · **size:** `M` · **verified:** `9d94d4619ccf0bc6580748b80af60e50d7411298`

## Anchors

- `src/RoslynMcp.Roslyn/Services/SymbolRefactorService.cs:1305`
- `src/RoslynMcp.Roslyn/Services/SymbolRefactorService.cs:1351`
- `src/RoslynMcp.Roslyn/Services/ParameterObjectService.cs:93`
- `tests/RoslynMcp.Tests/ParameterObjectPreviewTests.cs`

## Acceptance

- [ ] Request-shape refusals in `split_service_with_di_preview` and `parameter_object_preview` reach the client as `PublicInvalidOperationException` with path-free messages; the sweep covers every refusal in both services.
- [ ] Red-first tests assert the public type and message.

## Evidence

- Named by the planner of `experimental-preview-destination-collision-public-refusal` (remediation 2026-12-23): internal exception types are masked at the wire. Read from source, not reproduced. P2, reach L2, origin pre-existing (I5). Related: `parameter-object-preview-refusal-reason`.
