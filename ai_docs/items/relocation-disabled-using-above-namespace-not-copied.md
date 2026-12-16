# relocation-disabled-using-above-namespace-not-copied — Copy a disabled #if using above the namespace to the moved file

**row:** `relocation-disabled-using-above-namespace-not-copied` · **pri:** `Medium` · **size:** `S` · **verified:** `76297c9a9f67074b4619c9d133412000ad892f43`

## Anchors

- `src/RoslynMcp.Roslyn/Helpers/MovedDeclarationFileWriter.cs:231`
- `tests/RoslynMcp.Tests/MovedDeclarationFileWriterTests.cs`

## Acceptance

- [ ] Moving a type from a file with a disabled #if using above the namespace yields a file that compiles with that symbol defined; red-first test.

## Evidence

- Writer probe during relocation planning. P2, reach L2, origin pre-existing, I5.
