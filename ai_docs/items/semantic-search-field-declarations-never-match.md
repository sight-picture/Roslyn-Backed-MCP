# semantic-search-field-declarations-never-match — semantic_search cannot match ordinary fields or field-like events

**row:** `semantic-search-field-declarations-never-match` · **pri:** `Medium` · **size:** `S` · **verified:** `b838be239bfe6b20f382811f5deb70bdd7af888b` · **deps:** `document-symbols-member-kinds-omitted`

## Anchors

- `src/RoslynMcp.Roslyn/Services/CodePatternAnalyzer.cs:286`
- `tests/RoslynMcp.Tests/SemanticSearchFallbackTests.cs`

## Acceptance

- [ ] A `semantic_search` query for private fields returns ordinary fields, one entry per variable, and field-like events are matchable.

## Evidence

- Impact: valid query silently omits results. Reach L0. Origin pre-existing. P2, I5. Call path: the walk visits `MemberDeclarationSyntax` only and `GetDeclaredSymbol` is null for field containers, so the `field` predicate (:337) matches enum members only.
- Found by cold review of the `analyze-snippet-declared-symbols-drop-fields` fix, which corrects the same mechanism elsewhere.
