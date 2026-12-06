# ADR 0050 — Retire planned tool-surface consolidation

- **Status:** Accepted (2026-12-05; operator decision 2026-11-20)
- **Related:** [ADR 0009](0009-tool-surface-policy.md), [ADR 0011](0011-v5-major-release-contract.md), [release policy](../release-policy.md#tool-surface-consolidation)

## Context

ADR 0009 planned preview/apply tool merges inside risk buckets, with deprecated aliases for each merged tool. Twenty-one `tool-merge-*` backlog rows and two dependency rows carried that plan. All were closed on 2026-11-20. ADR 0011 section 1 had already removed the four shipped aliases and the `ToolAliasDeprecation` machinery at 5.0.0, so no alias exists today.

## Decision

Planned preview/apply tool merges are retired. Nothing is pending. ADR 0009 Decisions 1-5 and its risk-bucket table stay in force as the rule for any future consolidation proposal, which needs its own ADR citing ADR 0009. No alias exists today; ADR 0009 Decisions 4-5 apply only if a future change introduces one. A future alias's own ADR designs its lifecycle (ADR 0011 section 1); ADR 0009 Decisions 4-5 are its floor.

## Rationale

- Clients defer tool schemas, so catalog size costs little.
- Merged tools need discriminated-union parameters, which weakens per-tool schema validation and name-based discovery.
- Aliases double the affected surface for at least one minor release.

## Consequences

- ADR 0009 is amended (header note and Amendment section); its alias bullets now describe a future alias.
- ADR 0011 no longer implies pending `tool-merge-*` work.
- The release policy section "Tool-Surface Consolidation" states the retirement and keeps the conditional alias rule.
- `eng/verify-ai-docs.ps1` keeps requiring the ADR 0009 statements and the release-policy cross-reference.
- `AliasRemovalTests` keep the four removed aliases absent from every discovery surface.
