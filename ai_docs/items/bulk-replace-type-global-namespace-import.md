# bulk-replace-type-global-namespace-import — Emit no invalid or redundant import from bulk_replace_type

**row:** `bulk-replace-type-global-namespace-import` · **pri:** `Medium` · **size:** `S` · **verified:** `32ea454ac03cc0df40a93116b2305983a5122ad1`

## Anchors

- `src/RoslynMcp.Roslyn/Services/BulkRefactoringService.cs:155` — imports `ContainingNamespace.ToDisplayString()`, which is `<global namespace>` for the global namespace.
- `src/RoslynMcp.Roslyn/Services/BulkRefactoringService.cs:162` — the in-scope test misses the current namespace for a base-list position.

## Acceptance

- [ ] Replacing `IG<POld>` with `IG<PNew>` on global-namespace types previews with a diff that adds no `using`.
- [ ] The same rewrite inside namespace `N` adds no `using N;`.

## Evidence

- Trigger: the replaced type is a type argument in a base list. Harm: in the global namespace the valid rewrite is refused (CS1001); in a named namespace a redundant import is added. P2, L2, origin pre-existing, I-row I5. Probed during review of PR 2434.
