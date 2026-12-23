# fork-apply-refusal-path-assert-vacuous — Make the fork refusal path-absence assert able to fail

**row:** `fork-apply-refusal-path-assert-vacuous` · **pri:** `Low` · **size:** `S` · **verified:** `8c967ddba4d461bb3e481433583adbbf001373d8`

## Anchors

- `tests/RoslynMcp.Tests/Workspace/WorkspaceForkApplyTests.cs:651`

## Acceptance

- [ ] The assert compares the decoded `message` string, and goes red on Windows when the message contains `RootPath`.

## Evidence

- `json` is `GetRawText()`, so Windows backslashes are escaped and `Contains(RootPath)` is always false. P2 test defect, pre-existing (I5). Found while planning #2404.
