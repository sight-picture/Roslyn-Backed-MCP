# release-cut-resume-install-canary — Track the release install canary through resume

**row:** `release-cut-resume-install-canary` · **pri:** `Medium` · **size:** `S` · **verified:** `bae0f4e6467cde7738fde2560f6296a3b44f2084`

## Anchors

- `.claude/skills/release-cut/SKILL.md:52–60`
- `.claude/skills/release-cut/SKILL.md:423`
- `.claude/skills/release-cut/SKILL.md:471–473`

## Acceptance

- [ ] Distinguish successful install verification from the independently required pinned startup canary when a release is resumed. Keep evidence bound to the actual release and installed version.
- [ ] Exercise an interruption after install verification and before the canary, with a complete tag and no release worktree. Resume the pending canary without recalculating the bump or repeating completed work. A completed control skips both.

## Evidence

- L1, pre-existing, P2. In `bfb8ab63bdce9ea6840fc4792b14275673a63b0a`, Step 1 and Step 6 infer completion from the current tag and `verify-install-layers.ps1` exit 0, and the release worktree can already have been removed. Step 6d separately requires the release-pinned `dnx` canary. An interruption after Step 6c can therefore skip the canary or lead to a new bump calculation. Source inspection only.
- The release-cut checkpoint defect is independent of how `verify-install-layers.ps1` reads the existing plugin manifest. Keep verification of each surface and the end-to-end canary.
