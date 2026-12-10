# workspace-load-non-csharp-projects-silently-ready — VB and F# projects load without a diagnostic and report ready

**row:** `workspace-load-non-csharp-projects-silently-ready` · **pri:** `Low` · **size:** `M` · **verified:** `3784cb3bead923a5216ec6e5f932272b74d237c5`

## Anchors

- `src/RoslynMcp.Roslyn/Services/CompileCheckService.cs` — a project with no compilation snapshot only increments `UnavailableProjects`.
- `src/RoslynMcp.Roslyn/Services/WorkspaceSessionLoader.cs` — workspace load.

## Acceptance

- [ ] A solution with a `.vbproj` or `.fsproj` beside C# projects names the non-C# project in the workspace diagnostics (same skipped shape as other unsupported project types).
- [ ] `compile_check` on that solution does not fail only because of the skipped project.
- [ ] C# projects still load and compile.

## Evidence

- 2026-12-10, base `a2bec197`: `.vbproj` and `.fsproj` load with no diagnostic and `isReady: true`; `compile_check` returns `success: false`; `project_diagnostics` reports two `WORKSPACE001` errors.
- Impact P2; reach L2; origin pre-existing.
