# cursor-merge-ready-local-shard-redundant — Drop the required local gate from the Cursor merge-ready handoff

**row:** `cursor-merge-ready-local-shard-redundant` · **pri:** `Low` · **size:** `S` · **verified:** `a87d404fa482dadc7f9c35f33e64767fd74906cd`

## Anchors

- `.cursor/rules/operational-essentials.md`
- `CI_POLICY.md`

## Acceptance

- [ ] § Merge-Ready Handoff no longer orders a local gate run that hosted `validate` repeats.

## Evidence

- The rule says to run the `CI_POLICY.md` § Local Validation commands (one release shard for code changes) before handoff.
- `CI_POLICY.md` § Merge Proof: hosted `validate` on the PR head is the proof; local `just ci` is optional.
