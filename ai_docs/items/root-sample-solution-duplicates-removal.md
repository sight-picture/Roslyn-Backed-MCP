# root-sample-solution-duplicates-removal — Delete the stale root sample duplicates

**row:** `root-sample-solution-duplicates-removal` · **pri:** `Low` · **size:** `L`


## Anchors

- `SampleSolution.slnx`
- `SampleApp/`
- `SampleLib/`
- `SampleLib.Generators/`
- `SampleLib.Tests/`
- `RoslynMcp.slnx`

## Acceptance

- [ ] Repo root holds exactly one .slnx (RoslynMcp.slnx).
- [ ] Full test run green; CI restore of samples/SampleSolution unaffected.
- [ ] A guard test or verifier asserts a single root solution.

## Evidence

- TestFixtureFileSystem.FindFixturePath only resolves samples/<fixture>/; ci.yml restores samples/SampleSolution; audit run2-stdout.jsonl:3 reported two candidate solutions. (doc-audit 2026-09-23)
Forcing shape: one mechanical deletion of a single duplicate fixture tree (21 files, one regression shape); splitting would leave a half-deleted solution, so keep whole.

## Notes

Merged duplicate row root-sample-solution-tree-duplicate (doc-audit 2026-12-19). Extra acceptance from it: workspace auto-discovery at the repo root finds only RoslynMcp.slnx. Extra evidence: ai_docs/audits/20260924-1305/report.md check C6 and findings.json; root SampleApp/Program.cs differs from the samples/SampleSolution copy; no eng/, .github/ or justfile references.
