# promotion-tier-orchestration-batch-1 — Promote qualifying experimental tools in the Orchestration catalog partial (batch 1 of 2)

**row:** `promotion-tier-orchestration-batch-1` · **pri:** `Medium` · **size:** `S`

## Anchors

- `src/RoslynMcp.Host.Stdio/Tools/CrossProjectRefactoringTools.cs`

## Acceptance

- [ ] Each tool in this batch that the REFRESHED scorecard qualifies is promoted experimental -> stable: the `[McpToolMetadata]` tier argument and the matching `ServerSurfaceCatalog.Orchestration.cs` `Tool(...)` row change together.
- [ ] A tool the refreshed scorecard does NOT qualify stays experimental and the row records why — this batch is a bounded promotion opportunity, not a mandate to promote all its candidates.
- [ ] The surface-count paragraphs in `README.md` and `src/RoslynMcp.Host.Stdio/README.md` and the `README.md` stable-only "currently N callable tools" sentence are re-derived from the live catalog so `ReadmeSurfaceCountTests` stays green.

## Evidence

Candidate experimental tools in this batch (measured on `main` 2026-09-02):

- `CrossProjectRefactoringTools` — `move_type_to_project_preview`, `extract_interface_cross_project_preview`, `dependency_inversion_preview`
- `OrchestrationTools` — `migrate_package_preview`, `split_class_preview`, `extract_and_wire_interface_preview`, `apply_composite_preview`
- `ProjectMutationTools` — `add_central_package_version_preview`, `apply_project_mutation`

Batch candidates: **9**. Whole surface at split time: 174 tools = 113 stable + 61 experimental.

## Context

Split from `promotion-tier-batches-post-refresh` (2026-09-02), itself split from `promotion-tier-execution-batch`.

**Dep-blocked by design.** Which tools qualify is decided by the refreshed scorecard, so `promotion-scorecard-refresh-toplevel-run` must land first. Do not promote from the stale v1.38.1 snapshot.

**Batching rule:** one `ServerSurfaceCatalog.*.cs` partial and at most three `Tools/*.cs` files per batch. The partials are an addenda-listed **hotspot** — at most one catalog-touching initiative per wave, so these batches must not run concurrently with each other or any other catalog-touching row.

**Gate-forced companions.** A tier change edits the `[McpToolMetadata]` tier on the `Tools/*.cs` method and the matching `ServerSurfaceCatalog.*.cs` `Tool(...)` row together (`tests/RoslynMcp.Tests/SurfaceCatalogTests.cs` fails on a tier mismatch). README companions and their gates are listed once in `ai_docs/prompts/backlog-sweep-addenda.md` § `mandatory_companion_files`; `backlog.mjs audit` expands them for this row.

Ship via the `/promote-tier` skill (`.claude/skills/promote-tier/SKILL.md`).

## Notes

Unblocked 2026-11-20: scorecard refreshed from a --full surface-test run against server 5.1.1 (audit-reports/_latest-promotion-scorecard.json: promote 24 = 10 tools + 14 prompts, keep-experimental 57, needs-more-evidence 4, blocked 1). Re-derive this batch's candidate list from that scorecard before promoting; the quorum rule (two workspaces) and docs/release-policy.md still apply, and this run covers one workspace.
