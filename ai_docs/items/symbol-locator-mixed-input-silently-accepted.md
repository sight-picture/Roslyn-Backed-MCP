# symbol-locator-mixed-input-silently-accepted — Reject mixed or partial symbol locators

**row:** `symbol-locator-mixed-input-silently-accepted` · **pri:** `Low` · **size:** `S`

## Anchors

- `src/RoslynMcp.Host.Stdio/Tools/SymbolLocatorFactory.cs:48`

## Acceptance

- [ ] test_related(metadataName + filePath, no line/col) → InvalidArgument naming the conflicting locators

## Evidence

- test_related(metadataName=SampleLib.Cat, filePath=…) accepted; metadataName wins. Related test-only row symbollocatorfactory-drift-tool-test-gap. — see `ai_docs/audits/20260924-1305/report.md` (check C4) and `ai_docs/audits/20260924-1305/findings.json`

## Notes

Reopened 2026-12-10 (operator decision: keep 5.4.0 compatible). The fix merged unreleased in d4b2f4df (commit 3eb915b9) and was reverted before release: it turned calls that succeeded (22 SymbolLocatorFactory.Create call sites) into InvalidArgument. Origin: pre-existing. For the next major, re-apply 3eb915b9.
