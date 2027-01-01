# project-mutation-non-utf8-corruption — Refuse a project mutation that would corrupt a non-UTF-8 file

**row:** `project-mutation-non-utf8-corruption` · **pri:** `Medium` · **size:** `S` · **verified:** `777d1e1ac961e34c575fab55694386126ee4aec0`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ProjectMutationService.cs:712-717`
- `src/RoslynMcp.Roslyn/Services/ProjectMutationService.cs:780`

## Acceptance

- [ ] A csproj or props file without BOM holding non-UTF-8 text is refused before a token is stored, or round-trips byte-exact; reuse the `SourceFileEncoding.IsLosslessUnicode` guard other write paths use.
- [ ] Regression test red on old code.

## Evidence

- Finding: P0, reach L3, origin pre-existing, I5. Trigger -> harm: preview then apply on such a file writes U+FFFD over the original characters.
- Source trace only (planner and implementer); not reproduced.
