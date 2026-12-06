# composite-newer-format-specific-refusal — Specific refusal for newer or unreadable composite record

**row:** `composite-newer-format-specific-refusal` · **pri:** `Low` · **size:** `S`

## Anchors

- `src/RoslynMcp.Host.Stdio/Tools/ToolDispatch.cs`

## Acceptance

- [ ] A null `TryPeek` for a newer-format or unreadable composite record surfaces the real reason instead of the generic "workspace was reloaded" text, and the dead gated==claimed check in disk mode is removed or made live.

## Evidence

- Row text from PR 2006 follow-up filing. Detail file added 2026-12-05 because the lint requires one for a code-touching row; the premise was not re-derived.
