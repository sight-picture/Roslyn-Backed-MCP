# default-compile-items-flag-from-props-ignored — Read EnableDefaultCompileItems from the evaluated project, not the project XML

**row:** `default-compile-items-flag-from-props-ignored` · **pri:** `Medium` · **size:** `S` · **verified:** `ede86ab2942c7ad622d02fdb8522c6436f90c733`

## Anchors

- `src/RoslynMcp.Roslyn/Helpers/ProjectMetadataParser.cs:637`

## Acceptance

- [ ] A project that disables default compile items in Directory.Build.props keeps the Compile item a preview adds; red-first test.

## Evidence

- By reading `ProjectMetadataParser.cs:637-700`; not reproduced. P2, L2, pre-existing, I5.
