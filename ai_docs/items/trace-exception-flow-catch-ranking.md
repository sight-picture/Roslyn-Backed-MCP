# trace-exception-flow-catch-ranking — Rank trace_exception_flow catches by inheritance distance

**row:** `trace-exception-flow-catch-ranking` · **pri:** `Low` · **size:** `S`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ExceptionFlowService.cs:172`

## Acceptance

- [ ] trace(PublicInvalidOperationException) lists catch(InvalidOperationException) sites before catch(Exception)
- [ ] countOmitted reported per list

## Evidence

- trace(PublicInvalidOperationException, max 5) → 5× catch(System.Exception) although 9 catch(InvalidOperationException) sites exist. Prior trace-exception-flow-no-throwsite-half partially fixed (throw sites now present). — see `ai_docs/audits/20260924-1305/report.md` (check C1) and `ai_docs/audits/20260924-1305/findings.json`

## Notes

2026-12-06 closeout re-derive at bae0f4e6: the maxResults descriptions (src/RoslynMcp.Host.Stdio/Tools/ExceptionFlowTools.cs:42, src/RoslynMcp.Core/Services/IExceptionFlowService.cs:28) say it caps only the catch-site list, but ExceptionFlowService.cs:175-178 caps the catch and throw lists separately and countOmitted sums both. Fix both descriptions with this row's per-list countOmitted change (same cap semantics). Base-Exception catches already rank last (ExceptionFlowService.cs:171-173); inheritance-distance ranking is still open.
