# move-type-to-project-consumer-namespace-repair — Repair or refuse consumers when move_type_to_project changes the namespace

**row:** `move-type-to-project-consumer-namespace-repair` · **pri:** `Medium` · **size:** `M` · **verified:** `bae0f4e6467cde7738fde2560f6296a3b44f2084`

## Anchors

- `src/RoslynMcp.Roslyn/Services/CrossProjectRefactoringService.cs:75-87` — the target namespace defaults to the target project's default namespace (`preserveNamespace=false`).
- `src/RoslynMcp.Roslyn/Services/CrossProjectRefactoringService.cs:97-126` — the preview writes the moved file, adds the project reference and edits or removes the source file only; no consumer document is changed.
- `src/RoslynMcp.Host.Stdio/Tools/CrossProjectRefactoringTools.cs:29-31` — parameter descriptions; no mention that consumers are not updated.
- `src/RoslynMcp.Roslyn/Services/NamespaceRelocationService.cs` — consumer binding repair used by `change_type_namespace_preview` (reuse candidate).

## Acceptance

- [ ] A consumer in the source project that refers to the moved type through `using Old;` (and a fully-qualified `Old.T` reference) binds to the moved type after the preview, or the preview refuses with a typed correction naming the affected consumers; red-first test on current code (preview silently leaves CS0246 errors).
- [ ] The preview `changes` lists every consumer file it edits; no silent partial result.
- [ ] `preserveNamespace=true` behavior is unchanged.

## Evidence

- Trigger -> harm: `move_type_to_project_preview` with the default `preserveNamespace=false` moves `Old.T` into the target project's namespace -> consumers still import `Old` and stop compiling after apply, and the preview diff shows no consumer change.
- Source re-derive at bae0f4e6: no consumer lookup or rewrite between `AddDocument` (:107) and `_previewStore.Store` (:124). Source evidence only; no regression run.
- Distinct from `move-type-to-project-source-dependency-gap` (moved type's own references) and `move-type-to-project-signature-dependency-edge` (project edges). P2, L1, pre-existing; tool is experimental.
