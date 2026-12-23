# symbol-resolver-metadata-member-first-match — Refuse ambiguous metadata member lookup

**row:** `symbol-resolver-metadata-member-first-match` · **pri:** `Medium` · **size:** `M`

## Anchors

- `src/RoslynMcp.Roslyn/Helpers/SymbolResolver.cs:429`
- `tests/RoslynMcp.Tests/MetadataMemberSymbolHandleTests.cs` (extend)

## Acceptance

- [ ] A metadata-name lookup with multiple member overloads returns a disambiguation result or a typed ambiguity, never the first overload by enumeration order.
- [ ] Cover distinct overloads through the public caller while preserving exact candidate-handle resolution and existing NotFound categories.

## Evidence

- Metadata-handle implementation review on 2026-10-31 found `GetMembers(memberName).FirstOrDefault()` in the pre-existing metadata-name fallback. The exact-handle path avoids this fallback; the broad name path remains independently ambiguous.

## Notes

2026-12-23 screen at c73cbc82 (source read, nothing run): SymbolResolver.cs:429 takes GetMembers(memberName).FirstOrDefault() and feeds every metadataName locator; only find_references and go_to_definition pre-disambiguate. Stable symbol_info, find_implementations, rename_preview and other read/preview tools succeed with the first overload, so a typed ambiguity is success-to-error and a candidate envelope is a new shape: major under docs/release-policy.md Rule 1. Next-major trigger: schedule with the next major release.
