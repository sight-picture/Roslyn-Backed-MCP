# surface-test-runner-experimental-evidence-slot — Give delegated phases a per-call slot for experimental-tool evidence

**row:** `surface-test-runner-experimental-evidence-slot` · **pri:** `Low` · **size:** `S` · **verified:** `bae0f4e6467cde7738fde2560f6296a3b44f2084`

## Anchors

- `skills/mcp-server-surface-test/prompts/full.md:50` — "Keep experimental probes inline — promotion evidence is captured per call."
- `skills/mcp-server-surface-test/prompts/full.md:95-98` — dispatch RD3/RD4 (Phases 3 and 4) to `audit-phase-runner`.
- `agents/audit-phase-runner.md:60-81` — Structured Summary Contract has no per-call slot (tool, inputs, outcome) for experimental tools.
- `src/RoslynMcp.Host.Stdio/Catalog/ServerSurfaceCatalog.Analysis.cs:24` — `trace_exception_flow` is experimental and runs in Phase 4.

## Acceptance

- [ ] Choose one: the runner summary gains a per-call experimental-evidence table the orchestrator copies into the scorecard, or experimental calls in delegated phases are re-probed inline; `full.md:50`, the dispatch table and the runner contract agree.
- [ ] `AuditPhaseRunnerHandoffTests` pins the chosen contract; `just verify-skills` passes.

## Evidence

- Trigger -> harm: Phase 4 is delegated, so `trace_exception_flow` (experimental) runs in the runner, whose summary carries only counts and top findings -> the promotion scorecard row for that tool is scored from a summary, contradicting `full.md:50`'s per-call evidence rule.
- Re-derived at bae0f4e6. Found by the K3 v4 plan for PR #2292. P2, L1, pre-existing.
