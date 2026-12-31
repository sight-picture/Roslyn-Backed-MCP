# new-file-previews-accept-uncompiled-path — Refuse or warn when create_file or scaffold targets a path no project compiles

**row:** `new-file-previews-accept-uncompiled-path` · **pri:** `Medium` · **size:** `M` · **verified:** `ede86ab2942c7ad622d02fdb8522c6436f90c733`

## Anchors

- `src/RoslynMcp.Roslyn/Services/FileOperationService.cs:28`
- `src/RoslynMcp.Roslyn/Services/ScaffoldingService.cs`

## Acceptance

- [ ] A create_file or scaffold preview for a path outside every evaluated Compile glob says so; red-first test.

## Evidence

- Code reading during the linked-source plan (scaffold not run). P2, L2, pre-existing, I5. Reuse the compile-coverage helper from move-type-linked-source-leaves-compilation.
