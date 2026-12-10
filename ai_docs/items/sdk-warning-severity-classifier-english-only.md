# sdk-warning-severity-classifier-english-only — Known SDK warnings stay errors on a non-English host

**row:** `sdk-warning-severity-classifier-english-only` · **pri:** `Low` · **size:** `S`

## Anchors

- `src/RoslynMcp.Roslyn/Helpers/WorkspaceDiagnosticSeverityClassifier.cs` — `IsKnownSdkWarning` matches English message text.

## Acceptance

- [ ] A known SDK warning is classified the same way under a non-English MSBuild culture (for example `de-DE`).
- [ ] An unknown failure keeps `Error`.

## Evidence

- 2026-12-10 cold review under `de-DE`: known SDK warnings stay `Error` and the workspace reports `isReady: false`.
- Impact P2; reach L2; origin pre-existing.

## Notes

- 2026-12-10: NuGet restore warnings (NU1510 included) are now classified from `project.assets.json` (`RestoreWarningDiagnostics`), independent of language. Only the `Microsoft.Build.Tasks.Git` missing-repository text match in `IsKnownSdkWarning` remains.
