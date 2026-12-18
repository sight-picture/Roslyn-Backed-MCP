# restore-required-hint-error-severity-filter — Filter HasRestoreRequiredWorkspaceDiagnostics and BuildRestoreHint to Error severity

**row:** `restore-required-hint-error-severity-filter` · **pri:** `Medium` · **size:** `M` · **verified:** `9b003261bd5856ff5bc227734d3a7a817df1f488`

## Anchors

- `src/RoslynMcp.Roslyn/Services/RestoreStalenessDetector.cs:708-734`
- `src/RoslynMcp.Core/Models/WorkspaceStatusSummaryDto.cs:172-194`
- `tests/RoslynMcp.Tests/RestoreStalenessDetectorTests.cs`

## Acceptance

- [ ] `RestoreStalenessDetector.HasRestoreRequiredWorkspaceDiagnostics` and `WorkspaceStatusSummaryDto.BuildRestoreHint` count only `"Error"` severity diagnostics (ignoring `"Warning"`/`"Info"`) toward the 3-diagnostic `RestoreRequired` threshold.
- [ ] Failing-before/passing-after unit tests verify 3+ warning/info diagnostics containing `"could not be found"` do not trigger `RestoreRequired` or a restore hint.

## Evidence

- Observed in `RestoreStalenessDetector.cs:708-734` and `WorkspaceStatusSummaryDto.cs:172-194` during `load-build-warnings` planning: counts non-Error (`Warning`/`Info`) diagnostics toward the 3-diagnostic `RestoreRequired` threshold. Impact: P2, Reach: L2, Origin: pre-existing.
