# conditional-namespace-name-projection-other-routes — Keep a conditional namespace name in extract and cross-project output

**row:** `conditional-namespace-name-projection-other-routes` · **pri:** `Medium` · **size:** `M` · **verified:** `f45968955835e274198140aeebccec47e9ec31c1` · **deps:** `split-namespace-alternate-configuration`

## Anchors

- `src/RoslynMcp.Roslyn/Services/TypeExtractionService.cs:1235` — joins the active namespace token text.
- `src/RoslynMcp.Roslyn/Services/InterfaceExtractionService.cs:249` — reparses the joined name text.
- `src/RoslynMcp.Roslyn/Services/CrossProjectRefactoringService.cs:868` — takes the namespace from the symbol of the loaded build (callers at :78 and :791).

## Acceptance

- [ ] With a namespace name switched by `#if`, each route keeps the identity in both configurations or refuses before storing a token; red-first test per route.
- [ ] Unconditional namespaces produce the same output as before.
- [ ] Classify release impact per tool (`extract_type_preview` is stable) before adding a refusal.

## Evidence

- Trigger: the source namespace name differs by preprocessor branch. Harm: the generated type lands in the wrong namespace in the other build. P2, L2, origin pre-existing, I-row I5. By reading, not reproduced; the interface route is the least certain.
- `extract-type-conditional-namespace-layout-ownership` covers differing nesting only, not the name.
