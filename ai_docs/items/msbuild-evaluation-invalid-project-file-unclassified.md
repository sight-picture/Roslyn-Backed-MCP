# msbuild-evaluation-invalid-project-file-unclassified — Classify an invalid project file in MSBuild evaluation tools

**row:** `msbuild-evaluation-invalid-project-file-unclassified` · **pri:** `Medium` · **size:** `M` · **verified:** `58d2b3fb59b85950f6c45a90c7a3eedbc4391436`

## Anchors

- `src/RoslynMcp.Roslyn/Services/MsBuildEvaluationService.cs:224` — `Evaluate` does not catch.
- `src/RoslynMcp.Roslyn/Helpers/MsBuildMetadataHelper.cs:116` — `IsInvalidProjectFailure`.

## Acceptance

- [ ] An evaluation tool on a project whose file stopped loading (for example a missing import) returns an actionable classified error; a test that fails on current code covers it.

## Evidence

- Trigger -> harm: a project file gains a missing import after load -> the tool fails without a reason the caller can act on.
- P2, reach L2, origin pre-existing, I5. Code reading on origin/main 58d2b3fb; the client-visible envelope was not observed.
