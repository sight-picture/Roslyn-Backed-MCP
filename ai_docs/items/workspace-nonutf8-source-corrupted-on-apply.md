# workspace-nonutf8-source-corrupted-on-apply — Keep the characters of BOM-less non-UTF-8 source files through apply

**row:** `workspace-nonutf8-source-corrupted-on-apply` · **pri:** `High` · **size:** `M` · **verified:** `f1d54b2a8630f09cb0c916fed80e89d38cf9f95d`

## Anchors

- `src/RoslynMcp.Roslyn/Services/WorkspaceSessionLoader.cs:87` — `MSBuildWorkspace.Create`; the loaded workspace supplies the decoded document text.
- `src/RoslynMcp.Roslyn/Services/DocumentSetPersistenceService.cs:347` — writes that text back.
- `src/RoslynMcp.Roslyn/Helpers/SourceFileEncoding.cs` — a BOM-less codepage file is treated as UTF-8 without BOM on write.
- `src/RoslynMcp.Roslyn/Services/SymbolRefactorService.cs:716` — `IsUnicodeTextFileAsync`, a guard on one route's non-source registration files only.

## Acceptance

- [ ] A BOM-less non-UTF-8 (Latin-1) source file rewritten by a preview and apply either keeps every untouched byte or is refused before any write; red-first test that runs where the default code page is UTF-8 (Linux).
- [ ] Every apply route that writes workspace document text is covered or listed with a verdict.

## Evidence

- Trigger -> harm: a BOM-less non-UTF-8 `.cs` file, a host whose default code page is UTF-8, then an apply that rewrites it -> non-ASCII characters are replaced by U+FFFD on disk.
- P0 (data corruption), reach L2, origin pre-existing, I3 stop-and-report: the fix is in workspace load or the apply/write layer, outside the lane that found it. Reported to the operator 2026-12-16.
- Confirmed for the `split_service_with_di_preview` source file by a probe in a local Linux SDK 10 container on base `ed35ec1b`. Other rewrite tools were not tested.
