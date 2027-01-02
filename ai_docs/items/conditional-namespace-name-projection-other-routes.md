# conditional-namespace-name-projection-other-routes — Keep a conditional namespace name in interface and cross-project output

**row:** `conditional-namespace-name-projection-other-routes` · **pri:** `Medium` · **size:** `M`

## Anchors

- `src/RoslynMcp.Roslyn/Services/InterfaceExtractionService.cs:249` — reparses the joined name text.
- `src/RoslynMcp.Roslyn/Services/CrossProjectRefactoringService.cs:868` — takes the namespace from the symbol of the loaded build.

## Acceptance

- [ ] With a namespace name, layout or namespace-scoped using switched by `#if`, each route keeps identity and binding in both configurations or refuses before storing a token; red-first test per route.
- [ ] Unconditional namespaces produce the same output as before.
- [ ] Classify release impact per tool before adding a refusal.

## Evidence

- Trigger: the source namespace name, layout or scoped using differs by preprocessor branch. Harm: the generated type lands in the wrong namespace or binds differently in the other build. P2, L2, origin pre-existing, I5. By reading, not reproduced.
- The extract_type route shipped in PR 2560. move_type_to_project and change_type_namespace are NOT VERIFIED for switching layouts.
