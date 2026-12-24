# record-field-add-type-not-found-generic-message — Name the unresolved type in record_field_add_with_satellites_preview refusals

**row:** `record-field-add-type-not-found-generic-message` · **pri:** `Medium` · **size:** `M` · **verified:** `f45968955835e274198140aeebccec47e9ec31c1`

## Anchors

- `src/RoslynMcp.Roslyn/Services/SymbolRefactorService.cs:1565` — plain `KeyNotFoundException`.
- `src/RoslynMcp.Host.Stdio/Tools/ToolErrorHandler.cs:115` — non-public messages are sanitized.

## Acceptance

- [ ] An unknown type reports public correction guidance that names no path.
- [ ] The same call after an auto-reload keeps the `WorkspaceReloadedDuringCall` category.

## Evidence

- Trigger: a mistyped typeMetadataName. Harm: the caller cannot tell which input to correct. Experimental tool. P2, L2, origin pre-existing, I-row I5. By reading, not reproduced.
