# msbuild-evaluation-caches-failed-project-load — Do not cache a failed MSBuild project load

**row:** `msbuild-evaluation-caches-failed-project-load` · **pri:** `Medium` · **size:** `S` · **verified:** `ed35ec1bda3ec973c9084452a2024808cffb0a22`

## Anchors

- `src/RoslynMcp.Roslyn/Services/MsBuildEvaluationService.cs:154`
- `tests/RoslynMcp.Tests/MsBuildEvaluationServiceTests.cs`

## Acceptance

- [ ] After a failed load and a repaired project file at the same workspace version, the next query succeeds; red-first test.

## Evidence

- I5: P2, reach L2, origin pre-existing. Source read: ExecutionAndPublication Lazy stays in the bucket after it throws.
