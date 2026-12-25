# msbuild-evaluation-invalid-project-file-unclassified — Classify an invalid project file in MSBuild evaluation tools

**row:** `msbuild-evaluation-invalid-project-file-unclassified` · **pri:** `Medium` · **size:** `M` · **verified:** `5a8f8bda0928a4113ad2ffcf011a1067f00583b8`

## Anchors

- `src/RoslynMcp.Roslyn/Services/MsBuildEvaluationService.cs:227` — `Evaluate` does not catch.
- `src/RoslynMcp.Roslyn/Helpers/MsBuildMetadataHelper.cs:115` — `IsInvalidProjectFailure`.

## Acceptance

- [ ] An evaluation tool on a project whose file stopped loading (for example a missing import) returns an actionable classified error; a test that fails on current code covers it.

## Evidence

- Trigger -> harm: a project file gains a missing import after load -> the tool fails without a reason the caller can act on.
- P2, reach L2, origin pre-existing, I5. Code reading on origin/main 5a8f8bda; the client-visible envelope was not observed.
