# relocation-disabled-using-above-namespace-not-copied — Copy a disabled #if using above the namespace to the moved file

**row:** `relocation-disabled-using-above-namespace-not-copied` · **pri:** `Medium` · **size:** `S` · **verified:** `76297c9a9f67074b4619c9d133412000ad892f43`

## Anchors

- `src/RoslynMcp.Roslyn/Helpers/MovedDeclarationFileWriter.cs:231`
- `tests/RoslynMcp.Tests/MovedDeclarationFileWriterTests.cs`

## Acceptance

- [ ] Moving a type from a file with a disabled #if using above the namespace yields a file that compiles with that symbol defined; red-first test.

## Evidence

- Writer probe during relocation planning. P2, reach L2, origin pre-existing, I5.

## Notes

2026-12-16, by reading only, reproduce before fixing: (1) a global-namespace type moved into a namespace with a file-level #if group can get the namespace line inside the branch; (2) an extern directive that is not emitted but shares an #if block with the following using can leave an unbalanced directive boundary in the moved file.
