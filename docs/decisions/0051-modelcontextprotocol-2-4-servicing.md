# ADR 0051 — ModelContextProtocol 2.4 servicing

- **Status:** Accepted (2026-12-05)
- **Deciders:** repository maintainers
- **Scope:** `ModelContextProtocol` 2.3.0 to 2.4.1 servicing and the public RoslynMcp transport/wire contract
- **Supersedes:** the exact-2.3.0 version clause of ADR 0031 and ADR 0007's 2.3.0 / 2.3.0 pair clause; amends ADR 0003's non-object result-shape row
- **Superseded by:** nothing; the exact-2.4.1 version clauses (Decisions 1 and 5) are amended by [ADR 0054](0054-modelcontextprotocol-2-5-servicing.md)

## Context

RoslynMcp pins the main `ModelContextProtocol` package and publishes a local stdio server. ADR 0031
recorded the 2.2.0→2.3.0 servicing review and requires every later SDK release to receive its own
release-note, API, dependency, license, and wire review.

The official sequence after 2.3.0 is 2.3.1, 2.4.0, and 2.4.1. All three were evaluated; RoslynMcp
moves directly from 2.3.0 to 2.4.1. The 2.3.1 security fix covers authenticated stateful HTTP
sessions, which this stdio-only product does not host. The 2.4.0 annotated-content serialization
regression never shipped here and is fixed in 2.4.1.

| Upstream change | Surface | RoslynMcp relevance |
|---|---|---|
| Legacy (`< 2026-07-28`) output schema for tools that return an explicit `CallToolResult` (#1928): for a non-object schema, 2.3.0 advertised a `{ result: <natural> }` wrap; 2.4 advertises `{ type: object, $defs: { output: <natural> }, anyOf: [ { $ref }, { result: { $ref, type: null } } ] }`. Both versions pass the explicit result through without an envelope | Server, legacy era | Every RoslynMcp schema tool returns an explicit `CallToolResult` (ADR 0003 decision 3) and advertises an object-rooted schema, which the SDK passes through unchanged. RoslynMcp's own legacy `{ result: ... }` envelope in `StructuredResultProjector` would now contradict the schema the SDK advertises for a non-object tool, and no shipped tool reaches it; it is removed (Decision 4). |
| Null user properties are written by default (#2067) | Serialization | RoslynMcp serializes tool, resource, and error payloads with its own `JsonDefaults` / `ToolErrorHandler` options; `McpJsonUtilities.DefaultOptions` is used only to deserialize prompt bindings. No payload change. |
| Annotated content serialization (#2039) | Content blocks | 2.4.0-only regression, never shipped here. `ProtocolVersionResultShapeWireTests` pins text-block `annotations` and `_meta` on both eras. |
| Sampling base64 handling | Sampling | RoslynMcp issues text-only request-scoped sampling. No change. |
| `server/discover` probe no longer commits the protocol version (#1956) | Server, modern era | Covered by `ServerDiscoveryWireTests`. |
| Dropped `notifications/cancelled` handling (#1917) | Cancellation | Row `mcp-sdk-client-cancellation-notification-unobserved` is re-evaluated under 2.4.1 against its own acceptance evidence; this ADR does not close it. |
| Case-sensitive property names (#1934), subscription/listen cancellation (#1933) | MCP Apps / subscriptions | Not used. |
| `ModelContextProtocol.Extensions.Skills` (new, experimental), OAuth, SSE, and HTTP changes | Extensions / HTTP | Not adopted: RoslynMcp is stdio-only and does not reference `ModelContextProtocol.AspNetCore`. |

Package review of the restored 2.4.1 artifacts:

- `ModelContextProtocol` and `ModelContextProtocol.Core` keep the Apache-2.0 license expression and
  the net10.0 target used by RoslynMcp; the core dependency is exact `[2.4.1]`.
- Dependency floors move from 10.0.13 to 10.0.14 for the `System.*` and Extensions abstraction
  packages; `Microsoft.Extensions.AI.Abstractions` stays 10.11.0. RoslynMcp's direct Extensions pins
  (11.0.0) are above those floors.
- The SDK stdio server transport is source-identical between v2.3.0 and v2.4.1 (still a
  `BufferedStream` over standard output), so the shutdown-flush ownership comment in `Program.cs`
  remains correct.
- `ModelContextProtocol.Extensions.Tasks` 2.4.1 exists and declares an exact
  `ModelContextProtocol [2.4.1]` dependency.

## Decision

1. Pin `ModelContextProtocol` 2.4.1.
2. Retain the stdio-only product boundary. Do not add `ModelContextProtocol.AspNetCore`, an HTTP
   endpoint, or the Skills extension as part of this servicing update.
3. Retain ADR 0003's supported protocol eras and negotiation rules:
   - initialization-based sessions through 2025-11-25;
   - discovery/request-scoped 2026-07-28 sessions.
4. Structured tools advertise object-rooted output schemas only; every `anyOf` / `oneOf` branch is
   object-rooted too. The SDK passes a producer-owned `CallToolResult` through unchanged, the
   2025-11-25 `structuredContent` rule requires an object, and the legacy schema SDK 2.4 advertises
   for a non-object tool admits no `{ result: <value> }` envelope. RoslynMcp therefore stops
   re-shaping producer-owned `structuredContent`: the legacy `{ result: ... }` wrapping in
   `StructuredResultProjector.ApplyProtocolResultShape`, unreachable for every shipped tool, is
   removed. The guard is the catalog test
   `Batch1OutputSchemaTests.EveryStructuredToolPublishesAnObjectRootedSchemaThroughCatalog`, which
   walks the live catalog and the declaration table. No startup check is added.
5. Amend ADR 0007: the later Tasks adoption uses the exact `ModelContextProtocol.Extensions.Tasks`
   / `ModelContextProtocol` pair that matches the pinned core (2.4.1 / 2.4.1 under this ADR) and
   re-verifies that pair when it lands. All other ADR 0007 policy is unchanged.
6. Classify the update as non-breaking maintenance. Tool, prompt, resource, schema, result, error,
   elicitation, sampling, logging, and cache contracts do not change for any shipped tool.
7. Require refreshed third-party notices and upgrade matrix, raw-wire coverage for both eras,
   surface registration and schema tests, and the hosted `validate` aggregate before merge.

### Known limit

A hypothetical tool whose result is not a JSON object would reach a pre-2026-07-28 client raw, with
no `{ result: ... }` envelope, which breaks the 2025-11-25 `structuredContent` object rule; the
SDK would also advertise an output schema that payload cannot satisfy. No shipped tool can take
this path, and the catalog test in Decision 4 fails before such a tool merges. The former legacy
`{ result: ... }` wrapping is removed behavior; it never applied to a shipped tool.
`ProtocolVersionResultShapeWireTests.ArraySchema_LegacyProtocolReceivesProducerArrayWithoutEnvelope`
pins this limit, and `ArraySchema_ModernProtocolKeepsNaturalArrayShape` pins the unchanged modern
array contract.

## Public-change classification

| Concern | Classification | RoslynMcp disposition | Consumer migration |
|---|---|---|---|
| SDK package pin | Maintenance | Adopt 2.4.1 after complete validation. | None. |
| Advertised output schemas (all eight schema tools) | No change | Raw `tools/list` byte-identical on 2.3.0 and 2.4.1, both eras. | None. |
| Null-property serialization | No change | RoslynMcp payloads use their own serializer options. | None. |
| Content annotations and sampling | No change | Pinned by wire tests; text-only sampling. | None. |
| Object-rooted output-schema rule | Internal guard | Catalog test; no shipped tool affected. Legacy `{ result: ... }` wrapping removed. | None. |
| Supported protocol eras | No change | Preserve ADR 0003's 2025-11-25 and 2026-07-28 contracts. | None. |
| HTTP, SSE, OAuth, Skills | Not adopted | Outside this stdio product. | None. |
| Tasks extension pair | Amended | ADR 0007's later adoption targets the 2.4.1 / 2.4.1 pair. | None; Tasks are not yet wired. |

## Raw-wire evidence

A stdio transcript of both protocol eras against the 2.3.0 and 2.4.1 builds of the same RoslynMcp
source covered `initialize` / `server/discover`, `tools/list`, `resources/list`,
`resources/templates/list`, `resources/read`, `prompts/list`, a successful and a failing
`prompts/get`, and `server_heartbeat` / `server_info` calls. Every frame was byte-identical except
process ids, timestamps, correlation ids, and build metadata. `StructuredContentWireContractTests`,
`ProtocolVersionResultShapeWireTests`, `ServerDiscoveryWireTests`, `ResourceReadWireContractTests`,
and the MRTR suites run on both eras in the hosted `validate` aggregate.

## Consumer migration

None. Existing clients continue using the stdio transport and the protocol-era behavior recorded in
ADR 0003. This update does not add an HTTP endpoint, alter discovery or initialization semantics, or
change a RoslynMcp request or response contract for any shipped tool.

## Consequences

- The direct SDK pin, notice inventory, upgrade matrix, and current-version documentation move to
  2.4.1 together.
- ADR 0006 and ADR 0031 remain the historical 2.1.0→2.2.0 and 2.2.0→2.3.0 records.
- A tool that needs a non-object result must change this decision first.
- A later SDK release receives its own release-note, API, dependency, license, and wire review
  rather than inheriting this disposition.

## Validation

- Restore the exact packages and verify their nuspec identity, Apache-2.0 license, and dependency
  shape (done for this ADR; see Context).
- Run the third-party notice and upgrade-matrix parity gates.
- Run all dual-era raw-wire suites and the tool, prompt, and resource registration and schema suites
  through the hosted `validate` aggregate, including Windows, Linux, and exact-SDK-floor jobs.

## References

- [ADR 0003 — MCP SDK 2.x wire compatibility](0003-sdk-2x-wire-compatibility.md)
- [ADR 0007 — MCP Tasks extension compatibility](0007-tasks-extension-compatibility.md)
- [ADR 0031 — ModelContextProtocol 2.3 servicing](0031-modelcontextprotocol-2-3-servicing.md)
- [ModelContextProtocol 2.3.1 release notes](https://github.com/modelcontextprotocol/csharp-sdk/releases/tag/v2.3.1)
- [ModelContextProtocol 2.4.0 release notes](https://github.com/modelcontextprotocol/csharp-sdk/releases/tag/v2.4.0)
- [ModelContextProtocol 2.4.1 release notes](https://github.com/modelcontextprotocol/csharp-sdk/releases/tag/v2.4.1)
- [ModelContextProtocol 2.3.0...2.4.1 source comparison](https://github.com/modelcontextprotocol/csharp-sdk/compare/v2.3.0...v2.4.1)
- [ModelContextProtocol 2.4.1 on NuGet](https://www.nuget.org/packages/ModelContextProtocol/2.4.1)
- [RoslynMcp release policy](../release-policy.md)
