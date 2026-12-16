# organize-usings-drops-disabled-if-block — Keep disabled #if text when removing an unused using

**row:** `organize-usings-drops-disabled-if-block` · **pri:** `Medium` · **size:** `S`

## Anchors

- `src/RoslynMcp.Roslyn/Services/RefactoringService.cs:547`
- (new) `tests/RoslynMcp.Tests/OrganizeUsingsDisabledTextTests.cs`

## Acceptance

- [ ] Organizing a file with a disabled #if import before an unused using keeps the guarded block byte-identical; red-first test through the tool.

## Evidence

- Verified at syntax level only (RemoveNodes probe). P2, reach L2, origin pre-existing, I5.
