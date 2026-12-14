# source-generated-documents-origin-and-meta — Tag source_generated_documents entries by origin and wrap in an envelope

**row:** `source-generated-documents-origin-and-meta` · **pri:** `Defer` · **size:** `S`

## Anchors

- `src/RoslynMcp.Roslyn/Services/WorkspaceManager.cs:840`

## Acceptance

- [ ] GlobalUsings.g.cs entries carry origin=msbuild (or are excluded)
- [ ] Response is an object with _meta

## Evidence

- source_generated_documents(W_RW) → bare array of 3 GlobalUsings.g.cs (MSBuild), no _meta. — see `ai_docs/audits/20260924-1305/report.md` (check C1) and `ai_docs/audits/20260924-1305/findings.json`

## Notes

5.x screen 3c090085. Live 5.4.1 source_generated_documents returned a bare array beginning with RoslynMcp.Core.GlobalUsings.g.cs. WorkspaceManager.cs:1074–1101 includes the obj fallback. WorkspaceTools.cs:535–547 and WorkspaceToolsIntegrationTests.cs:248 preserve array consumption. Required object with _meta changes the stable root shape, neither a same-shape correction nor caller-input redaction. Reopen for next approved major with ADR, migration note and both protocol eras. Keep origin classification and envelope together.
