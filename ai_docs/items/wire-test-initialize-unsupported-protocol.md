# wire-test-initialize-unsupported-protocol — Spawned-host wire tests send an initialize the server rejects and ignore the error

**row:** `wire-test-initialize-unsupported-protocol` · **pri:** `Medium` · **size:** `S` · **verified:** `06f573278f595bad894c1b205b42df806fd3748e`

## Anchors

- `tests/RoslynMcp.Tests/McpLoggingLifecycleWireTests.cs:54` — `initialize` with `protocolVersion` 2026-07-28.
- `tests/RoslynMcp.Tests/McpLoggingLifecycleWireTests.cs:610-615` — `InitializeAsync` sends the same request and never checks the response.

## Acceptance

- [ ] The spawned-host helper performs the handshake the server supports for the protocol version it sends (initialize with a supported version, or the 2026-07-28 handshake), and asserts the response is a success.
- [ ] A test fails if the handshake response is an error.
- [ ] Every spawned-host helper that sends `initialize` is listed with file:line and fixed the same way.

## Evidence

- 2026-12-10, implementing row `net10-host-msbuild-locator-sdk-11-workspaces` B-P1 (which moves this helper to `tests/RoslynMcp.Tests/Helpers/StdioHostLaunch.cs`): every run's `initialize` gets an UnsupportedProtocolVersion error with a stack-trace warning on stderr, and the tests continue regardless.
- Impact P2 (tests pass without a valid handshake, so handshake regressions are invisible); reach L0 (every run); origin pre-existing.
