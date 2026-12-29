# per-framework-project-reference-edit-throws — Reference edits over per-framework sibling ProjectReference items throw

**row:** `per-framework-project-reference-edit-throws` · **pri:** `Medium` · **size:** `S` · **verified:** `4a4300ec16fc08d18c272ea9f202838b5042914c`

## Anchors

- `src/RoslynMcp.Roslyn/Services/DocumentSetPersistenceService.cs` — `ApplyChangesAsync`, which calls `MSBuildWorkspace.TryApplyChanges`.

## Impact

P2 · L2 · pre-existing. A project that declares the same `ProjectReference` once per target framework cannot have that reference edited: the apply throws `Sequence contains no matching element`.

## Evidence

- 2026-12-29 remediation run: reproduced on base sources while implementing `project-reference-reload-embed-metadata`.

## Acceptance

- [ ] A reference edit on a multi-targeted project with per-framework sibling `ProjectReference` items applies, or returns a typed refusal that names the reference, with disk and workspace unchanged.
- [ ] A regression test fails on the current code with `Sequence contains no matching element`.
