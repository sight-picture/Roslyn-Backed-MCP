# trace-flow-skill-exception-flow-drift — Describe trace_exception_flow as it works in the trace-flow skill

**row:** `trace-flow-skill-exception-flow-drift` · **pri:** `Low` · **size:** `S` · **verified:** `bae0f4e6467cde7738fde2560f6296a3b44f2084`

## Anchors

- `skills/trace-flow/SKILL.md:87` — tells the agent to call `trace_exception_flow` "with each `throw` site" and to capture "the full call-chain path from throw to catch".
- `skills/trace-flow/SKILL.md:157-158` — report template pairs each throw site with its catch site.
- `src/RoslynMcp.Core/Models/ExceptionFlowResult.cs:18-67` — actual result: independent `CatchSites` and `ThrowSites` lists for one exception type, no throw-to-catch pairing or call chain.

## Acceptance

- [ ] Step 3 calls `trace_exception_flow` with an exception type metadata name only and captures catch sites (declared type, filter, rethrow-as) and throw sites (`isUnhandledAtBoundary`), matching the surface-test prompt wording shipped in PR #2292.
- [ ] The Exception Flow template lists catch sites and throw sites separately; any throw-to-catch pairing is labeled as the agent's inference from `callers_callees`.
- [ ] `just verify-skills` passes.

## Evidence

- Trigger -> harm: an agent following the shipped skill passes a throw-site position or expects a throw-to-catch chain -> the call fails or the report presents pairings the tool never computed.
- Re-derived at bae0f4e6 against the DTO; same drift that PR #2292 fixed in `setup-and-analysis.md` (K3 E2). P2, L1, pre-existing.
