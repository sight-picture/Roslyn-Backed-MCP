# scaffolding-tunit-rendering — Scaffold TUnit tests in TUnit projects

**row:** `scaffolding-tunit-rendering` · **pri:** `Medium` · **size:** `L` · **deps:** `scaffolding-test-project-evaluated-detection`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ScaffoldingService.cs`
- `src/RoslynMcp.Roslyn/Services/SingleTestScaffolder.cs`
- `src/RoslynMcp.Roslyn/Services/BatchTestScaffolder.cs`
- `src/RoslynMcp.Host.Stdio/Tools/ScaffoldingTools.cs`
- `src/RoslynMcp.Host.Stdio/Catalog/ServerSurfaceCatalog.Orchestration.cs`

## Acceptance

- [ ] Operator approves `testFramework=tunit` (new public value).
- [ ] `auto` and explicit `tunit` render TUnit for single, batch and first-test-file scaffolds, including static, inaccessible and private targets.
- [ ] TUnit-only projects are accepted and the guard that keeps them on the current behavior is removed; TUnit projects no longer get MSTest code.
- [ ] Output compiles against restored TUnit; tool, catalog and DTO text names TUnit.

## Evidence

- `ScaffoldingService.cs:101` (base 55a4e163): no TUnit renderer, so a TUnit project gets MSTest code. Impact: P2, Reach: L2, Origin: pre-existing.
- Split from `scaffolding-test-project-evaluated-detection` per its 2026-12-29 note.

## Context

The five files land together: the new public value, its renderer and the guard removal are one behavior; a partial set advertises TUnit without rendering it.
