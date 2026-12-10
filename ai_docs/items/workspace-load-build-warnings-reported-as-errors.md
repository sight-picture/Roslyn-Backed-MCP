# workspace-load-build-warnings-reported-as-errors — Report a build warning raised during a workspace load as a warning

**row:** `workspace-load-build-warnings-reported-as-errors` · **pri:** `Medium` · **size:** `M` · **verified:** `15a66236aa391686d1fe9e1c6d9e6a433de45388`

## Anchors

- `src/RoslynMcp.Roslyn/Helpers/WorkspaceDiagnosticSeverityClassifier.cs` — every `WorkspaceDiagnosticKind.Failure` is `Error` unless a known text matches.
- `src/RoslynMcp.Roslyn/Services/WorkspaceSessionLoader.cs` — the retained-fork check refuses on any such failure.
- `src/RoslynMcp.Roslyn/Helpers/RestoreWarningDiagnostics.cs` — covers NuGet restore warnings only.

## Acceptance

- [ ] An SDK or custom-target `<Warning>` raised during a load is reported as `Warning` and does not make `isReady` false.
- [ ] A retained fork is not refused for such a warning.
- [ ] A build error, including a warning promoted to an error, stays `Error`.

## Evidence

- 2026-12-10 cold review: a project with `<Warning Code="ABC1" Text="plain task warning"/>` before `CoreCompile` loaded as `[Error] ... plain task warning`. The fork refusal follows from the call path and was not run.
- Impact P2; reach L1; origin pre-existing.
