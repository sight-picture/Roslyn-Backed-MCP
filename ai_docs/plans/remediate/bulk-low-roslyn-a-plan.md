# Plan: bulk-low-roslyn-a

| Field | Value |
|---|---|
| cluster | 6 independent Low Roslyn rows |
| branch | `rem/bulk-low-roslyn-a` |
| worktree | `D:/Roslyn-Backed-MCP/.worktrees/bulk-low-roslyn-a` |
| commit shape | 1 plan commit + 1 commit per row (order below) |

## Rows and approach

| Row id | Fix | Primary tests |
|---|---|---|
| `scaffold-type-mixed-line-endings` | Replace `StringBuilder.AppendLine` for interface stubs with `\n`-only joins (content already uses LF). | `ScaffoldingIntegrationTests.Scaffold_Type_WithInterfaceImplementation_UsesLfOnly` |
| `workspace-reload-restore-failure-not-flagged` | Treat `project.assets.json` `logs` with `level: Error` as restore-required in `LoadAssetsPackageVersions`. | `RestoreStalenessDetectorTests.IsRestoreRequired_AssetsErrorLog_ReturnsTrue` |
| `movedecl-keepdirectives-empty-if-pairs` | Strip empty `#if`/`#endif` pairs from retained compilation units after `RemoveDeclaration`. | `MovedDeclarationFileOwnershipIntegrationTests` conditional assertion + `MovedDeclarationFileWriterTests` |
| `analyzer-shadow-resolve-swallows-io` | Rethrow `IOException` from shadow dependency `Resolve` (keep swallow for bad images). | `AnalyzerShadowLoaderLifecycleTests.ShadowLoader_LockedDependencyIOException_IsReported` |
| `file-watcher-degrade-on-ancestor-watch-failure` | Operator: keep fail-loud; document policy in class remarks (test already pins behavior). | `FileWatcherSharedWatcherTests.Watch_InotifyLimitOnSecondAncestor_*` |
| `workspace-finalizer-double-physical-resolution` | Pass first `PhysicalPathResolver.Resolve` result into `WorkspacePhysicalPathGuard` overload (no second resolve). | `WorkspacePhysicalPathGuardTests` + existing link refusal tests |

## Cluster integration filter

`FullyQualifiedName~ScaffoldingIntegrationTests.Scaffold_Type_WithInterfaceImplementation_UsesLfOnly|RestoreStalenessDetectorTests.IsRestoreRequired_AssetsErrorLog_ReturnsTrue|MovedDeclarationFileWriterTests|AnalyzerShadowLoaderLifecycleTests.ShadowLoader_LockedDependencyIOException_IsReported|FileWatcherSharedWatcherTests.Watch_InotifyLimitOnSecondAncestor|WorkspacePhysicalPathGuardTests|WorkspaceLoadLinkRefusalTests`

## Out of scope

- `backlog.md` edits (implement phase)
- File-watcher degrade mode (operator rejected)
- PR creation (orchestrator `/land --open-only`)