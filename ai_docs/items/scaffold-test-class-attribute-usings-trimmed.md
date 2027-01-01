# scaffold-test-class-attribute-usings-trimmed — Scaffolded class attributes can lose the using they need

**row:** `scaffold-test-class-attribute-usings-trimmed` · **pri:** `Medium` · **size:** `S` · **verified:** `cf3b97988fed29118cb71821b34d31d196b73f2d`

## Anchors

- `src/RoslynMcp.Roslyn/Services/SingleTestScaffolder.cs` — `TrimUsingsToReferencedNamespaces`, `BuildSiblingFragments`.

## Acceptance

- [ ] A sibling class attribute that is carried into the scaffold and needs its own using compiles there; a test red on current code covers it.

## Evidence

- P1, reach L2, origin pre-existing, I5.
- Trigger -> harm: a sibling test class has a non-framework attribute from a namespace its base list and constructor do not use -> the scaffold copies the attribute without the using and does not compile.
- Call path: `BuildSiblingFragments` appends every non-framework entry of `ClassAttributes`; `TrimUsingsToReferencedNamespaces` looks at the base list and constructor parameters only. Read from the code, not run.
