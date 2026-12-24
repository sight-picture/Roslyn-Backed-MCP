# split-previews-drop-extern-alias-directives — Copy extern alias directives into split output

**row:** `split-previews-drop-extern-alias-directives` · **pri:** `Medium` · **size:** `S` · **verified:** `32ea454ac03cc0df40a93116b2305983a5122ad1`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ClassSplitOrchestrator.cs:182` — the new compilation unit gets usings only.
- `src/RoslynMcp.Roslyn/Services/SymbolRefactorService.cs:977` — `BuildPartitionFile` gets usings only.

## Acceptance

- [ ] Both split previews of a member using `Alias::Type` produce files that compile after apply.

## Evidence

- Trigger: a moved member uses an extern-aliased name. Harm: the generated file does not compile. P2, L2, origin pre-existing, I-row I5. By reading, not reproduced.
