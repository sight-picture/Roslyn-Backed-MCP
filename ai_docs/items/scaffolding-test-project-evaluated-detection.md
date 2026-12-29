# scaffolding-test-project-evaluated-detection — Detect test projects and frameworks in ScaffoldingService from evaluated metadata

**row:** `scaffolding-test-project-evaluated-detection` · **pri:** `Medium` · **size:** `M` · **deps:** `evaluated-test-project-classification`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ScaffoldingService.cs:76-104,109-150`
- `tests/RoslynMcp.Tests/ScaffoldingIntegrationTests.cs`

## Acceptance

- [ ] `ScaffoldingService.ValidateIsTestProject` and `DetectTestFrameworkFromProjectFile` use evaluated project metadata (`ProjectStatusDto.IsTestProject` / evaluated package references) instead of raw `.csproj` XML, supporting `Directory.Build.props`, MSBuild conditions, and `TUnit`.
- [ ] Failing-before/passing-after regression tests cover `Directory.Build.props`-inherited test SDKs and `TUnit`.

## Evidence

- Observed in `src/RoslynMcp.Roslyn/Services/ScaffoldingService.cs:76-104,109-150` during `msbuild-evaluated-policy` planning: raw `.csproj` XML scan ignores `Directory.Build.props`, MSBuild conditions, and `TUnit`. Impact: P2, Reach: L1, Origin: pre-existing.

## Notes

2026-12-23 (base 9d94d461), operator ruling needed. Attempt: planned from source reading; nothing built. (1) ValidateIsTestProject accepts any authored PackageReference, including a Condition=false one; deciding from evaluated references turns today's success into a refusal, which is major under docs/release-policy.md (Rule 1 covers only incorrect results with the same shape and error categories). Recommend a dated exception. (2) TUnit support needs a new renderer and testFramework=tunit (today mstest|xunit|nunit|auto): recommend a separate feature row and dropping TUnit from this row's acceptance. Impact: P2, reach L1, origin pre-existing.

Operator 2026-12-23: no major releases yet; skip work that would trigger a major in this repo. No 5.x exception was granted.

2026-12-29: unblocked. An additive design needs no major release: allow when any evaluated status entry of the file is a test, otherwise keep today's XML check and refusal (operator 2026-12-29: conditioned-out test projects keep being accepted). Framework detection: authored XML naming xunit/nunit/mstest decides, else evaluated names. This supersedes the refusal concern in the 2026-12-23 note. TUnit rendering (a new testFramework value) stays undecided: split it to its own row rather than block this one. Signature change also touches tests/RoslynMcp.Tests/TestData/invalid-operation-construction-baseline.json and BatchTestScaffolder.cs.
