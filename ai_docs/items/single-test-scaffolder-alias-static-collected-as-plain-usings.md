# single-test-scaffolder-alias-static-collected-as-plain-usings — SingleTestScaffolder emits alias/static sibling imports as plain usings

**row:** `single-test-scaffolder-alias-static-collected-as-plain-usings` · **pri:** `Low` · **size:** `S`

## Anchors

- `src/RoslynMcp.Roslyn/Services/SingleTestScaffolder.cs:1129-1132`

## Acceptance

- [ ] A sibling test file with `using Alias = X.Y;` or `using static X.Z;` does not produce a plain `using` of the aliased target in the scaffold; test covers both.
- [ ] The same holds for an alias or `using static` active only under a conditional compilation symbol of the test project, which the sibling parse now sees.

## Evidence

- reloc-b report sketch 5: `root.Usings.Select(u => u.Name?.ToString())` has no Alias/StaticKeyword filter.
