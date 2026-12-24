# shared-expression-helper-name-misses-other-partial-imports — Check every partial declaration for a taken helper name

**row:** `shared-expression-helper-name-misses-other-partial-imports` · **pri:** `High` · **size:** `S` · **verified:** `32ea454ac03cc0df40a93116b2305983a5122ad1`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ExtractMethodService.cs:987` — `LookupSymbols` runs at one declaration closing brace, with the imports of that file only.
- `src/RoslynMcp.Roslyn/Services/ExtractMethodService.cs:930` — single call site, on the example declaration.

## Acceptance

- [ ] A partial type whose other file imports the helper name by `using static` and calls it unqualified is refused.
- [ ] A partial type without such an import still previews.

## Evidence

- Trigger: another part of the type has `using static X` with a method of the helper name. Harm: that unqualified call binds to the new helper and compiles. Experimental tool. P0, L2, origin pre-existing (the name check is partial), I-row I3. A probe during review of PR 2434 returned a token; applied behavior by reading.
