# split-class-preview-overloaded-member-empty-refusal — split_class_preview refuses an overloaded member name with an empty list

**row:** `split-class-preview-overloaded-member-empty-refusal` · **pri:** `Medium` · **size:** `S` · **verified:** `ee926f14e9f390c1464bafdef35a45b985b4270f`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ClassSplitOrchestrator.cs`

## Acceptance

- [ ] Red first: an overloaded `memberName` either splits every overload or refuses with guidance naming the overload.
- [ ] A missing member still names the missing member.

## Evidence

- Source read 2026-12-31: `selectedMembers.Length != memberNames.Count` is true when one name matches two members, and `missingNames` is then empty, so the error is `Member(s) not found in 'T': `. Not reproduced. Impact: P2, Reach: L1, Origin: pre-existing.

## Notes

Closeout review 2026-12-31, by reading: worse case, `[M, Typo]` with two `M` overloads gives 2 == 2, so the preview succeeds and silently ignores `Typo` (ClassSplitOrchestrator.cs:67). Acceptance: every requested name must match.
