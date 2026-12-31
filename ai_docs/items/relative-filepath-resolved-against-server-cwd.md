# relative-filepath-resolved-against-server-cwd — Relative file paths fail with a misleading refusal

**row:** `relative-filepath-resolved-against-server-cwd` · **pri:** `Medium` · **size:** `M` · **verified:** `505adc630fbb8078926b1d5087cd971cc836dca7`

## Anchors

- `src/RoslynMcp.Roslyn/Helpers/SymbolResolver.cs:572-586`
- `src/RoslynMcp.Host.Stdio/Tools/ClientRootPathValidator.cs`
- `tests/RoslynMcp.Tests/ClientRootPathValidatorTests.cs`

## Acceptance

- [ ] A path relative to the loaded solution's folder reaches the same document as its absolute form on read tools.
- [ ] A relative path that resolves today (against the server's working directory) still reaches the same document.
- [ ] The sanctioned-root check runs on the resolved path; a relative path cannot leave the boundary.
- [ ] Changelog fragment. Changing refusal text instead would be major-only (release-policy compatibility rules).

## Evidence

- Server 5.6.0: `get_source_text` with a solution-relative path returns "not a document in the loaded workspace"; the same file relative to the server's working directory succeeds. `document_symbols` returns `FileNotFound`.
- 14 days to 2026-12-31: Antigravity sessions got "not a document" and "outside the configured sanctioned-root boundary" for in-workspace relative paths.

## Context

- Tool schemas say `filePath` is absolute; the refusals do not say the path was relative.
- `FindDocuments` resolves through `PhysicalPathResolver.Resolve`, which anchors on the process working directory.
- Write tools taking a relative path were not probed.
