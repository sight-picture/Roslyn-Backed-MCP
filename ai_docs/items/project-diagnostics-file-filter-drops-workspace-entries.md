# project-diagnostics-file-filter-drops-workspace-entries — `project_diagnostics` with `file` omits workspace entries that carry only `filePath`

**row:** `project-diagnostics-file-filter-drops-workspace-entries` · **pri:** `Low` · **size:** `S` · **verified:** `3784cb3bead923a5216ec6e5f932272b74d237c5`

## Anchors

- `src/RoslynMcp.Roslyn/Services/DiagnosticQueryService.cs` — the workspace-diagnostic file scope matches `Location.FilePath` only.

## Acceptance

- [ ] The file scope matches `Location.FilePath`, else the entry's `FilePath`.
- [ ] A test filters by a skipped project's file and gets its entry.

## Evidence

- 2026-12-10 cold review: `project_diagnostics file=<project>` returns 0 entries for a skipped project, before and after the skipped-project fix.
- Impact P2; reach L2; origin pre-existing (`8b40e005`).
