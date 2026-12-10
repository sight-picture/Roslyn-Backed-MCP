# buildhost-not-responding-interface-extraction-linux — BuildHost "not responding" fails an interface-extraction integration test on a Linux shard

**row:** `buildhost-not-responding-interface-extraction-linux` · **pri:** `Medium` · **size:** `M` · **verified:** `7e0b0cd9bcd1d53c06575129129632b0aae4009b`

## Anchors

- `tests/RoslynMcp.Tests/TestInfrastructure/InterfaceExtractionTestContext.cs:58-73` — `AssertNativeContextAsync` asserts zero workspace error diagnostics after load.
- `tests/RoslynMcp.Tests/InterfaceBaseTypeInsertionIntegrationTests.cs:201,208` — `AssertHeaderPreservedAsync`.
- `src/RoslynMcp.Roslyn/Services/WorkspaceSessionLoader.cs` — MSBuildWorkspace open; BuildHost failures surface as workspace diagnostics.

## Acceptance

- [ ] Root cause of `[BuildHost PID n] The BuildHost process is not responding` during workspace load on hosted Linux is identified (BuildHost startup/response timeout under shard load, process contention, or a Roslyn BuildHost defect) with evidence.
- [ ] Either the cause is fixed (server or test infrastructure) or, if it is an upstream Roslyn BuildHost defect, the server reports it as a retryable workspace failure and the row records the upstream issue.
- [ ] The failing case is shown fixed by a deterministic reproduction or a recorded measurement, never by reruns.

## Evidence

- 2026-12-09, PR #2308 (head 374d7b4e, test-restore-only change), run 48430912336 attempt 1, job `validate-leg (linux-4-of-5)` 148757117840: 1 of 1490 failed — `Extraction_Preserves_Header_Boundaries_Through_Serialized_Preview_And_Apply ("dependency-inversion",True,"brace-leading",False,"class")`, `Assert.AreEqual(0, errors.Length)` with `Native errors: [BuildHost PID 13809] The BuildHost process is not responding. Process output: info: BuildHost Runtime Version: .NET 11.0.1 / Registered MSBuild 11.0.101 instance at /usr/share/dotnet/sdk/11.0.101 / Loading .../Contracts/Contracts.csproj`.
- Attempt 2 on the same head: the leg passed (intermittent).
- Not seen in runs 48424355255 (main dispatch, full Linux suite), 48416900304, 47980172504, 47971802826.
- Impact P2 (intermittent red on a required check; blocks merges until rerun); reach L1 on hosted Linux shards; origin pre-existing (unknown).
