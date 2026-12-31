# migrate-package-drops-reference-conditions — Keep conditions and per-variant metadata when migrating a package reference

**row:** `migrate-package-drops-reference-conditions` · **pri:** `Medium` · **size:** `M` · **verified:** `ede86ab2942c7ad622d02fdb8522c6436f90c733`

## Anchors

- `src/RoslynMcp.Roslyn/Services/PackageMigrationOrchestrator.cs:147`
- `src/RoslynMcp.Roslyn/Services/OrchestrationMsBuildXml.cs`

## Acceptance

- [ ] Conditioned and per-framework references keep their Condition and metadata after migration; red-first test.

## Evidence

- By reading `PackageMigrationOrchestrator.cs:147-177`: all matches are removed and one built from the first is added to an unconditional ItemGroup. Not reproduced. P2, L2, pre-existing, I5.
