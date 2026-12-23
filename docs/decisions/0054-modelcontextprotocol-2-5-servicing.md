# ADR 0054 — ModelContextProtocol 2.5 servicing

- **Status:** Accepted (2026-12-23)
- **Deciders:** repository maintainers
- **Scope:** `ModelContextProtocol` 2.4.1 to 2.5.0 servicing and the public RoslynMcp transport/wire contract
- **Supersedes:** the exact-2.4.1 version clauses of ADR 0051 (Decisions 1 and 5) and ADR 0007's 2.4.1 / 2.4.1 pair clause
- **Superseded by:** nothing

## Context

ADR 0051 requires every later SDK release to receive its own release-note, API, dependency, license
and wire review. 2.5.0 is the only release after 2.4.1.

| Upstream change | RoslynMcp relevance |
|---|---|
| `net8.0` / `net9.0` targets removed, `net11.0` added (#2099) | None. RoslynMcp targets `net10.0`, which the packages still ship. |
| Minimum `Microsoft.Extensions.*` / `System.*` 11.0.1 and `Microsoft.Extensions.AI.Abstractions` 11.1.0 on every target (#2099) | Direct Extensions pins are 11.0.1 or later. `Microsoft.Extensions.AI.Abstractions` is not pinned here and moves transitively. |
| `ToContentBlock` serializes only the function result (#1945, #2098) | Not used: the source and tests reference no `ToContentBlock`, `FunctionResultContent`, `AIContent` or `IChatClient`. |
| `McpClientTool.WithResultMarshaling` (experimental, #1803) | Not adopted. |
| Unreadable peer JSON strings are handled instead of failing the request (#2064) | Changes the error code for malformed input; see below. The SDK's warning about an ignored protocol-version value is also reworded. |
| Supplementary characters in reserved URI-template expansion (#1931) | Not used: RoslynMcp declares resource templates and never expands them. |
| HTTP header, session and OAuth fixes (#2014, #2050, #2081, #1764) | Not applicable: RoslynMcp is stdio-only. |

Package review:

- `ModelContextProtocol` and `ModelContextProtocol.Core` keep the Apache-2.0 license expression; the
  core dependency is exact `[2.5.0]`.
- The published host's dependency manifest differs from the 2.4.1 build only in the two SDK packages,
  `Microsoft.Extensions.AI.Abstractions` (10.11.0 to 11.1.0) and
  `Microsoft.Extensions.Caching.Abstractions` (10.0.14 to 11.0.1).
- The stdio server transport sources are not among the files changed between v2.4.1 and v2.5.0, so the
  shutdown-flush ownership comment in `Program.cs` remains correct.
- `ModelContextProtocol.Extensions.Tasks` 2.5.0 exists and declares an exact
  `ModelContextProtocol [2.5.0]` dependency.

## Decision

1. Pin `ModelContextProtocol` 2.5.0.
2. Retain the stdio-only product boundary, ADR 0003's supported protocol eras, and ADR 0051
   Decision 4 (structured tools advertise object-rooted output schemas only).
3. Amend ADR 0007: the later Tasks adoption uses the exact `ModelContextProtocol.Extensions.Tasks` /
   `ModelContextProtocol` pair that matches the pinned core (2.5.0 / 2.5.0 under this ADR). All other
   ADR 0007 policy is unchanged.
4. Classify the update as non-breaking maintenance with one error-code correction for malformed input.
5. Require refreshed third-party notices and upgrade matrix, raw-wire coverage for both eras, surface
   registration and schema tests, and the hosted `validate` aggregate before merge.

## Public-change classification

| Concern | Classification | Consumer migration |
|---|---|---|
| SDK package pin and dependency floors | Maintenance | None. |
| Tool, prompt, resource, schema, result and error contracts for well-formed requests | No change | None. |
| Error code for a string holding an unpaired UTF-16 surrogate escape (table below) | Malformed-input correction: `InternalError` (-32603) to `InvalidParams` (-32602) | None. No conforming client sends such a string. |
| Supported protocol eras | No change | None. |
| Tasks extension pair | Amended to 2.5.0 / 2.5.0 | None; Tasks are not yet wired. |

Observed on the published stdio host, 2.4.1 build to 2.5.0 build:

| Unreadable string | 2025-11-25 | 2026-07-28 |
|---|---|---|
| `requestState` on `tools/call` | -32603 to -32602 | -32603 to -32602 |
| `_meta` protocol-version value | -32603, unchanged | -32603 to -32602 |
| `_meta` property name | -32603, unchanged | -32603 to -32602 |

Bytes that are not valid UTF-8 never reach the SDK's parser as such on this host: the stdio transport
substitutes U+FFFD first, and both builds answer those requests identically.

## Raw-wire evidence

Both builds were published from the same RoslynMcp source, differing only in the SDK pin, and driven
over stdio on both protocol eras: `initialize` / `server/discover`, `tools/list`, `resources/list`,
`resources/templates/list`, a successful and a failing `resources/read`, `prompts/list`,
`prompts/get` for every listed prompt and an unknown one, and `tools/call` of `server_heartbeat`,
`server_info` and an unknown tool. After masking process ids, timestamps, durations and correlation
ids, the frames were identical except for the malformed-input probes above.

## Consumer migration

None.

## Consequences

- The direct SDK pin, notice inventory, upgrade matrix and current-version documentation move to
  2.5.0 together.
- ADR 0051 remains the historical 2.3.0 to 2.4.1 record.
- A later SDK release receives its own review rather than inheriting this disposition.

## References

- [ADR 0003 — MCP SDK 2.x wire compatibility](0003-sdk-2x-wire-compatibility.md)
- [ADR 0007 — MCP Tasks extension compatibility](0007-tasks-extension-compatibility.md)
- [ADR 0051 — ModelContextProtocol 2.4 servicing](0051-modelcontextprotocol-2-4-servicing.md)
- [ModelContextProtocol 2.5.0 release notes](https://github.com/modelcontextprotocol/csharp-sdk/releases/tag/v2.5.0)
- [ModelContextProtocol 2.4.1...2.5.0 source comparison](https://github.com/modelcontextprotocol/csharp-sdk/compare/v2.4.1...v2.5.0)
- [ModelContextProtocol 2.5.0 on NuGet](https://www.nuget.org/packages/ModelContextProtocol/2.5.0)
