# edit-verify-misses-linked-owners-and-dependents — Expand EditService verify scope to linked owners and dependent projects

**row:** `edit-verify-misses-linked-owners-and-dependents` · **pri:** `Medium` · **size:** `S` · **verified:** `02b257bab53d6b13312068d6bc8af7c537d4f70a`

## Anchors

- `src/RoslynMcp.Roslyn/Services/EditService.cs:81`
- `src/RoslynMcp.Roslyn/Services/EditService.cs:178`
- `src/RoslynMcp.Roslyn/Services/EditService.cs:272`
- `tests/RoslynMcp.Tests/ApplyTextEditVerifyTests.cs:82`

## Acceptance

- [ ] `apply_text_edit` and `apply_multi_file_edit` with `verify: true` expand verification beyond the single edited project when the touched file is linked into other projects or when other loaded projects depend on an edited project (syncing linked sibling document text before compile verification; coordinate with `edit-linked-sibling-documents-stale-text` and `ApplyTextEditVerifyTests.cs:82` which pins `Verification.ProjectFilter == "SampleLib"` on `SampleSolution`, where `SampleTests` references `SampleLib`).
- [ ] Red-first regression tests covering linked-owner and dependent-project compile breakage under `verify: true` (and `autoRevertOnError: true`).

## Evidence

- Impact P2, reach L2, origin pre-existing (`I5`, observed during `apply-verify-scope` review of `apply-with-verify-misses-linked-owners-and-dependents`). Note stable-contract check on `VerifyOutcomeDto.ProjectFilter` for `apply_text_edit`.
