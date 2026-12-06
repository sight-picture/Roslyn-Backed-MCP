---
category: Fixed
---

- **Fixed:** The `mcp-server-surface-test` full prompt now dispatches to `audit-phase-runner` only the phases the runner accepts (1, 2, 3, 4, 8, 8b), one phase per call with every required brief input, and keeps Phase 6, the other write phases, Phase 8's workspace reload and Phase 8b's writer and lifecycle probes inline; it also names the `symbol_impact_sweep` bucket `switchExhaustivenessIssues`, describes `trace_exception_flow` by exception type, and redeems `change_signature_preview` `op=rename` tokens through `rename_apply`. Closes `surface-test-prompt-drift-and-apply-dispatch`.
