# change-signature-implicit-pattern-bindings — Verify implicit pattern, enumerator, awaiter and deconstruction bindings after a signature edit

**row:** `change-signature-implicit-pattern-bindings` · **pri:** `Medium` · **size:** `S` · **verified:** `b402c906866e2e82e2c8c234bde5e5719cab1ad2`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ChangeSignatureRetainedBindings.cs`

## Acceptance

- [ ] Verify implicit pattern, enumerator, awaiter and deconstruction bindings after a signature edit; a test that fails on current code covers it.

## Evidence

- Reach, priority, origin: P2, L2, pre-existing.
- Plan and cold review of PR 2447; ITuple to Deconstruct switch records no identity. Not executed.
