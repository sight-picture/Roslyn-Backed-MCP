# AI Docs Index

<!-- purpose: Route agents to canonical AI docs; index only — no embedded policy prose. -->

This directory is the canonical AI-facing documentation tree. Use this file to find what to load for a task.

## Core References (read on every session)

| File | Purpose |
|------|---------|
| `../CI_POLICY.md` | Validation and merge-gating policy |
| `workflow.md` | Git/branch/worktree/PR workflow |
| `runtime.md` | Build, test, run commands; user/session-scoped Roslyn MCP intent versus live-probe evidence |
| `bootstrap-read-tool-primer.md` | Canonical pattern-to-tool cheat sheet for read-side MCP usage |
| `planning_index.md` | Router for in-repo planning docs and scope boundaries |
| `backlog.md` | Open work only; sync when closing rows |
| `architecture.md` | Code Map, entry points, layers, data flow, and key abstractions |

## Domain Entry Points (read when touching that layer)

| File | Covers |
|------|--------|
| `architecture.md` (§ Code Map) | Per-layer entry points: MCP host, tool wiring, DTO contracts, Roslyn services |
| `domains/tool-usage-guide.md` | How to choose the right tools and verify changes |

## Reference Material (read on demand)

| File | Purpose |
|------|---------|
| `references/testing.md` | Test patterns, commands, and coverage guidance |
| `known-flakes.md` | Registry of known/quarantined test flakes (currently holds no active flakes) |
| `references/ci-topology-decision-log.md` | Dated CI shard-topology and docs-route decisions with hosted measurements (history only; rules live in `../CI_POLICY.md`) |
| `references/ci-internals.md` | Read when editing `ci.yml`, the shard planner, the duration profile or the NuGet/pwsh caches: refresh checklists and invariants |
| `references/environment-variables.md` | `ROSLYNMCP_*` environment variable reference |
| `references/tooling/mcp-clients.md` | MCP client integration notes |
| `references/mcp-server-best-practices.md` | MCP error-model, filter pipeline, and protocol hygiene guidance |

## Procedures And Prompts

| File | Purpose |
|------|---------|
| `procedures/deep-review-program.md` | Multi-repo deep-review matrix, raw-vs-rollup outputs, and backlog intake rules |
| `procedures/deep-review-backlog-intake.md` | Reference procedure for merging deep-review findings back into `backlog.md` |
| `procedures/deep-review-command-reference.md` | Shell commands for import, rollup, compare, and batch review workflows |
| `prompts/profile-large-solution.md` | Runbook for collecting 50+ project Roslyn MCP profiling evidence |
| `prompts/stress-test-external-repo.md` | Performance and correctness stress-test protocol for large external solutions |
| `prompts/roslyn-mcp-multisession-retro.md` | Cross-repo retrospective prompt that extracts Claude Code, Codex, Antigravity, Cursor and Grok session transcripts (`eng/extract-roslyn-mcp-calls.py`) for Roslyn MCP issues, missing-tool gaps, and recommendations |
| `prompts/backlog-sweep-addenda.md` | Repo-specific backlog-sweep addenda read by global scripts and gated by `eng/verify-ai-docs.ps1`; historical filename retained (the `/backlog-remediate` engine was retired 2026-10-19) |

## Reports And Archive

| File | Purpose |
|------|---------|
| `items/` | Per-row backlog detail (`items/<id>.md`); owned by `backlog.md` |
| `plans/` | Plan trees routed via `planning_index.md`; timestamped `*_backlog-remediate/` trees are generated |
| `audits/20260924-1305/` | MCP surface audit run (`report.md`, `findings.json`; cited, kept past the 3-slot retention) |
| `audits/20260930-1340/` | Logging and diagnostics audit run with live checks |
| `audits/20261028-1500/` | Refactor audit run over `.github`, tests and `eng` |
| `audits/20261205-1647/` | MCP surface / BPA audit run (`report.md`, `findings.json`) |
| `audit-reports/README.md` | Raw MCP audit outputs and `audit-reports/deep-review-session-checklist.md` |
| `reports/README.md` | Synthesized rollups and cross-cutting audit reports |
| `archive/README.md` | Archive policy |

---

## Task-Scoped Reading Guide

| Task | Files to read |
|------|---------------|
| First session / orientation | `../AGENTS.md` -> `../CI_POLICY.md` -> `README.md` -> `workflow.md` -> `runtime.md` -> `bootstrap-read-tool-primer.md` -> `backlog.md` -> `../.github/copilot-instructions.md` -> `../.cursor/rules/operational-essentials.md` |
| Planning or "what next?" in this repo | `planning_index.md` -> `backlog.md` |
| Fix a bug in Roslyn services | `architecture.md` (§ Code Map) -> `backlog.md` |
| C# refactor or multi-file semantic change | `runtime.md` -> `bootstrap-read-tool-primer.md` -> `domains/tool-usage-guide.md` |
| Add or change a tool | `architecture.md` (§ Code Map) -> `references/mcp-server-best-practices.md` -> `references/testing.md` |
| Change error handling, tool-call dispatch, filters, or `Program.cs` | `references/mcp-server-best-practices.md` -> `architecture.md` (§ Code Map) |
| Evolve a DTO or contract | `architecture.md` (§ Code Map) |
| Where does a feature live in source | `architecture.md` (§ Code Map, § Entry points) |
| Write or update tests | `references/testing.md` -> `runtime.md` |
| Doc-only change | `../CI_POLICY.md` -> `workflow.md` |
| Human setup / Docker / CI artifacts | `../docs/setup.md` |
| Coverage baseline / CI artifacts | `../docs/coverage-baseline.md` -> `references/testing.md` |
| Experimental -> stable promotion review | `../docs/experimental-promotion-analysis.md` |
| Large-solution profiling method | `../docs/large-solution-profiling-baseline.md` |
| MCP deep-review audit session | `../skills/mcp-server-surface-test/prompts/full.md` -> `audit-reports/README.md` |
| Multi-repo MCP deep-review batch | `procedures/deep-review-program.md` -> `procedures/deep-review-command-reference.md` -> `../skills/mcp-server-surface-test/prompts/full.md` -> `audit-reports/README.md` -> `reports/README.md` |
