# extract-method-inserts-into-wrong-same-named-type — Insert the extracted method into the selection's own type

**row:** `extract-method-inserts-into-wrong-same-named-type` · **pri:** `Medium` · **size:** `S` · **verified:** `76297c9a9f67074b4619c9d133412000ad892f43`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ExtractMethodService.cs:503`
- `tests/RoslynMcp.Tests/ExtractMethodTests.cs`

## Acceptance

- [ ] With two same-named types (nested, generic arity or two namespaces) in one file, the method lands in the selection's type; a red-first test compiles the result.

## Evidence

- Source read at 76297c9a, not reproduced. P1, reach L2, origin pre-existing, I5.
