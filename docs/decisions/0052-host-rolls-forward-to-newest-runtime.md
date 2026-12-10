# ADR 0052 — Run the net10.0 host on the newest installed .NET runtime

- **Status:** Accepted (2026-12-10)
- **Deciders:** repository maintainers; release class and envelope class by operator ruling (2026-12-09, 2026-12-10)
- **Scope:** the runtime the published host (and its `evaluate_csharp` script worker) runs on, the SDK the server registers for in-process MSBuild, and the SDK-floor CI lane
- **Supersedes:** nothing. Refines [ADR 0039](0039-dotnet-11-sdk-floor.md) § Compatibility ("needs only .NET 10")
- **Superseded by:** nothing. A future single-target `net11.0` major supersedes this ADR

## Context

The server targets `net10.0` (ADR 0039 kept it there). It evaluates MSBuild in-process through
`MSBuildLocator`, which only offers SDKs whose major version is at most the running runtime's
major. SDK 11's MSBuild targets `net11.0` only, so it cannot load into runtime 10.

The Roslyn BuildHost that compiles the workspace is a separate process that Roslyn already launches
with `--roll-forward LatestMajor`. Measured on a machine with SDK 10.0.405 and 11.0.101:

| Layer | Base host (runtime 10) | With `RollForward=LatestMajor` |
|---|---|---|
| Server in-process MSBuild (`evaluate_msbuild_property`, `evaluate_msbuild_items`, `get_msbuild_properties`, restore staleness, restore planning) | SDK 10.0.405, `LangVersion` 14.0 | SDK 11.0.101, `LangVersion` 15.0 |
| BuildHost compilation (`compile_check`, diagnostics) | SDK 11.0.101, C# 15.0 | SDK 11.0.101, C# 15.0 |
| `build_workspace` child `dotnet build` | SDK 11, C# 15.0 | SDK 11, C# 15.0 |
| Machine with SDK 11 and runtime 10 only | server throws: generic `InvalidOperation` | loads; all layers SDK 11 |
| Machine with SDK 11 only | host does not start (framework 10.0.0 missing) | loads; all layers SDK 11 |

So compilation of a single-target `net11.0` project was already correct. Only the server's
in-process evaluation disagreed with it, for every unpinned workspace on a machine that has SDK 11.

Roll-forward alone has a gap. The BuildHost resolves the SDK from the **project directory's**
`global.json`; the locator's default query resolves it from the server's working directory. With
the server's cwd outside a workspace pinned to SDK 10, a rolled-forward server would register
SDK 11 while the BuildHost honours the pin.

## Decision

1. Keep the target framework `net10.0` and set `<RollForward>LatestMajor</RollForward>` on the
   host project. The packed tool, the `dnx` launch and the test-bin copy of the host all carry it in
   their runtimeconfig. Moving to a single-target `net11.0` is a later **major** release.
2. The first MSBuild registration is anchored at the workspace being opened:
   `MsBuildInitializer.EnsureInitializedForWorkspaceLoad` queries with `WorkingDirectory` = the
   loaded file's directory, as the BuildHost resolves it. `WorkspaceSessionLoader` is its only
   caller; `EnsureInitialized()` (process working directory, `RegisterDefaults`) is unchanged for
   every other caller, all of which run after a load or have no workspace.
3. If that query fails (`InvalidOperationException` from the SDK resolver, typically a
   `global.json` pin the machine cannot satisfy), registration falls back to the SDK the server
   resolves from its own directory (`AppContext.BaseDirectory`), logs a fixed warning with no
   resolver text, and the load proceeds. The BuildHost then reports the pin through the
   `unresolvedSdk` field.
4. The `sdk-floor (11.0.100)` CI lane's test step sets `DOTNET_ROLL_FORWARD=LatestMajor` (step
   scope; restore and build keep their own runtime) and `ROSLYNMCP_EXPECT_RUNTIME_MAJOR=11`, fails
   closed unless a runtime 11 is installed, and runs
   `MsBuildRuntimeAgreementTests.FloorRuntime_RollsForwardToExpectedMajor`.
5. A first load that cannot select an MSBuild because the installation running the server has no SDK
   at or below the runtime's major.minor keeps the released `InvalidOperation` category, message and
   exception type, and gains the optional `msbuildUnavailable {runtimeVersion, remediation}` error
   field (operator decision 2026-12-09; additive under the release-policy error-envelope ruling). The
   cause is read from that installation's `sdk` directory, because the locator reports it exactly like
   an unsatisfiable `global.json` pin, or as an empty result.

### Rejected

| Option | Why not |
|---|---|
| Multi-target `net10.0;net11.0`, or `net11.0` only | Changes the runtime prerequisite for installed users; operator ruling 2026-12-09 keeps `net10.0` and makes the `net11.0` move a major. |
| `MSBuildLocator.AllowQueryAllRuntimeVersions` | Offers SDK 11 on runtime 10, but SDK 11's MSBuild cannot load into runtime 10. |
| Warn about the mismatch only | Never fixes the disagreement and adds new message text. |
| Move the registration call inside the loader's failure handling | The locator's failure classifies as `InvalidOperation`, so the `unresolvedSdk` field (emitted on `InternalError`) would be lost. |

## Release classification

- **5.4.0, minor** (operator ruling 2026-12-09). No tool, resource or prompt shape, text or id
  changes.
- In-process evaluation values become those of the SDK that compiles and builds the workspace:
  a correction under release-policy Rule 1.
- The runtime prerequisite widens: the host runs on .NET 10 or any later installed GA runtime.
- **Behaviour change, recorded:** where a newer GA runtime is installed, the server process and the
  `evaluate_csharp` script worker (which relaunches the host assembly with the same runtimeconfig)
  run on it. Scripts see that runtime's BCL behaviour and `Environment.Version`. Measured: the
  default launch evaluates `Environment.Version` as 11.0.1; with `DOTNET_ROLL_FORWARD=Minor`,
  10.0.16.
- **Error envelope, ruled minor** (operator ruling 2026-12-10). On the process's first load of a
  workspace whose `global.json` pins an unresolvable SDK, with the server's working directory
  **inside** that workspace, `workspace_load` returned a generic `InvalidOperation` (the locator
  threw before the loader's diagnostic attach). It now returns the `InternalError` envelope plus
  `unresolvedSdk`, which is exactly what the server already returned for the same failure when its
  working directory was elsewhere. Release-policy Rule 1 calls a changed error category major;
  the ruling treats this as converging two envelopes for one failure onto the released shape.
  Wire evidence: `MsBuildRuntimeAgreementTests.FirstLoad_UnresolvablePin_KeepsUnresolvedSdkEnvelope`
  covers this first-load path with a spawned host from both working directories, in the 2026-07-28
  request-scoped era only. `WorkspaceUnresolvedSdkWireTests` covers the same envelope on both
  protocol eras, but in-process, where MSBuild is already registered, so it does not reach this path.

## Consumer migration

- Nothing is required. To keep the server on .NET 10 when a newer runtime is installed, set
  `DOTNET_ROLL_FORWARD=Minor` in the server's environment (the variable overrides the
  runtimeconfig). That opt-out reintroduces the disagreement for workspaces that use a newer SDK
  (see Residuals).
- A client that matched the generic `InvalidOperation` for the cwd-inside unresolvable-pin case
  should read `category: InternalError` with `unresolvedSdk` instead.

## Coverage

| Where | What runs on runtime 11 |
|---|---|
| `sdk-floor (11.0.100)` | The floor filter's in-process tests (testhost rolled forward by the step env); T1c proves the roll and the SDK 11 MSBuild location. |
| Every validate leg (10.x and 11.x installed) | Every spawned-host test and every script-worker test: the test bin's copy of `RoslynMcp.Host.Stdio.runtimeconfig.json` carries `LatestMajor`. Includes `MsBuildRuntimeAgreementTests` T1, T1b, T1d and `McpLoggingLifecycleWireTests`. |
| Every validate leg | In-process suite tests stay on runtime 10. |

## Residuals

| Residual | Tracking |
|---|---|
| Single-target projects only: the `net11.0` instance of a `net10.0;net11.0` project still compiles at C# 14 in the workspace while `dotnet build` uses C# 15. Both hosts behave the same. | Row `multitarget-net11-instance-compiles-at-csharp14` |
| Registration is process-wide and anchored at the **first** loaded workspace. A later workspace whose `global.json` pins a different SDK is evaluated in-process with the first workspace's SDK while its BuildHost honours its own pin. | Row `msbuild-registration-process-wide-vs-workspace-globaljson` |
| Under `DOTNET_ROLL_FORWARD=Minor`, a workspace pinned to SDK 11 is evaluated in-process with SDK 10 (C# 14) while the BuildHost compiles with SDK 11 (C# 15). Silent; the opt-out's documented cost. | None (accepted) |
| A server not started with the `dotnet` command, with neither `PATH` nor `DOTNET_ROOT` locating dotnet, cannot pick up a newly installed SDK by loading again: `MSBuildLocator` caches its search for dotnet for the process lifetime. It needs a restart with one of them set, which the `msbuildUnavailable` remediation says. | None (locator behaviour) |
| Pre-existing: an apphost launch (for example the global-tool shim) with no dotnet on `PATH` and no `DOTNET_ROOT` fails `workspace_load` with the generic `InvalidOperation`, and no `msbuildUnavailable`, even when SDKs are installed; released 5.3.0 behaves the same. | None (pre-existing) |
| The Docker image's runtime stage is still `sdk:10.0`, so `net11.0` workspaces cannot restore or build in the container. Moving it to `sdk:11.0` needs this ADR's roll-forward (that image has no .NET 10 runtime). | Row `docker-runtime-sdk-11` |
| The server can run on GA majors not yet tested (12 and later; prereleases are excluded by `LatestMajor`). | Opt-out above |
| A rolled-forward runtime may lose part of the ReadyToRun cold-start benefit. Measured on a non-ReadyToRun build: `initialize` median 399 ms on runtime 11 vs 512 ms on runtime 10. The published ReadyToRun build was not measured. | None |

## References

- [ADR 0039](0039-dotnet-11-sdk-floor.md): SDK floor 11.0.100, target `net10.0`.
- `src/RoslynMcp.Host.Stdio/RoslynMcp.Host.Stdio.csproj`, `src/RoslynMcp.Roslyn/MsBuildInitializer.cs`,
  `src/RoslynMcp.Roslyn/Services/WorkspaceSessionLoader.cs`.
- `tests/RoslynMcp.Tests/MsBuildRuntimeAgreementTests.cs`,
  `tests/RoslynMcp.Tests/CiRunnerParityContractTests.cs` (`DeclaredSdkFloor_HasAnExactBoundedCompatibilityJob`).
- [Release policy](../release-policy.md) § Corrections And Security Removals.
