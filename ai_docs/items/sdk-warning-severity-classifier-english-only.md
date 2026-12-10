# sdk-warning-severity-classifier-english-only — Known SDK warnings stay errors on a non-English host

**row:** `sdk-warning-severity-classifier-english-only` · **pri:** `Low` · **size:** `S` · **verified:** `3784cb3bead923a5216ec6e5f932272b74d237c5`

## Anchors

- `src/RoslynMcp.Roslyn/Helpers/WorkspaceDiagnosticSeverityClassifier.cs` — `IsKnownSdkWarning` matches English message text.

## Acceptance

- [ ] A known SDK warning is classified the same way under a non-English MSBuild culture (for example `de-DE`).
- [ ] An unknown failure keeps `Error`.

## Evidence

- 2026-12-10 cold review under `de-DE`: known SDK warnings stay `Error` and the workspace reports `isReady: false`.
- Impact P2; reach L2; origin pre-existing.
