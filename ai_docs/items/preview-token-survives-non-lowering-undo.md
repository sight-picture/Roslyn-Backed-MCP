# preview-token-survives-non-lowering-undo — preview-token-survives-non-lowering-undo

**row:** `preview-token-survives-non-lowering-undo` · **pri:** `Medium` · **size:** `S` · **verified:** `eaabcb3689bb91dbded80cac0f19d37eaf3fa74e` · **deps:** `undo-plan-token-version-equality-survives-undo`

## Anchors

- `src/RoslynMcp.Roslyn/Services/UndoService.cs`

## Evidence

Source trace only, not run (PR 2541 implementation and review). Remainder of `undo-plan-token-version-equality-survives-undo`: that change revokes outstanding preview tokens inside `WorkspaceManager.RestoreVersion`; undo paths that restore files without reaching it revoke nothing.

- Owned-file recovery passes `restoreVersion = null` when `diskOk` is false, so the version is never lowered.
- When `ReloadForRecoveryAsync` fails, `RestoreVersion` is not reached until a retry succeeds.
- Impact: a solution preview stored after apply A stays redeemable and can rewrite A's text after the undo (P1).
- Reach: L2 (foreign file change, partial restore, or failed recovery reload). Origin: pre-existing.

## Acceptance

- A preview token taken after apply A is refused after any undo that rewrote at least one file, whether or not the version was lowered.
- A regression test covers the partial-restore path and the failed-reload path, each seen red first.
