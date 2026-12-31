# namespace-relocation-linked-file-listed-twice — Treat one physical file compiled by two projects as one match in change_type_namespace

**row:** `namespace-relocation-linked-file-listed-twice` · **pri:** `Medium` · **size:** `S` · **verified:** `ede86ab2942c7ad622d02fdb8522c6436f90c733`

## Anchors

- `src/RoslynMcp.Roslyn/Services/NamespaceRelocationService.cs:289`

## Acceptance

- [ ] A type in a file two projects compile is either relocated safely or refused with a reason that names the linking; red-first test.

## Evidence

- Reproduced during planning (`probe3.log`): "matched multiple files: X, X". P2, L2, pre-existing, I5.
