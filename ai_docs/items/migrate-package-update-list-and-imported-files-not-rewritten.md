# migrate-package-update-list-and-imported-files-not-rewritten — migrate_package_preview leaves Update lists and imported-file Update items naming the old package

**row:** `migrate-package-update-list-and-imported-files-not-rewritten` · **pri:** `Medium` · **size:** `M` · **verified:** `ee926f14e9f390c1464bafdef35a45b985b4270f`

## Anchors

- `src/RoslynMcp.Roslyn/Services/PackageMigrationOrchestrator.cs`

## Acceptance

- [ ] An `Update="old;x"` list and an `Update="old"` in an imported file (e.g. `Directory.Build.targets`) are rewritten, or the preview refuses naming them.

## Evidence

- Source read 2026-12-31: the old id is matched exactly and only in project files, so that metadata keeps naming the old package after migration. Not probed. Impact: P2, Reach: L2, Origin: pre-existing.
