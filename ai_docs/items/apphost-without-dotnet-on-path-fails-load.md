# apphost-without-dotnet-on-path-fails-load — An executable launch with no dotnet on PATH and no DOTNET_ROOT fails every workspace_load

**row:** `apphost-without-dotnet-on-path-fails-load` · **pri:** `Medium` · **size:** `S` · **verified:** `a2bec1970f0a5b84f0785660e779ae10d67a71db`

## Anchors

- `src/RoslynMcp.Roslyn/MsBuildInitializer.cs:66-95` — `SelectSdkInstance` / `FirstSdkInstance` query MSBuildLocator, which finds dotnet only through DOTNET_ROOT, the process path or PATH.
- `src/RoslynMcp.Roslyn/Helpers/MsBuildUnavailableDiagnostic.cs:49` — `RuntimeDotnetRoot()` already derives the dotnet root of the running runtime.

## Acceptance

- [ ] A server started through its apphost / global-tool shim, with the runtime found only through the registered install location (no dotnet on PATH, no DOTNET_ROOT) and SDKs installed, loads a workspace.
- [ ] A spawned-host test covers that environment.
- [ ] Candidate fix to evaluate: seed DOTNET_ROOT from `RuntimeDotnetRoot()` before the first locator query.

## Evidence

- 2026-12-10 cold review of PR #2314: the released 5.3.0 `roslynmcp.exe` with dotnet stripped from PATH returns the generic `InvalidOperation`; with full PATH it loads. ADR 0052 records the residual.
- Impact P2; reach L2 (a global-tool install launched by a client with a minimal environment); origin pre-existing.
