# wire-harness-connect-exceeds-init-timeout — Keep the wire-test harness connect inside the SDK initialization timeout on a loaded host

**row:** `wire-harness-connect-exceeds-init-timeout` · **pri:** `Medium` · **size:** `S` · **verified:** `b402c906866e2e82e2c8c234bde5e5719cab1ad2`

## Anchors

- `tests/RoslynMcp.Tests/CrossProjectRefusalPublicationWireTests.cs`

## Acceptance

- [ ] Keep the wire-test harness connect inside the SDK initialization timeout on a loaded host; a test that fails on current code covers it.

## Evidence

- Reach, priority, origin: P2, L2, unknown origin.
- One red on PR 2449 (1243/1244, client initialization timeout); class rerun 46/46; not reproduced on base.
