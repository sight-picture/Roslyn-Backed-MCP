# extract-type-preview-type-name-first-match — Refuse or address an ambiguous typeName in extract_type_preview

**row:** `extract-type-preview-type-name-first-match` · **pri:** `Medium` · **size:** `S` · **verified:** `24f07ddac36f7766c6d34a349a850ad8d4c1e0b8` · **deps:** `cross-project-type-name-first-match`

## Anchors

- `src/RoslynMcp.Roslyn/Services/TypeExtractionService.cs:46`

## Acceptance

- [ ] extract_type_preview does not choose among same-named types by source order.
- [ ] An ambiguity refusal uses an empty previewToken plus guidanceMessage and names a supported way to address one declaration.

## Evidence

- Trigger -> harm: Foo and Foo<T>, or A.Foo and B.Foo, in one file -> the first declaration is extracted with no notice.
- P2, reach L2, origin pre-existing, I5. Code reading on 24f07dda.
- Decision needed: accepting a namespace-qualified or nested name is public input that cannot be withdrawn within 5.x.
