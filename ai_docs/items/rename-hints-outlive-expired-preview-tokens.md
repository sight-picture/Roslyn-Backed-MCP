# rename-hints-outlive-expired-preview-tokens — Release rename hints with their preview tokens

**row:** `rename-hints-outlive-expired-preview-tokens` · **pri:** `Medium` · **size:** `M` · **verified:** `ed35ec1bda3ec973c9084452a2024808cffb0a22`

## Anchors

- `src/RoslynMcp.Roslyn/Services/PostApplySymbolResolver.cs:12`
- `src/RoslynMcp.Roslyn/Services/RefactoringService.cs:115`

## Acceptance

- [ ] A hint is removed when its preview token is expired or evicted; red-first test on the hint count.

## Evidence

- I5: P2, reach L1, origin pre-existing. Source read.
