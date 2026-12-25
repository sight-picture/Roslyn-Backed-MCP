# hand-rolled-preview-review-truncation — Flag truncation in the hand-rolled preview producers

**row:** `hand-rolled-preview-review-truncation` · **pri:** `Medium` · **size:** `L` · **verified:** `d8499094112cfdc4a7ef6449075772e628da47d8` · **deps:** `project-mutation-preview-truncated-diff-token`

## Anchors

- `src/RoslynMcp.Roslyn/Services/EditService.cs`
- `src/RoslynMcp.Roslyn/Services/ExtractMethodService.cs`
- `src/RoslynMcp.Roslyn/Services/RestructureService.cs`
- `src/RoslynMcp.Roslyn/Services/StringLiteralReplaceService.cs`
- `src/RoslynMcp.Roslyn/Services/ParameterObjectService.cs`

## Acceptance

- [ ] Each producer marks a preview truncated when its review cannot show every write, so apply refuses it unless forced; a test per producer fails on current code.

## Evidence

- P2, L2, pre-existing. Found by reading in the truncated-review plan; not reproduced.

## Context

- One mechanism in five producers: each renders its own diff and stores it without the truncation state, so one shared renderer change covers them together.
