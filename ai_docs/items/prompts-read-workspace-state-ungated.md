# prompts-read-workspace-state-ungated — Protect workspace reads made by prompts

**row:** `prompts-read-workspace-state-ungated` · **pri:** `Medium` · **size:** `L` · **verified:** `ed35ec1bda3ec973c9084452a2024808cffb0a22`

## Anchors

- `src/RoslynMcp.Host.Stdio/Prompts/RoslynPrompts.cs:259`
- `src/RoslynMcp.Host.Stdio/Prompts/RoslynPrompts.AnalysisWorkflows.cs:150`
- `src/RoslynMcp.Host.Stdio/Prompts/RoslynPrompts.RefactoringWorkflows.cs:196`
- `src/RoslynMcp.Host.Stdio/Tools/PromptShimTools.cs`

## Acceptance

- [ ] Reproduce a prompt reading during a reload, then give prompt reads the lifetime protection gated readers have.

## Evidence

- I5: P2, reach L2, origin pre-existing. Source read, not reproduced. Gating inside each prompt was rejected in planning (rate limit, timeout, non-reentrant lock).
