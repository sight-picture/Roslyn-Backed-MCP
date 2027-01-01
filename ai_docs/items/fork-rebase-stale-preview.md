# fork-rebase-stale-preview — Rebase a representable stale preview in fork apply

**row:** `fork-rebase-stale-preview` · **pri:** `Medium` · **size:** `M` · **verified:** `777d1e1ac961e34c575fab55694386126ee4aec0` · **deps:** `fork-replay-reviewed-project-file-effects`

## Anchors

- `src/RoslynMcp.Roslyn/Services/WorkspaceForkApplyService.cs:323-325` — strict version refusal.
- `src/RoslynMcp.Roslyn/Services/RefactoringService.cs:1009` — reuse `RebaseModifiedSolutionOntoCurrentAsync`.
- `tests/RoslynMcp.Tests/Workspace/WorkspaceForkGraphReplayTests.cs`

## Acceptance

- [ ] A representable ordinary preview (with and without reference changes) from an earlier source version replays on current state; sibling edits and reference metadata survive; the physical plan is built from the rebased snapshot before copy.
- [ ] Rebase conflicts refuse before copy with an actionable public error (`PreviewRebaseConflictException` never reaches the host); the token is not consumed.
- [ ] Rebase, sibling-format, reload, expiry and truncated-plus-force tests: red on base or recorded passing control; a later source apply equals the fork and undo restores.
- [ ] [R1-note] New refusals carry release-policy before/after wire evidence.
- [ ] ADR plus CHANGELOG migration note for rebasing instead of refusing.

## Evidence

- Split from `restore-fork-reviewed-project-graph`.
- `PreviewStore.DefaultMaxVersionSpan = 1` bounds how stale a token can be; do not widen it.
