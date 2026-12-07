# relocation-global-alias-qualified-reference-refusal — Repair alias-qualified consumers that see the old namespace only through another file's global alias

**row:** `relocation-global-alias-qualified-reference-refusal` · **pri:** `Medium` · **size:** `S` · **verified:** `bae0f4e6467cde7738fde2560f6296a3b44f2084`

## Anchors

- `src/RoslynMcp.Roslyn/Services/NamespaceRelocationService.cs:868-881` — final per-document binding check throws `BindingConflict()` when a marked reference no longer binds to the moved type.
- `src/RoslynMcp.Roslyn/Services/NamespaceRelocationService.cs:1316-1317` — `BindingConflict` refusal text.
- `tests/RoslynMcp.Tests/NamespaceRelocationTests.cs` — `Preview_Preserves_Original_Consumer_Bindings_UsesAliasOnlyReference` (file-local alias) and `_GlobalExternImportFromAnotherFile` (global import, not alias) are the nearest shapes.

## Acceptance

- [ ] Fixture: `Imports.cs` holds `global using A = Old;` (and the extern-alias variant `global using A = Dep::Old;`), a consumer in another file uses `A.Selected`, and `Old` keeps another type used through `A`. `change_type_namespace_preview` produces a preview whose consumer binds to `New.Selected`, keeps `A.Keep` on `Old`, and compiles; red-first on current code (refusal).
- [ ] When the old namespace empties, the existing retarget of the owning global directive still applies; no new refusal for the shapes the current tests pin.

## Evidence

- Trigger -> harm: relocating a type whose consumers spell it `A.Selected` through another file's global namespace alias, while the old namespace keeps other types -> the preview is refused with "could not preserve every consumer binding", so a valid relocation cannot be performed.
- Disclosed by the implementer of PR #2289 (fix round head 134ee1bc) as a remaining refusal outside the closed rows' acceptance; no test on main pins it (no `global using A =` alias fixture in `NamespaceRelocationTests.cs`). Source path re-derived at bae0f4e6; not reproduced by a run in this session.
- P2, L2, pre-existing (before PR #2289 alias-qualified references were not rewritten at all).
