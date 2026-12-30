# out-of-memory-reported-as-retryable-internal-error — Name out-of-memory failures

**row:** `out-of-memory-reported-as-retryable-internal-error` · **pri:** `Medium` · **size:** `M` · **verified:** `a1018bd4fdcb9f57691dbcbb9ddfa4ab85685cc3`

## Anchors

- `src/RoslynMcp.Core/Services/PublicExceptionDetailPolicy.cs:14`
- `src/RoslynMcp.Host.Stdio/Tools/ToolErrorHandler.cs:424`

## Acceptance

- [ ] An out-of-memory failure tells the caller it was memory and does not advise an identical retry.
- [ ] Release class is settled first: new published text on a stable tool needs the next major or an operator ruling (docs/release-policy.md).

## Evidence

- I5: P2, L2, origin pre-existing error mapping.
- Under `DOTNET_GCHeapHardLimit` 2 GB on RoslynMcp.slnx with server GC, rename_preview out-of-memory returned a generic InternalError with "Retry once"; repeats kept failing.
