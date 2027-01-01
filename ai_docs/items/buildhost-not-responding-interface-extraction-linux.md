# buildhost-not-responding-interface-extraction-linux — BuildHost "not responding" fails an interface-extraction integration test on a Linux shard

**row:** `buildhost-not-responding-interface-extraction-linux` · **pri:** `Medium` · **size:** `M`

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
- 2027-01-01, PR 2541 (head f97992b9), run 53112952391, job `validate-leg (linux-1-of-5)` 164471029877: 1 of 1851 failed, `Extraction_Preserves_Header_Boundaries_Through_Serialized_Preview_And_Apply ("dependency-inversion",True,"primary-tight",False,"class")`, BuildHost not responding at the initial load, before any changed code ran. Not rerun; this red result stands as the record. The PR landed on a later head after the required base refresh.

## Notes

- 2026-12-10, PR #2318 (head 6cdb9a13), run 48577227612 attempt 1, job `validate-leg (windows-hosted-6-of-6)` 149261474860: the same failure on **hosted Windows**, so it is not Linux-only. 1 of 1315 failed — `Extraction_Preserves_Header_Boundaries_Through_Serialized_Preview_And_Apply ("cross-project",False,"block",False,"struct")`, `[BuildHost PID 4680] The BuildHost process is not responding` after loading four fixture projects (`BuildHost Runtime Version: .NET 11.0.1`, MSBuild 11.0.101), then `RPC channel closed; process exiting`.
- Attempt 2 on the same head (operator-approved single rerun): `validate` passed. The attempt 1 result stands as the red record.

2026-12-15, PR #2340 (head a0368a47, composite-apply message only), run 49698901935, job `validate-leg (windows-hosted-4-of-6)` 153091135300: 1 of 1205 failed, `("extract-and-wire",True,"multiline",False,"class")`, `[BuildHost PID 1228] The BuildHost process is not responding` after loading four fixture projects (BuildHost Runtime 11.0.1, MSBuild 11.0.101). Third occurrence on an unrelated diff. This red result stands as the record.

2026-12-16: also seen on a local Windows host: 6 failures in one rewrite-paths broad run and 4 in one workspace-lifecycle full run; diagnostic reruns passed. Cause not proven; the original red results stand.

2026-12-16, local Windows host, cross-project lane scoped run (head a6566c62): 1 of 892 failed, Extraction_Preserves_Header_Boundaries_Through_Serialized_Preview_And_Apply ("dependency-inversion",False,"line",False,"class"), [BuildHost PID 70556] The BuildHost process is not responding during workspace load. A diagnostic rerun of the class passed 21 of 21. The red result stands.

2026-12-17, PR #2380 (head 53275343, restore-drift version comparison only), run 50172758614, job validate-leg (windows-hosted-1-of-6): 1 of 1240 failed, Move_Preserves_File_Generation_Context_And_Declaration_Documentation (True,False,True) in CrossProjectReceivingNamespaceIntegrationTests:274 via AssertNativeContextAsync after workspace.ReloadAsync; [BuildHost PID 10160] not responding after loading Contracts and SampleLib, then RPC channel closed. Fourth hosted occurrence, now a second test class (so not specific to interface extraction). Local run of the class passed 51/51 twice. Diagnostic rerun of the failed job passed; this red result stands as the record.
