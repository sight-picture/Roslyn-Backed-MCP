# parameter-object-implicit-use-rebinding — Check whether parameter_object_preview lets a compiler-chosen use rebind

**row:** `parameter-object-implicit-use-rebinding` · **pri:** `Medium` · **size:** `S` · **verified:** `ede86ab2942c7ad622d02fdb8522c6436f90c733`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ParameterObjectService.cs:180`

## Acceptance

- [ ] An implicit use (collection Add, Deconstruct, query) of the grouped method is shown to be refused or preserved; red-first test if it rebinds.

## Evidence

- Source reading only, NOT reproduced: the service checks added errors and has no implicit-binding check. P1 if confirmed, L2, pre-existing, I5.
