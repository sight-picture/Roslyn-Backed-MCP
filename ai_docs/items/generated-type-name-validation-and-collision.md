# generated-type-name-validation-and-collision — Validate generated type names used as file names

**row:** `generated-type-name-validation-and-collision` · **pri:** `High` · **size:** `M` · **verified:** `ed35ec1bda3ec973c9084452a2024808cffb0a22`

## Anchors

- `src/RoslynMcp.Roslyn/Services/InterfaceExtractionService.cs:107`
- `src/RoslynMcp.Roslyn/Services/SymbolRefactorService.cs:413`

## Acceptance

- [ ] Refuse a name that is not a C# identifier before any path is built, on every preview that derives a file name from a caller type name.
- [ ] Refuse a destination that already holds a file or workspace document.
- [ ] Check release impact against docs/release-policy.md.

## Evidence

- I5: impact P0, reach L3, origin pre-existing. Source read. Found during PR 2356.
