# split-disabled-namespace-extern-alias-dropped — Keep a disabled-branch namespace extern alias in split output

**row:** `split-disabled-namespace-extern-alias-dropped` · **pri:** `Medium` · **size:** `S` · **verified:** `359630c701147b4ec360cea3976f2a4dc782424a`

## Anchors

- `src/RoslynMcp.Roslyn/Helpers/TriviaNormalizationHelper.cs:59` — `CopyNamespaceExterns` skips scopes with `Externs.Count == 0`, so disabled text is never carried.

## Acceptance

- [ ] A namespace-scoped `#if X extern alias Lib; #endif` with X off keeps the block in both split outputs, and the output compiles with X on.

## Evidence

- Trigger: the only namespace-scoped extern alias sits in a disabled branch. Harm: the generated file fails to compile in the other configuration. P2, L2, origin pre-existing, I-row I5. Found in review of PR #2440; source read, not reproduced.
