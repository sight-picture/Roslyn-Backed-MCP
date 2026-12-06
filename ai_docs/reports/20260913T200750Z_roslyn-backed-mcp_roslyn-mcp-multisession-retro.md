---
generated_at: 2026-09-13T20:07:50Z
window: "last 14 days (2026-08-26 → 2026-09-09)"
host_repo: roslyn-backed-mcp
host_repo_path: C:/Code-Repo/Roslyn-Backed-MCP
sources_scanned: ["claude-code", "codex"]
sources_degraded: false
sources_degraded_reason: null
sessions_scanned:
  claude: 380  # top-level transcripts in window (+644 nested subagent transcripts scanned and rolled up)
  codex: 301  # parent threads after roll-up (518 rollout files scanned: 77 live + 441 archived)
  total: 681
sessions_included:
  claude: 17
  codex: 170
  total: 187
codex_subagent_sessions_rolled_up: 177
repos_covered: ["bioremote", "claude-global-config", "dotnet-firewall-analyzer", "dotnet-network-documentation", "it-chat-bot", "jedi-py-mcp", "roslyn-backed-mcp", "snipcue", "syslog-server", "tradewise"]
phase_mix:
  refactoring: 69
  release_operational: 14
  planning_docs: 12
  mixed: 92
phase_mix_by_agent:
  claude: { refactoring: 0, release_operational: 4, planning_docs: 1, mixed: 12 }
  codex: { refactoring: 69, release_operational: 10, planning_docs: 11, mixed: 80 }
issues_by_attribution:
  server_side: 51
  harness_specific: 8
  unknown: 5
truncated: true
---

# Roslyn MCP multi-session retrospective — 2026-09-13 — 14-day window — Claude Code + Codex

> **Split 2026-12-05** (row `retro-report-oversized-evidence-split`): the §0 detail tables, §1, §2, §2a and §2b moved unchanged to the [evidence companion](20260913T200750Z_roslyn-mcp-retro-evidence.md). Evidence tags `2a#…` / `2b#…` below link into it.

## 0. Sources and coverage

Both harnesses were read; neither source was degraded (`sources_degraded: false`).

| agent | scanned | included | dropped | subagent roll-up |
|---|---|---|---|---|
| claude | 380 top-level transcripts (+644 nested subagent transcripts) | 17 | 363 | subagent transcripts rolled up into their parent session |
| codex | 301 parent threads (518 rollout files: 77 live + 441 archived) | 170 | 131 | 177 child sessions rolled up |
| both | 681 | 187 | 494 | — |

Window rule exception, relevance filter, counting bases, 0a normalization and harness facts: [§0 in the companion](20260913T200750Z_roslyn-mcp-retro-evidence.md#0-sources-and-coverage).

## 1. Session classification

Per-session phase classification for all 187 included sessions (claude 17, codex 170). Moved unchanged: [§1. Session classification](20260913T200750Z_roslyn-mcp-retro-evidence.md#1-session-classification).

## 2. Task inventory (aggregated, with agent + session ids)

Aggregated task inventory with agent and session ids. Moved unchanged: [§2. Task inventory (aggregated, with agent + session ids)](20260913T200750Z_roslyn-mcp-retro-evidence.md#2-task-inventory-aggregated-with-agent--session-ids).

## 2a. Roslyn MCP issues encountered

64 anchored Roslyn MCP issue rows with verbatim quotes, attribution and repro confidence. Moved unchanged: [§2a. Roslyn MCP issues encountered](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a).

## 2b. Missing tool gaps

41 missing-tool-gap rows, 14 of them discoverability gaps. Moved unchanged: [§2b. Missing tool gaps](20260913T200750Z_roslyn-mcp-retro-evidence.md#2b).

## 3. Recurring friction patterns

**Lens.** §1 splits 37% refactoring and 49% mixed, and Codex accounts for 170 of the 187 included sessions. The primary lens is therefore refactoring: symbol precision, preview/apply, and validation/test-fixup. The release lens covers Claude's release-operational sessions (3#install-layer-version-drift). Planning-docs work (12 sessions, 6%) is out of scope. Its only recurring signal is reference-doc version drift, seen in 2 Codex sessions and folded into 3#install-layer-version-drift.

**Counting bases.** §3 uses three kinds of count. They differ in scope and unit from the totals in §0 and 2a/§5, so do not compare or add them across sections. Per-call totals for the 187 included sessions come from 2a.

| agent | tag | scope | unit | window | use |
|---|---|---|---|---|---|
| both | `rows` | 2a rows given to §3 | sessions per 2a row | corrected window (§0) | Authoritative spread and ranking |
| both | `cluster` | friction-key clusters | keys / sessions | corrected window | Width only; never quoted |
| claude | `scan` | top-level + subagent JSONL with ≥1 Roslyn call | results or calls, and sessions | file mtime 2026-08-26T12:55Z → 2026-09-09T12:55Z (28 sessions) | **Upper bound.** The corrected window keeps 17 Claude sessions, so up to 11 scanned sessions fall outside it (bulk-mtime rewrite, §0). No quoted Claude session is on §0's excluded list. |
| codex | `scan` | 170 sessions / 244 rollout files enumerated, child threads rolled up by `parent_thread_id` | exec cells or results, and sessions | file mtime, same bounds | **Lower bound.** §0 rolls the same 170 families up to 347 rollouts (170 parents + 177 children), so this scan reaches ~103 fewer child rollouts. Every Codex `scan` session spread and tally below is a floor, marked `≥`. Tool tallies are static `tools.mcp__roslyn__*(` call sites, so one cell can count several tools. `ALL_TOOLS` lookups also count sessions with no Roslyn call. |

**Reconciliation with §0 / 2a.** Where a §3 scan total disagreed with §0 or 2a for the same phenomenon, §3 keeps only session spreads and 2a row counts. It drops its own total and tally rather than choose between bases. The one exception is the Claude result-size cap, recounted from source for this revision.

| phenomenon | §3 scan basis | §0 / 2a basis | kept in §3 |
|---|---|---|---|
| Codex 31s exec cutoff | cutoff cells over the mtime-window rollouts | §0 counts Roslyn-bearing cells; 2a counts calls per row | Session spread (≥76 sessions) and 2a row session counts. Cell total and per-tool tally dropped. |
| Codex output truncation | truncated cells over the mtime-window rollouts | §0 counts cells; 2a counts calls per row | Session spread (≥100 sessions) and 2a rows. Cell total and tally dropped. |
| Claude result-size cap | **recounted**: every Roslyn `tool_result` in b0eb94cb, ca03a950, 9417cc0a and 9c0caec1 (main + subagent transcripts) whose text carries `exceeds maximum allowed tokens` or `Output too large (`, deduped by `tool_use_id` | 2a counts calls per row in the same sessions | **36 calls.** One basis, per tool call, both failure shapes: 24 rejected as a tool error + 12 diverted to a persisted-output file. A narrower basis that counts only the error-rejected shape gives 24; that is the same phenomenon at a different unit, not a second population. |
| Codex rollout denominator | 244 rollout files enumerated for the 170 included Codex families | §0 rolls the same 170 families up to 347 rollouts (170 parents + 177 children) | Session spreads only, marked `≥`. The scan covers a narrower child set (~103 child rollouts short), so every Codex `scan` spread and tally in this section is a lower bound. Not reconciled: §3 cannot tell whether the gap is unenumerated children or a different parent/child join. |
| Generic NotFound in b0eb94cb | envelopes across that session's subagent files | 2a counts calls per row | File distribution (Workflow vs direct subagents) only. Envelope total and per-tool tally dropped; use 2a. |

**References and quotes.**
- **2a references.** A 2a reference names the tool and, where §3 has it, the 2a failure-mode slug: `2a#mcp__roslyn__<tool>` (`<slug>`). A reference without a slug covers every 2a row for that tool within the named symptom.
- **Tool names.** Tool names are normalized to `mcp__roslyn__<tool>`; the b0eb94cb and 9c0caec1 transcripts register the same server under the plugin prefix `mcp__plugin_roslyn-mcp_roslyn__`, counted as the same tool. Tool cells that are not Roslyn calls (`prose`, `ToolSearch`, `Bash`, `exec (…)`, `wait → …`) are client-side records. A `wait → …` cell is a poll whose target cell ran the named Roslyn tools.
- **Quote bytes.** Quotes are raw JSONL bytes with escapes preserved, so `rg -F` against the locator file finds them. Each quote is a substring of the cited line. Its call_id or uuid, where one exists, is on that line.
- **Session tags.** Session tags are `agent:8char@repo`. Codex 8-char prefixes collide (e.g. `01a055af` = 4 sessions), so the UUID in the locator is authoritative. Codex child threads are tagged `(child <id>)`.

**Merged keys and row corrections.**

| agent | pattern / item | merged friction keys or correction |
|---|---|---|
| codex | 3#codex-exec-31s-cutoff-forces-poll | exec-wall-time-cutoff-forces-polling + codex-exec-31s-wall-time-cutoff + codex-exec-wall-time-cutoff-forces-poll |
| both | 3#defensive-reload-after-out-of-band-edit | reload-before-every-call + workspace-reload-before-compile-check + workspace-stale-auto-reload-latency |
| both | 3#workspace-handle-lost-across-agent-boundary | per-subagent-cold-workspace-load + the 2a NotFound rows |
| both | 3#per-agent-tool-discovery-tax | lazy-schema-load-per-subagent + the 2a `mcp__roslyn__recommend_workflow` and catalog rows |
| both | 3#install-layer-version-drift | reference-doc-drifts-from-live-server-version + the 2a `mcp__roslyn__server_info` rows. No 2a row backs doc drift, which is a docs defect rather than a failing call. |
| both | 3#oversized-result-truncation-parity, 3#opaque-preview-refusal-forces-apply-patch, 3#unrestored-worktree-phantom-diagnostics | Built from 2a rows seen in ≥2 sessions; no verified friction key backs them. |
| codex | row correction | By the locator's `session_meta`, the 2a `mcp__roslyn__recommend_workflow` rows tagged `01a063e6` and `01a05ca4` are `codex:01a06396@it-chat-bot` and `codex:01a03ecb@dotnet-network-documentation`. |
| claude | row correction | The lazy-schema-load quote for `ca7969ce` is a ToolSearch call (`toolu_018KAGSewQKMYWg7w9pNAvsZ`), not prose. |
| both | row correction | 5 supplied quotes did not match their line at any escape level (01a0601f#L1198, 01a06417#L681, 01a06c9a#L497, 01a05d28#L668, 01a05ef7#L67). The bytes quoted below were re-read from source. |
| both | row correction | The 2a row for the tool-store lock is `server-process-locks-tool-store`. `tool-store-lock-held-by-session-server` is a friction key, not a 2a row id. |

**Overview.**

| # | agents | id | spread claude / codex | phases (quoted sessions) | harness sensitivity | fix surface |
|---|---|---|---|---|---|---|
| 1 | codex | 3#codex-exec-31s-cutoff-forces-poll | scan 0 / ≥76 sessions; cluster 49 sessions | refactoring, mixed | Codex harness only | codex-harness |
| 2 | both | 3#defensive-reload-after-out-of-band-edit | scan explicit reloads ≤4 / ≥117 sessions; cluster 18 + 9 | refactoring, mixed | Both; Codex has roughly 50× the reload call sites | server guidance |
| 3 | both | 3#oversized-result-truncation-parity | scan 36 calls in 4 sessions / ≥100 sessions | mixed, planning-docs, refactoring | **cross-harness parity (reserved slot)** | server |
| 4 | codex | 3#opaque-preview-refusal-forces-apply-patch | scan 0 / ≥7 sessions | refactoring, mixed | Server-side; only Codex exercised it | server |
| 5 | both | 3#unrestored-worktree-phantom-diagnostics | scan restoreRequired ≤7 / ≥32 sessions | mixed, refactoring | Server-side | server |
| 6 | both | 3#workspace-handle-lost-across-agent-boundary | scan generic NotFound 1 / ≥10 sessions | planning-docs, mixed, refactoring | Both; depends on spawn mechanism | server |
| 7 | both | 3#per-agent-tool-discovery-tax | scan ToolSearch ≤23 / ALL_TOOLS ≥196 sessions | mixed, refactoring | Both; different mechanism per client | server |
| 8 | both | 3#install-layer-version-drift | rows 5 / 2 sessions; scan update-check pending ≤12 / ≥83 sessions | release-operational, planning-docs | Server-side + Claude registration | server + docs |

Claude `scan` figures carry `≤` because they are upper bounds, and Codex `scan` figures carry `≥` because they are lower bounds (see Counting bases). The one exact `scan` figure is the recounted Claude result-size cap (36 calls), which is a full enumeration of its 4 sessions.

**Cross-harness parity (reserved slot).** 3#oversized-result-truncation-parity. Two other patterns carry secondary parity evidence:
- **3#codex-exec-31s-cutoff-forces-poll.** Codex returns a placeholder at 31s; Claude moves the call to the background at 120s.
- **3#workspace-handle-lost-across-agent-boundary.** Claude in-process subagents share the server; Claude Workflow subagents and Codex child threads did not.

### 3#codex-exec-31s-cutoff-forces-poll — Codex exec cells cut Roslyn calls at ~31s

- **What happened.** If a Codex exec cell is still waiting on a Roslyn call at ~31s, it returns a `Script running` placeholder. The model then spends a `wait(cell_id)` turn on a result the server is still computing or has already produced. The 2a cutoff rows concentrate on gate-holding validation tools (see Spread → rows). Server timeouts can stack underneath the cutoff, e.g. the internal 25s phase timeout in `mcp__roslyn__validate_recent_git_changes`.

| agent | session | tool | locator | call_id | quote |
|---|---|---|---|---|---|
| codex | codex:01a06a0f@roslyn-backed-mcp | mcp__roslyn__workspace_load | `<user>/.codex/archived_sessions/rollout-2026-09-03T20-36-07-01a06a0f-119e-7e40-b8ea-7e5ab25c9ac3.jsonl#L7267` | call_55Vs2sWuj4ohBrprDvYiTziI | `Script running with cell ID 720\nWall time 31.1 seconds` |
| codex | codex:01a04941@tradewise | mcp__roslyn__project_diagnostics + mcp__roslyn__find_dead_fields + mcp__roslyn__find_dead_locals + mcp__roslyn__get_complexity_metrics | `<user>/.codex/archived_sessions/rollout-2026-08-28T11-44-04-01a04941-cda6-7d33-91b6-086769444f35.jsonl#L267` | call_seECiMDl7Py4offQTNbhioq5 | `Script running with cell ID 36\nWall time 31.0 seconds` |
| codex | codex:01a06e27@roslyn-backed-mcp | mcp__roslyn__test_run | `<user>/.codex/archived_sessions/rollout-2026-09-04T15-41-42-01a06e27-df72-7b61-b670-eefdf5e498d9.jsonl#L398` | call_uV8WgLVUPZPJQVBOrVpTNxh7 | `Script running with cell ID 47\nWall time 31.1 seconds` |
| codex | codex:01a06a0e@dotnet-network-documentation (child 01a06a5f) | mcp__roslyn__compile_check | `<user>/.codex/archived_sessions/rollout-2026-09-03T22-03-55-01a06a5f-740c-7463-a7db-d19534a250ab.jsonl#L443` | call_ws1gipa1m4uVFCoe5rihLoel | `Script running with cell ID 58\nWall time 31.1 seconds` |
| codex | codex:01a048f7@tradewise | mcp__roslyn__validate_recent_git_changes + mcp__roslyn__project_diagnostics | `<user>/.codex/archived_sessions/rollout-2026-08-28T10-23-09-01a048f7-b7a5-77c1-af06-4f5c8a249500.jsonl#L363` | call_8jZMo0wsbxRCtdbcGCueP20A | `Script running with cell ID 49\nWall time 31.0 seconds` |
| codex | codex:01a05438@tradewise | wait → mcp__roslyn__validate_recent_git_changes | `<user>/.codex/archived_sessions/rollout-2026-08-30T14-49-58-01a05438-b9ab-7591-b840-29444c3cc9ff.jsonl#L282` | call_8YWQhTcxk9ekZIhO0sxqdSTq | `exceeded the internal timeout of 25 second(s); retryable=true` |
| claude | claude:a3c84938@roslyn-backed-mcp | mcp__roslyn__test_run | `<user>/.claude/projects/C--Code-Repo-Roslyn-Backed-MCP/<session-id:a3c84938>.jsonl#L748` | toolu_01Szhbpt1VjWXzkaKPk92YjD | `MCP tool \"roslyn/test_run\" is still running after 120s. It was moved to the background as task k21d3sus7` |

- **Spread.**
  - rows (cutoff symptom): [2a#mcp__roslyn__compile_check](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a) (18 sessions), [2a#mcp__roslyn__workspace_reload](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a) (10), [2a#mcp__roslyn__test_run](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a) (9, plus 2 one-shot variants), [2a#mcp__roslyn__validate_recent_git_changes](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a) (8), [2a#mcp__roslyn__project_diagnostics](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a) (7), [2a#mcp__roslyn__workspace_load](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a) (6). One-shot rows exist on `mcp__roslyn__symbol_search`, `mcp__roslyn__symbol_impact_sweep`, `mcp__roslyn__apply_text_edit`, `mcp__roslyn__server_heartbeat`, `mcp__roslyn__preview_multi_file_edit` and `mcp__roslyn__workspace_status`.
  - scan: cutoff cells occur in ≥76 of 170 Codex Roslyn sessions and in 0 Claude sessions. The cell total is dropped (see Reconciliation).
  - cluster: 45 keys / 49 sessions, all Codex.
  - Phases: 01a06a0f@roslyn-backed-mcp mixed; 01a04941@tradewise refactoring; 01a06e27@roslyn-backed-mcp refactoring; 01a06a0e@dotnet-network-documentation mixed; 01a048f7 and 01a05438@tradewise mixed.
- **Harness sensitivity.**
  - Codex harness only: every 2a cutoff row is attributed `harness-specific`.
  - Claude calls the same tools as blocking `tool_use` with no per-cell wall clock. Its ceiling is 120s, and past it Claude moves the call to the background rather than returning a placeholder (a3c84938, 1 call in the window).
  - So the 31s boundary is client plumbing; server latency only decides which cells cross it.
- **Why it recurs.** Codex batches several Roslyn calls into one cell, sometimes with `exec_command` test runs. The calls that hold the workspace gate are the validation steps every edit loop runs. The scan finds 178 cells chaining `mcp__roslyn__workspace_reload` + `mcp__roslyn__compile_check` across ≥69 sessions. That self-inflicted part is 3#defensive-reload-after-out-of-band-edit.
- **Fix (codex-harness).** When a cell's only outstanding awaits are MCP tool calls, keep it yielding until those calls settle instead of returning `Script running` at 31s. The wait stays bounded by each MCP call's own timeout.

### 3#defensive-reload-after-out-of-band-edit — agents reload by hand before every check although the server auto-reloads stale workspaces

- **What happened.** After `apply_patch` edits (not Roslyn `*_apply` routes), agents call `mcp__roslyn__workspace_reload` right before `mcp__roslyn__compile_check` or `mcp__roslyn__project_diagnostics`. They pay the load gate every round, whether or not the workspace is stale. The default stale policy (`StalenessPolicy.AutoReload`, ExecutionGateOptions.cs:59) already reloads a watcher-flagged workspace inside the next call and stamps `_meta.staleAction`. Each reload also invalidates outstanding preview tokens.

| agent | session | tool | locator | call_id | quote |
|---|---|---|---|---|---|
| codex | codex:01a053cf@dotnet-firewall-analyzer | mcp__roslyn__workspace_reload + mcp__roslyn__compile_check | `<user>/.codex/archived_sessions/rollout-2026-08-30T12-54-35-01a053cf-1559-7790-a369-5e252a8faf5c.jsonl#L393` | call_afB3XiceJgX0xymDy0S4ZprE | `const reload=await tools.mcp__roslyn__workspace_reload({workspaceId:ws,autoRestore:false,verbose:false});\nconst compile=await tools.mcp__roslyn__compile_check({workspaceId:ws,` |
| codex | codex:01a048f7@tradewise | mcp__roslyn__workspace_reload + mcp__roslyn__compile_check | `<user>/.codex/archived_sessions/rollout-2026-08-28T10-23-09-01a048f7-b7a5-77c1-af06-4f5c8a249500.jsonl#L140` | call_oFPhOIWHzTiDt8KakP3BLc2W | `\\\"gateMode\\\": \\\"load\\\",\\r\\n    \\\"queuedMs\\\": 5580,\\r\\n    \\\"heldMs\\\": 10345` |
| codex | codex:01a05d28@tradewise | mcp__roslyn__workspace_status + mcp__roslyn__compile_check | `<user>/.codex/archived_sessions/rollout-2026-09-01T08-29-13-01a05d28-da2b-7d12-a5c9-2915d2ad8b03.jsonl#L909` | call_hrWYv1xSDxGfskNuRxJah6rN | `\\\"staleAction\\\": \\\"auto-reloaded\\\",\\r\\n    \\\"staleReloadMs\\\": 8104` |
| codex | codex:01a0601f@tradewise | mcp__roslyn__workspace_reload + mcp__roslyn__validate_workspace | `<user>/.codex/archived_sessions/rollout-2026-09-01T22-17-50-01a0601f-7a01-70b2-b11b-6c2bb0a3fea6.jsonl#L1198` | call_odKrVo4ZH04GWbMX6KSstJ0E | `\\\"staleAction\\\": \\\"auto-reloaded\\\",\\r\\n    \\\"staleReloadMs\\\": 5920` |
| codex | codex:01a03fee@dotnet-firewall-analyzer | mcp__roslyn__apply_composite_preview | `<user>/.codex/archived_sessions/rollout-2026-08-26T16-16-51-01a03fee-d1ba-7530-95be-a6e398ef3204.jsonl#L231` | call_7dcBJ4rzeb5T6Am9GTEBUdXB | `The preview token has expired because the workspace was reloaded after the preview was created.` |
| codex | codex:01a06a0f@roslyn-backed-mcp (child 01a06a68) | mcp__roslyn__test_run | `<user>/.codex/archived_sessions/rollout-2026-09-03T22-13-18-01a06a68-09e8-7db1-8908-aeb70355431a.jsonl#L226` | call_O1cucvOnmXcHFvRPjzvQtUb8 | `Call workspace_reload if the state is stale, then retry.` |

- **Spread.**
  - rows: [2a#mcp__roslyn__workspace_reload](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a) (`gate-hold-latency`; `codex-exec-31s-cutoff` ×10), [2a#mcp__roslyn__apply_composite_preview](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a) (`PreviewTokenStale`), [2a#mcp__roslyn__test_run](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a) (`invalidoperation`).
  - scan, codex (lower bound): 187 `staleAction: auto-reloaded` stamps in ≥46 sessions show the server reloading on its own after out-of-band edits. Alongside them are 447 explicit `mcp__roslyn__workspace_reload` call sites in ≥117 sessions, and 178 reload + compile_check cells in ≥69 sessions.
  - scan, claude (upper bound): 14 auto-reload stamps in ≤4 sessions, alongside 9 explicit reload calls in ≤4 sessions.
  - cluster: workspace-stale-auto-reload-latency 16 keys / 18 sessions (claude + codex); reload-before-every-call 7 keys / 9 sessions (codex).
  - Phases: 01a053cf, 01a0601f and 01a03fee refactoring; 01a048f7, 01a05d28@tradewise and 01a06a0f mixed.
- **Harness sensitivity.**
  - Both harnesses reload defensively; Codex has roughly 50× the reload call sites.
  - The cost is server-side (the gate's own `queuedMs`/`heldMs` in `_meta`), and the trigger is server guidance, not client plumbing.
  - Codex feels it more for two reasons: apply_patch is its default edit path, and the reload and check share one 31s cell (3#codex-exec-31s-cutoff-forces-poll).
- **Why it recurs.**
  - Only the refactoring-workflow prompt mentions auto-reload (RoslynPrompts.RefactoringWorkflows.cs:324); none of the default surfaces an agent reads do.
  - ServerInstructions.cs:10-19 lists `mcp__roslyn__workspace_reload` under lifecycle only.
  - Its description (WorkspaceTools.cs:103) opens "Reload a loaded workspace from disk to pick up file changes."
  - The InvalidOperation envelope says "Call workspace_reload if the state is stale" (ToolErrorHandler.cs:175).
  - Each apply_patch round re-triggers the habit.
- **Fix (server guidance).** State the AutoReload default where agents decide to reload:
  - In the `mcp__roslyn__workspace_reload` `[Description]` (WorkspaceTools.cs:103).
  - In one ServerInstructions sentence; the text is ~1,150 of the 2,048-char `ClientCharacterLimit`. The sentence: workspace-scoped calls auto-reload a watcher-flagged stale workspace and report it in `_meta.staleAction`. Reload explicitly only when a response reports `staleAction: warn` or `restoreRequired: true`, and in the latter case pass `autoRestore=true`.

### 3#oversized-result-truncation-parity — same oversized payload, loud failure in Claude, silent truncation in Codex (reserved cross-harness parity slot)

- **What happened.** The same high-fan-out tools overflow both clients' result limits, and each client fails differently.
  - Claude Code rejects the result as a tool error and saves the payload to a `tool-results` file (quoted rows: 50,584–147,962 chars), or returns a `<persisted-output>` stub naming the same file (quoted row: 61KB). Across the 4 affected sessions, 24 of 36 oversized calls took the error shape and 12 took the stub shape.
  - Codex keeps the head inline behind `Warning: truncated output (original token count: N)` (quoted rows: 10,095–13,319 tokens) and drops the tail with no error.
  - Item-count limits do not bound bytes. Claude b0eb94cb called `mcp__roslyn__find_references` with `summary:true, limit:200` and got 58,997 chars. Codex 01a06417 called it with `limit:100, summary:false` and got 12,808 tokens.

| agent | session | tool | locator | call_id | quote |
|---|---|---|---|---|---|
| claude | claude:b0eb94cb@dotnet-firewall-analyzer | mcp__roslyn__find_references | `<user>/.claude/projects/C--Code-Repo-DotNet-Firewall-Analyzer/<session-id:b0eb94cb>/subagents/workflows/wf_33f4cc07-fea/agent-a13fe7740ffe7bd66.jsonl#L44` | toolu_01Ej2Mu7dpSqmmM8vVS3y8Qf | `Error: result (58,997 characters across 1,244 lines) exceeds maximum allowed tokens. Output has been saved to` |
| claude | claude:ca03a950@dotnet-network-documentation | mcp__roslyn__find_unused_symbols | `<user>/.claude/projects/C--Code-Repo-DotNet-Network-Documentation/<session-id:ca03a950>/subagents/agent-a20d9b6c501849ec5.jsonl#L60` | toolu_01Qq2dtjEkmhZAwtcSf9Fpc7 | `Error: result (50,584 characters across 619 lines) exceeds maximum allowed tokens.` |
| claude | claude:9417cc0a@roslyn-backed-mcp | mcp__roslyn__test_related_files | `<user>/.claude/projects/C--Code-Repo-Roslyn-Backed-MCP/<session-id:9417cc0a>/subagents/workflows/wf_fc6e7b01-640/agent-a28e3ac9b58cef25a.jsonl#L310` | toolu_0173YYSNQ52xTZwyokAFUCFb | `Error: result (147,962 characters across 1,937 lines) exceeds maximum allowed tokens.` |
| claude | claude:ca03a950@dotnet-network-documentation | mcp__roslyn__get_cohesion_metrics | `<user>/.claude/projects/C--Code-Repo-DotNet-Network-Documentation/<session-id:ca03a950>/subagents/agent-a20d9b6c501849ec5.jsonl#L43` | toolu_0138y2FrdZp6k2x9ahkT66Yj | `Output too large (61KB). Full output saved to:` |
| codex | codex:01a06417@tradewise | mcp__roslyn__find_references | `<user>/.codex/archived_sessions/rollout-2026-09-02T16-47-45-01a06417-9fb4-7452-b801-7d1b622d8a00.jsonl#L681` | call_yu5cc76pwXkngwoKJbLgbLtG | `Warning: truncated output (original token count: 12808)\nTotal output lines: 904` |
| codex | codex:01a04da1@roslyn-backed-mcp | mcp__roslyn__test_related_files | `<user>/.codex/archived_sessions/rollout-2026-08-29T08-06-42-01a04da1-2a58-7bc2-8ca9-5233a6684757.jsonl#L288` | call_5pkWWzL2zKyKV8VCTKaFxkmx | `Warning: truncated output (original token count: 13319)` |
| codex | codex:01a055af@roslyn-backed-mcp | mcp__roslyn__get_source_text + mcp__roslyn__find_references | `<user>/.codex/archived_sessions/rollout-2026-08-30T21-39-06-01a055af-49d8-78b1-b00d-db77ce15778c.jsonl#L168` | call_RDJMeezRyxB0QCNi3lnHXA5d | `Warning: truncated output (original token count: 10095)` |

- **Spread.**
  - rows:
    - [2a#mcp__roslyn__find_references](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a) (claude ×1; codex ×7 + 1, including `batched-with-large-read`)
    - [2a#mcp__roslyn__test_related_files](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a) (claude ×1; codex ×2 + 1)
    - [2a#mcp__roslyn__symbol_search](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a) (codex ×19), [2a#mcp__roslyn__get_source_text](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a) (×3 + 1), [2a#mcp__roslyn__compile_check](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a) (×2), [2a#mcp__roslyn__get_complexity_metrics](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a) (×2 + 1), [2a#mcp__roslyn__semantic_search](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a) (×2), [2a#mcp__roslyn__find_references_bulk](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a) (×2)
    - [2a#mcp__roslyn__get_coupling_metrics](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a), [2a#mcp__roslyn__get_cohesion_metrics](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a), [2a#mcp__roslyn__find_unused_symbols](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a), [2a#mcp__roslyn__find_dead_fields](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a)
    - one-shot truncation rows on `mcp__roslyn__workspace_load`, `mcp__roslyn__rename_preview`, `mcp__roslyn__impact_analysis`, `mcp__roslyn__document_symbols`, `mcp__roslyn__get_symbol_outline` and `mcp__roslyn__project_diagnostics`. Per-call counts are in these 2a rows.
  - scan, claude (exact, full enumeration of the 4 sessions): **36 oversized Roslyn calls** — 24 rejected with `exceeds maximum allowed tokens`, 12 returned as a `<persisted-output>` stub. By session: b0eb94cb 32, ca03a950 2, 9417cc0a 1, 9c0caec1 1. b0eb94cb's 32 are `mcp__roslyn__get_coupling_metrics` 19 and `mcp__roslyn__find_references` 13, one per Workflow-subagent transcript, and none in its main transcript. This is the single per-call basis for this phenomenon; see Reconciliation for how it relates to the narrower error-only count of 24.
  - scan, codex (lower bound): truncated Roslyn cells in ≥100 sessions. The cell total and per-tool tally are dropped (see Reconciliation).
  - cluster: symbol_search-output-truncated-by-harness 5 sessions (codex); claude-truncation-forces-refetch 3 sessions (claude).
  - Phases: claude b0eb94cb planning-docs; 9417cc0a, ca03a950 and 9c0caec1 mixed. codex 01a06417 mixed; 01a04da1 and 01a055af@roslyn-backed-mcp refactoring.
- **Harness sensitivity.** Cross-harness parity: the server writes the same payload for both clients, and the client decides how it fails.
  - Claude fails loudly in both of its shapes: 24 of 36 as an explicit tool error, 12 as a stub that names the file. Either way the full payload is on disk for the model to re-read or narrow.
  - Codex fails silently: partial JSON inline, so a reference list missing its tail reads as complete. Codex's cap also applies per exec cell, so batched calls share one budget ([2a#mcp__roslyn__find_references](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a), `01a055af` `batched-with-large-read`).
  - 2a attributes the symptoms `harness-specific`, but the shared root cause is server response size, and only a server fix removes it for both clients.
- **Why it recurs.** Every affected tool bounds rows, not bytes:

  | tool | row cap | source |
  |---|---|---|
  | `mcp__roslyn__find_references` | `limit=100` | SymbolTools.cs:270 |
  | `mcp__roslyn__test_related_files` | `maxResults=100` | ValidationTools.cs:468 |
  | `mcp__roslyn__get_coupling_metrics` | `limit=100` | CouplingAnalysisTools.cs:24 |
  | `mcp__roslyn__find_unused_symbols` | `limit=50` | AdvancedAnalysisTools.cs:24 |
  | `mcp__roslyn__find_dead_fields` | `limit=50` | AdvancedAnalysisTools.cs:388 |

  Per-row preview text, absolute paths and handles push even default calls past both limits on solutions with 10+ projects. The b0eb94cb tally is the clearest case: the same two tools, called once per fan-out subagent, overflowed on all 32 calls.
- **Fix (server).** Add a serialized-size budget to these list tools. When the JSON would exceed a character ceiling set below the smallest observed client limit, stop adding rows and return `hasMore` plus the next `offset`. That is the paging contract `mcp__roslyn__find_references` already exposes (SymbolTools.cs:271). Both clients then get complete, paged JSON instead of a saved-to-file error or a silently cut tail.

### 3#opaque-preview-refusal-forces-apply-patch — refactoring previews refuse without a reason, so agents hand-edit

- **What happened.** Refactoring previews refuse with an InvalidOperation envelope that gives no reason. The agent cannot correct its inputs, so it falls back to hand edits with apply_patch. Those hand edits in turn feed 3#defensive-reload-after-out-of-band-edit.

| agent | session | tool | locator | call_id | quote |
|---|---|---|---|---|---|
| codex | codex:01a054a4@dotnet-firewall-analyzer | mcp__roslyn__move_type_to_file_preview | `<user>/.codex/archived_sessions/rollout-2026-08-30T16-47-45-01a054a4-8e8b-77b1-ae52-986453e7ad5a.jsonl#L277` | call_3kncKsadhVxvDrCp8upKVwTX | `The operation is not valid in the current state. Check the tool contract and retry.` |
| codex | codex:01a06e27@dotnet-network-documentation (child 01a06ec1) | mcp__roslyn__extract_type_preview | `<user>/.codex/archived_sessions/rollout-2026-09-04T18-29-13-01a06ec1-3f9b-7e42-ad5b-ab49ec89cbde.jsonl#L143` | call_awYAvPuNbjTLkVpW5LGPxh6A | `\\\"category\\\": \\\"InvalidOperation\\\",\\r\\n  \\\"tool\\\": \\\"extract_type_preview\\\",` |
| codex | codex:01a04e18@dotnet-firewall-analyzer | mcp__roslyn__preview_multi_file_edit | `<user>/.codex/archived_sessions/rollout-2026-08-29T10-16-51-01a04e18-4f19-73e0-a4b6-034c11aa9420.jsonl#L179` | call_ka2UnlOaTfK3tgPVNmylyPEH | `The operation is not valid in the current state. Check the tool contract and retry.` |
| codex | codex:01a049e6@dotnet-firewall-analyzer | mcp__roslyn__symbol_refactor_preview | `<user>/.codex/archived_sessions/rollout-2026-08-28T14-43-45-01a049e6-4dc6-7dd0-ab56-d1f1f8c56877.jsonl#L508` | call_6yQbDcRynF4nRiErhrQxgzhu | `The operation is not valid in the current state. Check the tool contract and retry.` |
| codex | codex:01a055af@dotnet-firewall-analyzer | mcp__roslyn__change_type_namespace_preview | `<user>/.codex/archived_sessions/rollout-2026-08-30T21-39-32-01a055af-b0b1-7a30-9787-62b0276f77e5.jsonl#L133` | call_JuzNVrYtMYrwKfiPhqX69UVZ | `The operation is not valid in the current state. Check the tool contract and retry.` |
| codex | codex:01a05db7@dotnet-network-documentation | prose | `<user>/.codex/archived_sessions/rollout-2026-09-01T11-05-23-01a05db7-d1c4-7b02-a1b0-2f87e1489620.jsonl#L1349` | prose | `` Its extract-method preview could not represent the stateful region safely (`InvalidOperation`), so I’m applying the explicit fallback `` |

- **Spread.**
  - rows: [2a#mcp__roslyn__move_type_to_file_preview](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a) (intermittent, 2); [2a#mcp__roslyn__preview_multi_file_edit](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a) (`invalidoperation` intermittent 3; `invalidargument` deterministic 4); [2a#mcp__roslyn__extract_type_preview](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a); [2a#mcp__roslyn__extract_method_preview](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a); [2a#mcp__roslyn__change_type_namespace_preview](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a); [2a#mcp__roslyn__symbol_refactor_preview](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a).
  - scan, codex (lower bound): 12 generic InvalidOperation envelopes in ≥7 sessions:

    | tool | envelopes |
    |---|---|
    | `mcp__roslyn__move_type_to_file_preview` | 6 |
    | `mcp__roslyn__preview_multi_file_edit` | 2 |
    | `mcp__roslyn__symbol_refactor_preview` | 1 |
    | `mcp__roslyn__change_type_namespace_preview` | 1 |
    | `mcp__roslyn__extract_method_preview` | 1 |
    | `mcp__roslyn__extract_type_preview` | 1 |

  - scan, claude: 0 envelopes. Per §1, Claude's refactoring share is 0%.
  - Phases: refactoring 01a054a4, 01a04e18, 01a049e6 and 01a055af@dotnet-firewall-analyzer; mixed 01a06e27@dotnet-network-documentation and 01a05db7.
- **Harness sensitivity.** Server-side; only Codex exercised it. The server's ToolErrorHandler produces the envelope text, independent of the client.
- **Why it recurs.** The refactoring services refuse with plain `InvalidOperationException`: 138 throw sites across 11 services in `src/RoslynMcp.Roslyn/Services`. One is `TypeMoveService`, which backs `mcp__roslyn__move_type_to_file_preview`. None of them uses `PublicInvalidOperationException`. ToolErrorHandler.cs:173-176 replaces any plain message that lacks a stale/workspace keyword with the generic text, so the real refusal reason never leaves the server.
- **Fix (server).** In the refactoring services, throw preview refusals as `PublicInvalidOperationException` with a reviewed reason string; that type already travels the public-message path at ToolErrorHandler.cs:159-161. Start with `TypeMoveService`, since `mcp__roslyn__move_type_to_file_preview` produced 6 of the 12 generic envelopes.

### 3#unrestored-worktree-phantom-diagnostics — compile_check runs on a workspace its own load flagged restoreRequired

- **What happened.** Worktree executors load a fresh checkout, and `mcp__roslyn__workspace_load` reports `restoreRequired: true`. `mcp__roslyn__compile_check` runs anyway and returns unresolved-reference errors (CS0246/CS0234 text) that disappear after restore: 46 in one session, 24,654 in another. Validation reads red, and agents chase bugs that don't exist.

| agent | session | tool | locator | call_id | quote |
|---|---|---|---|---|---|
| claude | claude:ca7969ce@dotnet-network-documentation | mcp__roslyn__workspace_load | `<user>/.claude/projects/C--Code-Repo-DotNet-Network-Documentation/<session-id:ca7969ce>/subagents/agent-a8c903a0cfd2df6e7.jsonl#L88` | toolu_01FxjRAURtrDiecsVGxyRMqJ | `\"restoreRequired\": true,` |
| claude | claude:ca7969ce@dotnet-network-documentation | mcp__roslyn__compile_check | `<user>/.claude/projects/C--Code-Repo-DotNet-Network-Documentation/<session-id:ca7969ce>/subagents/agent-a8d0228deabcb3dd7.jsonl#L124` | toolu_018DLRosx6b51XtfPtjUKXxr | `\"errorCount\": 46,` |
| claude | claude:5051da13@roslyn-backed-mcp | mcp__roslyn__compile_check | `<user>/.claude/projects/C--Code-Repo-Roslyn-Backed-MCP/<session-id:5051da13>/subagents/workflows/wf_86b7fef7-5d3/agent-a818ce3ba541211c8.jsonl#L90` | toolu_01F4wk6ev8PuHdXvW9GfP5W9 | `\"errorCount\": 24654,` |
| claude | claude:9417cc0a@roslyn-backed-mcp | mcp__roslyn__compile_check | `<user>/.claude/projects/C--Code-Repo-Roslyn-Backed-MCP/<session-id:9417cc0a>.jsonl#L1274` | toolu_01RSrCRa2gTA6jAUktazExTA | `could not be found (are you missing a using directive or an assembly reference?)` |
| claude | claude:9417cc0a@roslyn-backed-mcp | mcp__roslyn__workspace_load | `<user>/.claude/projects/C--Code-Repo-Roslyn-Backed-MCP/<session-id:9417cc0a>.jsonl#L1284` | toolu_01SKwX4AzTE16AiFAWG3sWxX | `Missing analyzer build output (e.g. an analyzer project` |
| codex | codex:01a06c9a@bioremote | mcp__roslyn__workspace_reload | `<user>/.codex/archived_sessions/rollout-2026-09-04T08-27-44-01a06c9a-8f51-76c0-850d-4cb0a646f505.jsonl#L497` | call_mYKZAjXn2kJMMkOoHwLJruDK | `\"restoreRequired\": true,\r\n  \"buildRequired\": false,\r\n  \"restoreHint\": \"Package-restore inputs changed since the last restore.` |

- **Spread.**
  - rows: [2a#mcp__roslyn__compile_check](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a) (`false-errors-unrestored-workspace`, `phantom-cs0246-before-restore`, `stale-reference-errors-before-restore`, `phantom-errors-unrestored-workspace` ×2); [2a#mcp__roslyn__workspace_load](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a) (`restorerequired-on-fresh-worktree`, `restorerequired-no-auto-restore`, `not-ready-after-autorestore-analyzer-build-required`, `restorehint-points-to-cli`, `restore-required-persists-after-reload`).
  - scan, claude (upper bound): `restoreRequired: true` in 16 results across ≤7 sessions, 15 of them from `mcp__roslyn__workspace_load`. Five Claude sessions have compile_check results with the missing-reference text: 1bec7d73, ca7969ce, 5051da13, 9417cc0a, a78cb38f. All five are among those 7, and none is on §0's excluded list.
  - scan, codex (lower bound): `restoreRequired: true` in 155 results across ≥32 sessions (`mcp__roslyn__workspace_load` 62, `mcp__roslyn__workspace_reload` 59).
  - Phases: every Claude session is a mixed worktree fan-out, with subagent counts 9417cc0a 16, ca7969ce 11, 1bec7d73 12, 5051da13 10 and a78cb38f 20. Codex 01a06c9a@bioremote is refactoring, with 12 subagents.
- **Harness sensitivity.** Server-side; no client plumbing is involved. In this window only Claude has phantom-error rows, but Codex reaches the same unrestored state in ≥32 sessions, against Claude's ≤7.
- **Why it recurs.** WorkspaceManager.cs:1194-1224 computes `session.RestoreRequired` at load, but CompileCheckService.cs and CompileCheckTools.cs never read it. Their only reference to restore is prose in CompileCheckTools.cs:22. Every worktree-isolated executor starts unrestored, so each fan-out run reproduces the problem.
- **Fix (server).** Gate `mcp__roslyn__compile_check` on `session.RestoreRequired`. When it is true, return a structured restore-required result with no diagnostic list. The result names `mcp__roslyn__workspace_reload` with `autoRestore=true` (WorkspaceTools.cs:103) as the recovery.

### 3#workspace-handle-lost-across-agent-boundary — workspace ids handed to child agents go dead, and every miss reads as the same NotFound

- **What happened.** Orchestrators pass a workspaceId to spawned agents as prompt text. In Claude Workflow-tool subagents and Codex child threads, that id is often dead, or the child reloads the workspace from cold. Every miss returns the same generic NotFound, whether the cause is a dead workspace or a stale symbolHandle. So agents retry blind, load again, or fall back to grep. Where the ids in the evidence rows came from:
  - Evidence row 1 passed `942a26bc…`, which first appears in the main session at `<user>/.claude/projects/C--Code-Repo-DotNet-Firewall-Analyzer/<session-id:b0eb94cb>.jsonl#L89`.
  - Evidence row 3 passed `d7473766…`, which also appears in the parent rollout at `<user>/.codex/archived_sessions/rollout-2026-09-03T20-35-53-01a06a0e-dbef-76c0-97e2-a626d4eff724.jsonl#L114`.
  - Evidence row 4 used a symbolHandle plus the child's own `4f26d88d…`, first seen at `<user>/.codex/archived_sessions/rollout-2026-09-03T20-58-29-01a06a23-8b33-7aa2-b125-bc65450455ae.jsonl#L111`.
  - Evidence row 5's `8227340a…` first appears in the same child at `<user>/.codex/archived_sessions/rollout-2026-09-03T21-26-22-01a06a3d-12c6-7033-9405-6e4362279dbd.jsonl#L117`.

| agent | session | tool | locator | call_id | quote |
|---|---|---|---|---|---|
| claude | claude:b0eb94cb@dotnet-firewall-analyzer | mcp__roslyn__workspace_status | `<user>/.claude/projects/C--Code-Repo-DotNet-Firewall-Analyzer/<session-id:b0eb94cb>/subagents/workflows/wf_33f4cc07-fea/agent-a13fe7740ffe7bd66.jsonl#L10` | toolu_016ae5PM8bj1DMqLwc8GHFxL | `The requested item was not found. Ensure the workspace is loaded and the identifier is correct.` |
| claude | claude:b0eb94cb@dotnet-firewall-analyzer | mcp__roslyn__find_references | `<user>/.claude/projects/C--Code-Repo-DotNet-Firewall-Analyzer/<session-id:b0eb94cb>/subagents/workflows/wf_33f4cc07-fea/agent-a0c68214f9dd9a98a.jsonl#L33` | toolu_017fEkJk7L53138YB9yihFZA | `The requested item was not found. Ensure the workspace is loaded and the identifier is correct.` |
| codex | codex:01a06a0e@dotnet-network-documentation (child 01a06a23) | mcp__roslyn__symbol_search | `<user>/.codex/archived_sessions/rollout-2026-09-03T20-58-29-01a06a23-8b33-7aa2-b125-bc65450455ae.jsonl#L94` | call_RYBR1Cus48jhGAg4cjMtAWG9 | `The requested item was not found. Ensure the workspace is loaded and the identifier is correct.` |
| codex | codex:01a06a0e@dotnet-network-documentation (child 01a06a23) | mcp__roslyn__find_references | `<user>/.codex/archived_sessions/rollout-2026-09-03T20-58-29-01a06a23-8b33-7aa2-b125-bc65450455ae.jsonl#L124` | call_hPeclPgXb1yF1BYz63gI2qm1 | `The requested item was not found. Ensure the workspace is loaded and the identifier is correct.` |
| codex | codex:01a06a0e@dotnet-network-documentation (child 01a06a3d) | mcp__roslyn__workspace_reload + mcp__roslyn__compile_check | `<user>/.codex/archived_sessions/rollout-2026-09-03T21-26-22-01a06a3d-12c6-7033-9405-6e4362279dbd.jsonl#L503` | call_vQpmPxTIrOEDbg2ZNauTb0W9 | `The requested item was not found. Ensure the workspace is loaded and the identifier is correct.` |
| codex | codex:01a05dbf@tradewise (child 01a05dd8) | mcp__roslyn__workspace_load | `<user>/.codex/archived_sessions/rollout-2026-09-01T11-41-06-01a05dd8-87df-7a81-bf74-00a3c60bfe42.jsonl#L865` | call_5kj71w9zZu9ISp4sTMRsZzUX | `\\\"workspaceVersion\\\": 1,` |

- **Spread.**
  - rows: [2a#mcp__roslyn__find_references](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a) (`notfound` deterministic, 3 sessions, both harnesses; `symbolhandle-notfound-after-fresh-search`; `symbolhandle-keynotfound`); [2a#mcp__roslyn__workspace_status](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a); [2a#mcp__roslyn__symbol_search](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a) (`notfound` ×2); [2a#mcp__roslyn__get_complexity_metrics](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a); [2a#mcp__roslyn__security_diagnostics](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a); [2a#mcp__roslyn__get_coupling_metrics](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a); [2a#mcp__roslyn__impact_analysis](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a); [2a#mcp__roslyn__find_duplicated_code](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a); [2a#mcp__roslyn__workspace_reload](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a) (`notfound-after-prior-success`); [2a#mcp__roslyn__workspace_close](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a). Per-call NotFound counts are in these 2a rows.
  - scan, claude: every Claude generic NotFound envelope is in b0eb94cb, spread across 76 Workflow-subagent files and 0 direct-subagent files. The envelope total and per-tool tally are dropped (see Reconciliation).
  - scan, codex (lower bound): 24 envelopes in ≥10 sessions. By tool: `mcp__roslyn__find_references` 10, `mcp__roslyn__get_source_text` 4, and 2 each for `mcp__roslyn__find_implementations`, `mcp__roslyn__workspace_reload` and `mcp__roslyn__project_diagnostics`, plus others.
  - cluster: the lazy-schema-load-per-subagent cluster (13 keys / 13 sessions, both harnesses) includes per-subagent-cold-workspace-load, stale-workspace-id-in-subagent-prompts and per-subagent-cold-workspace-bootstrap.
  - Phases: b0eb94cb planning-docs (187 subagents); 01a06a0e@dotnet-network-documentation mixed (51); 01a05dbf@tradewise refactoring (3); 01a06c9a@bioremote refactoring (12).
- **Harness sensitivity.** Both harnesses; the outcome depends on how the child is spawned.
  - **Claude in-process subagents share the parent's server.** 9c0caec1 reused one id 22× across 2 direct-subagent files (0 Workflow-subagent files), and none of its subagent files contains a NotFound. The id is `29b0dfe6…`, first seen at `<user>/.claude/projects/C--Code-Repo-TradeWise/<session-id:9c0caec1>.jsonl#L194`.
  - **Claude Workflow subagents did not share it.** In b0eb94cb, every file with a NotFound is a Workflow subagent.
  - **Codex child threads load from cold.** 01a05dd8 gets a fresh id at `workspaceVersion: 1`.
  - The client decides whether a child shares server state; the server decides how a miss is reported.
- **Why it recurs.** Fan-out workflows pass workspace ids through prompts: /backlog-remediate executors, and Codex spawn trees of 3–59 children. The server then discards the message that would tell a dead workspace from a stale handle.
  - WorkspaceManager.cs:1367-1371 throws a `KeyNotFoundException` naming the id and the active-session count.
  - ToolErrorHandler.BuildSafeNotFoundMessage (ToolErrorHandler.cs:559-572) turns it into the same generic string a stale symbolHandle gets.
  - Only tracked evictions and host recycles get the separate WorkspaceEvicted envelope (WorkspaceManager.cs:1342-1365, ToolErrorHandler.cs:105-110).
- **Fix (server).** At WorkspaceManager.cs:1367, throw a dedicated public exception for an unknown workspaceId. Give it its own category, separate from symbol/document NotFound, and carry the id, the active-session count and the recovery (`mcp__roslyn__workspace_list` / `mcp__roslyn__workspace_load`). `NotFound` then means only a symbol, document or handle miss.

### 3#per-agent-tool-discovery-tax — every agent rediscovers the Roslyn tools, and the server's router points at a non-tool

- **What happened.** Each agent rediscovers the Roslyn tools before its first call.
  - Claude subagents run ToolSearch `select:` over deferred schemas.
  - Codex sessions filter the static `ALL_TOOLS` catalog in exec cells. Full dumps get truncated (90,949 tokens), and guessed names that don't exist (`mcp__roslyn__read_source`) silently match nothing.
  - The server's own router, `mcp__roslyn__recommend_workflow`, falls back to `discover_capabilities`, which neither client can call as a tool.

| agent | session | tool | locator | call_id | quote |
|---|---|---|---|---|---|
| claude | claude:9417cc0a@roslyn-backed-mcp | ToolSearch | `<user>/.claude/projects/C--Code-Repo-Roslyn-Backed-MCP/<session-id:9417cc0a>.jsonl#L828` | toolu_01GBpXnuk8aqXH6kHRDjYDyr | `select:mcp__roslyn__workspace_list,mcp__roslyn__workspace_load,mcp__roslyn__compile_check,mcp__roslyn__test_run,mcp__roslyn__workspace_health` |
| claude | claude:ca7969ce@dotnet-network-documentation | ToolSearch | `<user>/.claude/projects/C--Code-Repo-DotNet-Network-Documentation/<session-id:ca7969ce>/subagents/agent-a8c903a0cfd2df6e7.jsonl#L55` | toolu_018KAGSewQKMYWg7w9pNAvsZ | `select:mcp__roslyn__workspace_load,mcp__roslyn__compile_check,mcp__roslyn__test_run` |
| codex | codex:01a06c9a@bioremote | exec (ALL_TOOLS lookup) | `<user>/.codex/archived_sessions/rollout-2026-09-04T08-27-44-01a06c9a-8f51-76c0-850d-4cb0a646f505.jsonl#L470` | call_6HTMZwjvoY8YTM6RK2RZBhWR | `Warning: truncated output (original token count: 90949)` |
| codex | codex:01a05ef7@dotnet-firewall-analyzer | exec (ALL_TOOLS lookup) | `<user>/.codex/archived_sessions/rollout-2026-09-01T16-54-36-01a05ef7-8971-7f22-a7d7-408202623b8e.jsonl#L58` | call_r5CLE6A0blH94cHTVCmvQ2pF | `\"mcp__roslyn__find_references\",\n\"mcp__roslyn__read_source\",` |
| codex | codex:01a06417@tradewise | mcp__roslyn__recommend_workflow | `<user>/.codex/archived_sessions/rollout-2026-09-02T16-47-45-01a06417-9fb4-7452-b801-7d1b622d8a00.jsonl#L2401` | call_gdUcZP7AdXgnHuH9EuNhfXSg | `The task does not match a high-confidence first-hop rule; ask for a category-specific capability view before selecting tools.` |
| codex | codex:01a05ef7@dotnet-firewall-analyzer | mcp__roslyn__recommend_workflow | `<user>/.codex/archived_sessions/rollout-2026-09-01T16-54-36-01a05ef7-8971-7f22-a7d7-408202623b8e.jsonl#L67` | call_xFkjpWNWXYW5lgHWUXwYV3kk | `\\\"primaryTools\\\": [\\r\\n    \\\"discover_capabilities\\\"\\r\\n  ]` |

- **Spread.**
  - rows: [2a#mcp__roslyn__recommend_workflow](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a) (`references-nonexistent-tool`, `non-actionable-routing`, `low-value-fallback-response`, `generic-fallback-response`, `generic-first-hop-fallback`, `invalidargument-param-name`); [2a#all_tools.filter](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a) (`codex-catalog-dump-truncated`; a Codex catalog lookup, not a Roslyn tool); [2a#mcp__roslyn__get_source_text](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a) (`discoverability-guessed-nonexistent-tool-name`).
  - scan, claude (upper bound): 221 Roslyn ToolSearch calls in ≤23 sessions, 198 of them from subagent files. The session count exceeds the 17 included Claude sessions because the scan is mtime-based (see Counting bases).
  - scan, codex (lower bound): `ALL_TOOLS` lookups naming roslyn in 1,392 exec cells across ≥196 sessions. That count includes lookup-only sessions with no Roslyn call, so it exceeds the 170-session call set in one direction while the narrower rollout enumeration (see Reconciliation) holds it down in the other.
  - scan: the `mcp__roslyn__recommend_workflow` generic fallback appears in ≥12 Codex sessions and 0 Claude sessions.
  - cluster: codex-repeated-all-tools-catalog-lookup 14 sessions (codex); lazy-schema-load-per-subagent 13 (both); tool-catalog-description-boilerplate-bloats-broad-lookup 11 (codex); planner-reviewer-subagents-skip-roslyn 3 (claude).
  - Phases: mixed 9417cc0a, ca7969ce and 01a06417; refactoring 01a06c9a and 01a05ef7.
- **Harness sensitivity.** Both harnesses, through different mechanisms.
  - Claude makes narrow exact-name round trips, repeated per subagent; roles that never search never touch Roslyn.
  - Codex filters the whole catalog, bounded by the exec output cap, and a wrong name fails silently.
  - The server's contribution is the same for both: per-tool description size (tracked by the `method-diet-*` backlog rows) and a router fallback that names something that isn't a tool.
- **Why it recurs.** Spawned agents start with no schemas loaded, and the documented discovery path dead-ends in both clients:
  - ServerInstructions.cs:13-17 names lifecycle and validation tools exactly but describes navigation only by category ("symbols, definitions, references").
  - The no-match branch of `mcp__roslyn__recommend_workflow` (WorkflowRecommendationTools.cs:105-110) returns `PrimaryTools: ["discover_capabilities"]`.
  - That name is registered as an MCP prompt (RoslynPrompts.AnalysisWorkflows.cs:90), not a tool.
- **Fix (server).** Replace `discover_capabilities` in the no-match fallback with concrete, callable tools per category. Emit them as the server's bare names; clients see them as e.g. `mcp__roslyn__symbol_search`, `mcp__roslyn__find_references`, `mcp__roslyn__go_to_definition`, `mcp__roslyn__get_source_text`, `mcp__roslyn__compile_check`. One exact-name lookup (ToolSearch `select:` or an `ALL_TOOLS` name filter) then resolves the router's pick.

### 3#install-layer-version-drift — release audits can't trust version identity (release lens)

- **What happened.** In release and install audits, version identity is unreliable in five ways:
  - `mcp__roslyn__server_info` reports `update.updateAvailable:false` while the NuGet check is still `pending`.
  - The running stdio server keeps its launch version until the host restarts.
  - One session can carry two registrations at different versions.
  - Uninstalling the global tool mid-session was denied on the tool-store path; 2a attributes the cause as unknown.
  - Repo reference docs drift from the live server. DotNet-Network-Documentation's `ai_docs/references/tooling/roslyn_mcp_usage.md` cites server version `1.33.2.0`, while the live `mcp__roslyn__server_info` in the same session reports `4.0.0`.

| agent | session | tool | locator | call_id | quote |
|---|---|---|---|---|---|
| claude | claude:3c572d4b@roslyn-backed-mcp | mcp__roslyn__server_info | `<user>/.claude/projects/C--Code-Repo-Roslyn-Backed-MCP/<session-id:3c572d4b>.jsonl#L45` | toolu_01T786Cai2JUfq5s97eNPQdd | `"update":{"current":"4.0.0","latest":null,"updateAvailable":false,"command":null,"checkStatus":"pending","lastCheckedAt":null}` |
| claude | claude:cb593a23@roslyn-backed-mcp | mcp__roslyn__server_info | `<user>/.claude/projects/C--Code-Repo-Roslyn-Backed-MCP/<session-id:cb593a23>.jsonl#L45` | toolu_018HG5Lvf5ZLypqM4CfHw7qJ | `"update":{"current":"4.1.0","latest":null,"updateAvailable":false,"command":null,"checkStatus":"pending","lastCheckedAt":null}` |
| claude | claude:532d14a3@roslyn-backed-mcp | prose | `<user>/.claude/projects/C--Code-Repo-Roslyn-Backed-MCP/<session-id:532d14a3>.jsonl#L806` | prose (uuid 015638d7-b3f1-4456-b637-2b129890a83c) | `` The running server still reports `4.1.1` (pid 47736) because it launched before the cut. `` |
| claude | claude:cb593a23@roslyn-backed-mcp | prose | `<user>/.claude/projects/C--Code-Repo-Roslyn-Backed-MCP/<session-id:cb593a23>.jsonl#L62` | prose (uuid 8cd77fe0-0698-4f13-b3bc-753b7bb6421a) | `` So this session has two live Roslyn servers with the same canonical name: the plugin one (`mcp__plugin_roslyn-mcp_roslyn__*`) at 4.1.1, and the repo-local one (`mcp__roslyn__*`) at **4.1.0** `` |
| claude | claude:532d14a3@roslyn-backed-mcp | Bash | `<user>/.claude/projects/C--Code-Repo-Roslyn-Backed-MCP/<session-id:532d14a3>.jsonl#L1316` | toolu_01NvQGKC5wfVXoR6ZHn2ZpAS | `Access to the path '<user>\\.dotnet\\tools\\.store\\darylmcd.roslynmcp\\4.1.1' is denied.` |
| codex | codex:01a0451f@dotnet-network-documentation | prose | `<user>/.codex/archived_sessions/rollout-2026-08-27T16-28-06-01a0451f-7b39-7ba3-b559-29a7c56b905a.jsonl#L140` | prose | `the Roslyn MCP usage reference reports an obsolete server identity/version and catalog size` |
| codex | codex:01a03fc6@dotnet-network-documentation | mcp__roslyn__server_info (exec cell) | `<user>/.codex/archived_sessions/rollout-2026-08-26T15-33-04-01a03fc6-bd2c-7140-a624-031e2ea34679.jsonl#L86` | call_zJ5lyRJSfeyiwYY3i7jZ39FX | `\"server\":\"roslyn-mcp\",\"version\":\"4.0.0+be21cb8244c700f30b6cf3669e4bb4977565ef95\"` |
| codex | codex:01a03fc6@dotnet-network-documentation | exec → exec_command (reads `ai_docs/references/tooling/roslyn_mcp_usage.md`) | `<user>/.codex/archived_sessions/rollout-2026-08-26T15-33-04-01a03fc6-bd2c-7140-a624-031e2ea34679.jsonl#L155` | call_KnOq2Xz7OUUprhFWjSXK2Ovv | ``server version `1.33.2.0` (`darylmcd.roslynmcp` global tool, installed 2026-05-05)`` |

- **Spread.**
  - rows, update check: `pending` + `updateAvailable:false` in 5 Claude sessions. Four are release-operational: 3c572d4b, 532d14a3, cb593a23 and b4a3a083, which is all 4 of Claude's release-operational sessions per §1. The fifth, ee6273ee, is mixed with a release split.
  - rows, doc drift: 2 Codex planning-docs sessions. 01a0451f comments on the drift in prose. 01a03fc6 read the reference doc (L155) after the live `mcp__roslyn__server_info` call (L86) and did not comment on the mismatch. No 2a row backs doc drift.
  - scan, `checkStatus: pending`: claude 17× in ≤12 sessions (upper bound); codex 114× in ≥83 sessions (lower bound).
  - scan, `checkStatus: succeeded`: claude 2× in 1 session; codex 8× in ≥4 sessions. So `pending` occurs in both harnesses.
  - 2a refs: all on [2a#mcp__roslyn__server_info](20260913T200750Z_roslyn-mcp-retro-evidence.md#2a): `update-check-pending-on-first-probe`, `update-check-never-completes`, `update-check-pending-false-negative`, `update-check-pending`, `update-block-reports-no-update-while-check-pending`, `stale-version-until-host-restart`, `duplicate-registration-version-skew`, `previous-pid-overwritten-by-probe-process`, `toolsearch-no-matching-deferred-tools-after-disconnect`, `server-process-locks-tool-store`.
  - Phases: release-operational (Claude update check); planning-docs (Codex doc drift).
- **Harness sensitivity.**
  - The update-block false negative is server-side: every client gets the same JSON.
  - Duplicate registrations come from Claude's registration model: two prefixes in one session (cb593a23).
  - The pinned launch version comes from the host lifecycle and affects any client that keeps a long-lived stdio child.
  - Doc drift is repo documentation, not client plumbing.
- **Why it recurs.** Release audits probe once per fresh process, so they hit this every time:
  - NuGetVersionChecker.GetLatestVersion (NuGetVersionChecker.cs:177-200) starts the NuGet fetch only on first access, so the first `mcp__roslyn__server_info` call of every process reads `pending`.
  - ServerTools.BuildUpdateInfo (ServerTools.cs:281-284) sets `UpdateAvailable` to false whenever `latest` is null, so "unknown" and "up to date" serialize the same way.
- **Fix (server).** Make `update.updateAvailable` nullable and emit null unless `checkStatus` is `succeeded` (ServerTools.cs:281-299).

## 4. Suggested findings (up to 8)

These findings are ranked and informational only; nothing here writes the backlog. Findings are ordered by priority hint, then by whether the failure reproduced in both harnesses, then by cost per incident, then by how many sessions they span.

- **Locators.** `CC/` = `~/.claude/projects/` and `CX/` = `~/.codex/archived_sessions/`. Each `[Qn]` resolves in its finding's locator table, which gives the agent, the harness-tagged session, `path#Lline`, and the call_id (or `prose`).
- **Quote form.** Every quote is verbatim.
  - Quotes containing `\n` or `\\\"` are raw JSONL bytes.
  - JSON-field quotes such as `"errorCount": 24654,` are shown decoded; the raw line has escaped quotes.
  - Every quote and call_id below was re-matched against its line in this pass. Parents of Codex child threads were re-read from `session_meta`.
- **Tool names.** Tools are written as `mcp__roslyn__<tool>`. Verbatim quotes, 2a/2b/§3 anchor ids, and code identifiers keep their original form. `discover_capabilities` is a prompt, not a tool, so it has no prefix.
- **Code anchors.** All were re-read at repo HEAD `bdd54e47`. Code facts stated in a finding are as of that commit.

| rank | agents | id | priority | surface | title |
|---|---|---|---|---|---|
| 1 | both | `unknown-workspace-id-error-category` | high | server | Give an unknown workspaceId its own error, not the generic NotFound |
| 2 | both | `list-tool-response-byte-budget` | high | codex-harness, claude-harness | Keep oversized results retrievable in both clients; add a server byte budget |
| 3 | claude (codex adjacent, see 4.3) | `compile-check-restore-required-gate` | high (single-harness) | server | Gate mcp__roslyn__compile_check on the load's restore/build-required flags |
| 4 | codex | `codex-exec-cell-mcp-await-cutoff` | high (single-harness) | codex-harness | Keep Codex exec cells yielding while only MCP calls are outstanding |
| 5 | both | `preview-refusal-public-reasons` | medium | server | Replace generic InvalidOperation/InvalidArgument text with reviewed reasons |
| 6 | both | `diagnostics-scope-and-filter-honesty` | medium | server | Compile only owning projects; add a severity-filtered diagnostics total |
| 7 | both | `server-guidance-callable-tools-autoreload` | medium | server | Name callable tools and the auto-reload default in server guidance |
| 8 | claude | `server-info-update-unknown-not-false` | medium (single-harness) | server | Report updateAvailable as unknown while the update check is pending |

### 4.1 `unknown-workspace-id-error-category`

- **Title:** Give an unknown workspaceId its own error, not the generic NotFound
- **Priority hint:** high. The failure reproduced in both harnesses across 3 sessions, deterministically, with the largest server-side call count (2a: 131 failed calls, 127 of them in claude b0eb94cb).
- **Surface:** server. 2a attributes it server-side in both harnesses. It is still unresolved whether b0eb94cb's Workflow subagents hit an evicted session or a separate server instance (2a), but either way the envelope comes from the server.
- **Summary:** In claude b0eb94cb the orchestrator told its scorers "workspace ALREADY LOADED, `workspaceId = "942a26bc7b3e4d24aa914cff9f377fb4"`" [Q1d]. Their calls returned "The requested item was not found. Ensure the workspace is loaded and the identifier is correct." with `"exceptionType": "KeyNotFoundException"` [Q1a], and codex child 01a06a3d got the same text from a cell that reloaded the workspace and then ran `mcp__roslyn__compile_check` [Q1b]. A wrong metadataName (codex child 01a06e2a [Q1c]) and a stale member symbolHandle (codex child 01a06a23, also `KeyNotFoundException` [Q1e]) return the identical message, so neither the text nor exceptionType tells a dead workspace apart from a bad identifier. Agents retried blind, reloaded, or fell back to grep (2a: 19 of 76 b0eb94cb scorers fell back to grep).
- **Proposed action:**
  - At WorkspaceManager.cs:1367, where the raw message already carries the id and the active-session count, throw a dedicated `WorkspaceNotFoundException : KeyNotFoundException`.
  - Register it in ToolErrorHandler ahead of the `KeyNotFoundException` entry (:119), the same way `WorkspaceEvictedException` is registered (:105-110). Give it its own category and a public message that states the active-session count and the `mcp__roslyn__workspace_list` → `mcp__roslyn__workspace_load` recovery.
  - `BuildSafeNotFoundMessage` (:559-572) then handles only symbol, document and handle misses.
  - A new category on a path that used to return `NotFound` changes the published wire contract, so ship it with a migration note.
- **Evidence:** [2a#multi-tool-workspace-id-notfound](20260913T200750Z_roslyn-mcp-retro-evidence.md#multi-tool-workspace-id-notfound), [2a#find_references-symbolhandle-keynotfound](20260913T200750Z_roslyn-mcp-retro-evidence.md#find_references-symbolhandle-keynotfound), [2a#find_references-metadataname-symbolnotfound](20260913T200750Z_roslyn-mcp-retro-evidence.md#find_references-metadataname-symbolnotfound); [2b#workspace-already-loaded-dead-id](20260913T200750Z_roslyn-mcp-retro-evidence.md#2b) (discoverability); 3#workspace-handle-lost-across-agent-boundary. Sessions: claude:b0eb94cb@dotnet-firewall-analyzer; codex:01a06a0e@dotnet-network-documentation (children 01a06a23, 01a06a3d), codex:01a06a0f@roslyn-backed-mcp, codex:01a06e26@bioremote (child 01a06e2a), codex:01a06417@tradewise.

| Q | agent | session | locator | call_id |
|---|---|---|---|---|
| Q1a | claude | claude:b0eb94cb@dotnet-firewall-analyzer | `CC/C--Code-Repo-DotNet-Firewall-Analyzer/<session-id:b0eb94cb>/subagents/workflows/wf_33f4cc07-fea/agent-a13fe7740ffe7bd66.jsonl#L10` | `toolu_016ae5PM8bj1DMqLwc8GHFxL` |
| Q1b | codex | codex:01a06a0e@dotnet-network-documentation (child 01a06a3d) | `CX/rollout-2026-09-03T21-26-22-01a06a3d-12c6-7033-9405-6e4362279dbd.jsonl#L503` | `call_vQpmPxTIrOEDbg2ZNauTb0W9` |
| Q1c | codex | codex:01a06e26@bioremote (child 01a06e2a) | `CX/rollout-2026-09-04T15-44-33-01a06e2a-7d8a-7501-bc6e-d405dfae649a.jsonl#L162` | `call_TnhUrmhU30X3lXITxUEjzvMI` |
| Q1d | claude | claude:b0eb94cb@dotnet-firewall-analyzer | `CC/C--Code-Repo-DotNet-Firewall-Analyzer/<session-id:b0eb94cb>/subagents/agent-af713a5ee2202c171.jsonl#L1` | prose |
| Q1e | codex | codex:01a06a0e@dotnet-network-documentation (child 01a06a23) | `CX/rollout-2026-09-03T20-58-29-01a06a23-8b33-7aa2-b125-bc65450455ae.jsonl#L124` | `call_hPeclPgXb1yF1BYz63gI2qm1` |

### 4.2 `list-tool-response-byte-budget`

- **Title:** Keep oversized results retrievable in both clients; add a server byte budget
- **Priority hint:** high. This has the widest cross-harness spread in 2a: the Codex output cap hit 78 calls across 35 session tags and the Claude result cap hit 25 calls across 4 sessions, deterministically. Codex agents get partial data.
- **Surface:** codex-harness and claude-harness, matching 2a. 2a attributes both symptoms `harness-specific` (the Codex exec-output token cap and the Claude result wrapper), and the server payloads were well-formed, so this is not a server defect. The server byte budget in the proposed action is an optional enhancement that would help both clients; it does not change the attribution.
- **Summary:** Row limits do not bound bytes. Claude b0eb94cb called `mcp__roslyn__find_references` with `summary:true, limit:200` and got "Error: result (58,997 characters across 1,244 lines) exceeds maximum allowed tokens. Output has been saved to" [Q2a], and claude 9417cc0a's related-test sweep got "Error: result (147,962 characters across 1,937 lines) exceeds maximum allowed tokens." [Q2c]. Codex keeps the head of the output inline instead: `mcp__roslyn__find_references` at `limit:100` returned "Warning: truncated output (original token count: 12808)" (codex 01a06417 [Q2b]), and a cell batching `mcp__roslyn__get_source_text` and `mcp__roslyn__find_references` returned "Warning: truncated output (original token count: 10095)" (codex 01a055af [Q2d]). Claude fails loudly and saves the payload to disk; Codex returns a cut-off list that can look complete.
- **Proposed action:**
  - **Codex harness:** when exec output crosses the token cap, keep the full payload retrievable, as Claude does when it saves to disk ([Q2a]), instead of keeping only the inline head.
  - **Claude harness:** the cap already fails loudly and saves the payload, so no client change is proposed. The remaining cost is one extra read per oversized result.
  - **Server enhancement (optional, helps both clients):** add a serialized-size ceiling to the row-bounded list tools:
    - `mcp__roslyn__find_references`: `limit=100` (SymbolTools.cs:270)
    - `mcp__roslyn__test_related_files`: `maxResults=100` (ValidationTools.cs:468)
    - `mcp__roslyn__get_coupling_metrics`: `limit=100` (CouplingAnalysisTools.cs:24)
    - `mcp__roslyn__find_unused_symbols`: `limit=50` (AdvancedAnalysisTools.cs:24)
    - `mcp__roslyn__find_dead_fields`: `limit=50` (AdvancedAnalysisTools.cs:388)
  - Set the ceiling below the smallest truncated payload observed (10,095 tokens, [Q2d]). Stop adding rows once the JSON would cross it, and return `hasMore` plus the next `offset`. `mcp__roslyn__find_references` already accepts `offset` (SymbolTools.cs:271).
  - Start with `mcp__roslyn__find_references`, the only tool with a quoted truncation in both harnesses ([Q2a], [Q2b]).
- **Evidence:** [2a#multi-tool-codex-output-truncation](20260913T200750Z_roslyn-mcp-retro-evidence.md#multi-tool-codex-output-truncation), [2a#multi-tool-claude-result-size-cap](20260913T200750Z_roslyn-mcp-retro-evidence.md#multi-tool-claude-result-size-cap); [2b#test_related_files-summary-groupBy](20260913T200750Z_roslyn-mcp-retro-evidence.md#2b) (real gap), [2b#compact-tool-index](20260913T200750Z_roslyn-mcp-retro-evidence.md#2b) (discoverability); 3#oversized-result-truncation-parity. Sessions: claude:b0eb94cb@dotnet-firewall-analyzer, claude:9417cc0a@roslyn-backed-mcp, claude:ca03a950@dotnet-network-documentation, claude:9c0caec1@tradewise; codex:01a06417@tradewise, codex:01a055af@roslyn-backed-mcp, codex:01a04da1@roslyn-backed-mcp, plus 32 more codex tags listed in 2a.

| Q | agent | session | locator | call_id |
|---|---|---|---|---|
| Q2a | claude | claude:b0eb94cb@dotnet-firewall-analyzer | `CC/C--Code-Repo-DotNet-Firewall-Analyzer/<session-id:b0eb94cb>/subagents/workflows/wf_33f4cc07-fea/agent-a13fe7740ffe7bd66.jsonl#L44` | `toolu_01Ej2Mu7dpSqmmM8vVS3y8Qf` |
| Q2b | codex | codex:01a06417@tradewise | `CX/rollout-2026-09-02T16-47-45-01a06417-9fb4-7452-b801-7d1b622d8a00.jsonl#L681` | `call_yu5cc76pwXkngwoKJbLgbLtG` |
| Q2c | claude | claude:9417cc0a@roslyn-backed-mcp | `CC/C--Code-Repo-Roslyn-Backed-MCP/<session-id:9417cc0a>/subagents/workflows/wf_fc6e7b01-640/agent-a28e3ac9b58cef25a.jsonl#L310` | `toolu_0173YYSNQ52xTZwyokAFUCFb` |
| Q2d | codex | codex:01a055af@roslyn-backed-mcp | `CX/rollout-2026-08-30T21-39-06-01a055af-49d8-78b1-b00d-db77ce15778c.jsonl#L168` | `call_RDJMeezRyxB0QCNi3lnHXA5d` |

### 4.3 `compile-check-restore-required-gate`

- **Title:** Gate mcp__roslyn__compile_check on the load's restore/build-required flags
- **Agents:** claude. The phantom-error failure is quoted in claude only, which makes this single-harness. Codex is adjacent but has no phantom-error quote: it shows the flag still set after `autoRestore` [Q3e], and §3's scan finds codex in the same unrestored state in 32 sessions.
- **Priority hint:** high, single-harness (claude only). It is deterministic across 5 claude worktree sessions, and 2a records two executors that dropped Roslyn validation for the rest of their initiatives.
- **Surface:** server. 2a attributes it server-side: the server compiles a workspace that its own load reply flagged as not ready.
- **Summary:** Loading a fresh worktree reports `"restoreRequired": true,` (claude ca7969ce [Q3a]; claude 5051da13 [Q3b]) with a hint that sends agents to the shell ("Run `dotnet build` on the analyzer project, then `workspace_reload`.", claude 5051da13 [Q3b]). Yet `mcp__roslyn__compile_check` still runs, and in that same 5051da13 subagent it returned `"errorCount": 24654,` [Q3c]. In claude 9417cc0a the errors read "could not be found (are you missing a using directive or an assembly reference?)" next to `"restoreHint": null` [Q3d]; that follows from the tool's only restore signal, a heuristic that counts CS0234 errors. After `mcp__roslyn__workspace_reload{autoRestore:true}`, codex 01a06c9a still got "Package-restore inputs changed since the last restore. Run `dotnet restore` on the solution or project, then `workspace_reload`." [Q3e].
- **Proposed action:**
  - Have `mcp__roslyn__compile_check` read the session's `RestoreRequired` and `BuildRequired` flags. No `CompileCheck*.cs` file references either flag today. The only restore signal is the `cs0234Count >= 10` heuristic at CompileCheckService.cs:262-266, which ignores CS0246-shaped floods like [Q3d].
  - When either flag is set, return a structured not-ready result with no diagnostic list. It should name `mcp__roslyn__workspace_reload{autoRestore:true}` for the restore and `mcp__roslyn__build_project` for the analyzer project.
  - Change the hint at WorkspaceStatusSummaryDto.cs:161 to name `mcp__roslyn__build_project` instead of the CLI; 2b rates this a discoverability gap.
  - Separately, find out why `autoRestore` left `restoreRequired` set in [Q3e]; 2a leaves that attribution open.
- **Evidence:** [2a#compile_check-phantom-errors-unrestored-workspace](20260913T200750Z_roslyn-mcp-retro-evidence.md#compile_check-phantom-errors-unrestored-workspace), [2a#workspace_load-not-ready-shell-restore-hint](20260913T200750Z_roslyn-mcp-retro-evidence.md#workspace_load-not-ready-shell-restore-hint), [2a#workspace_load-restorerequired-persists-after-reload](20260913T200750Z_roslyn-mcp-retro-evidence.md#workspace_load-restorerequired-persists-after-reload); [2b#worktree-isReady-build_project](20260913T200750Z_roslyn-mcp-retro-evidence.md#2b) (discoverability); 3#unrestored-worktree-phantom-diagnostics. Sessions: claude:9417cc0a@roslyn-backed-mcp, claude:1bec7d73@dotnet-network-documentation, claude:ca7969ce@dotnet-network-documentation, claude:5051da13@roslyn-backed-mcp, claude:a78cb38f@roslyn-backed-mcp; codex:01a06c9a@bioremote (adjacent only).

| Q | agent | session | locator | call_id |
|---|---|---|---|---|
| Q3a | claude | claude:ca7969ce@dotnet-network-documentation | `CC/C--Code-Repo-DotNet-Network-Documentation/<session-id:ca7969ce>/subagents/agent-a8c903a0cfd2df6e7.jsonl#L88` | `toolu_01FxjRAURtrDiecsVGxyRMqJ` |
| Q3b | claude | claude:5051da13@roslyn-backed-mcp | `CC/C--Code-Repo-Roslyn-Backed-MCP/<session-id:5051da13>/subagents/workflows/wf_86b7fef7-5d3/agent-a818ce3ba541211c8.jsonl#L88` | `toolu_01THKRgXHaeSPoLiyc5pfUxE` |
| Q3c | claude | claude:5051da13@roslyn-backed-mcp | `CC/C--Code-Repo-Roslyn-Backed-MCP/<session-id:5051da13>/subagents/workflows/wf_86b7fef7-5d3/agent-a818ce3ba541211c8.jsonl#L90` | `toolu_01F4wk6ev8PuHdXvW9GfP5W9` |
| Q3d | claude | claude:9417cc0a@roslyn-backed-mcp | `CC/C--Code-Repo-Roslyn-Backed-MCP/<session-id:9417cc0a>.jsonl#L1274` | `toolu_01RSrCRa2gTA6jAUktazExTA` |
| Q3e | codex | codex:01a06c9a@bioremote | `CX/rollout-2026-09-04T08-27-44-01a06c9a-8f51-76c0-850d-4cb0a646f505.jsonl#L497` | `call_mYKZAjXn2kJMMkOoHwLJruDK` |

### 4.4 `codex-exec-cell-mcp-await-cutoff`

- **Title:** Keep Codex exec cells yielding while only MCP calls are outstanding
- **Priority hint:** high on volume, but single-harness (codex only). It is deterministic across 54 session tags with 174 empty cells (2a), and each cutoff costs at least one `wait` round trip.
- **Surface:** codex-harness. 2a attributes it harness-specific: the text is Codex's exec wall-clock message, with no server envelope. This is not a server defect.
- **Summary:** A Codex exec cell still waiting on `mcp__roslyn__test_run` at about 31 s returns `Script running with cell ID 63\nWall time 31.0 seconds\nOutput:` (codex 01a043bb [Q4a]) or `Script running with cell ID 47\nWall time 31.1 seconds` (codex 01a06e27 [Q4b]), and the model has to poll for a result the server is still producing. Claude has no per-cell clock. The same tool runs until 120 s, when Claude reports it "is still running after 120s. It was moved to the background as task k21d3sus7" (claude a3c84938 [Q4c]); the agent then wrote "The full-suite run hit the server's 120s cap (expected for this large suite — CI runs it sharded)." [Q4d]. Server phase budgets can also expire under the cutoff: "validation phase 'project_diagnostics' exceeded the internal timeout of 25 second(s); retryable=true" (codex 01a0498c [Q4e]).
- **Proposed action:**
  - In the Codex exec harness: when a cell's only pending awaits are MCP tool calls, keep the cell yielding until they finish, bounded by the MCP call's own timeout, instead of returning `Script running` at 31 s.
  - On the server side, the complement is 2b's proposed `mcp__roslyn__operation_start`/`mcp__roslyn__operation_status` handle for `mcp__roslyn__test_run`, `mcp__roslyn__project_diagnostics`, `mcp__roslyn__validate_*` and `mcp__roslyn__workspace_reload` (real gap, recurring, cross-harness). It would let either client reattach to a running call.
  - The live row `test-run-full-suite-timeout-envelope` does not provide reattachment.
- **Evidence:** [2a#multi-tool-codex-exec-31s-cutoff](20260913T200750Z_roslyn-mcp-retro-evidence.md#multi-tool-codex-exec-31s-cutoff), [2a#test_run-claude-120s-background-move](20260913T200750Z_roslyn-mcp-retro-evidence.md#test_run-claude-120s-background-move) (parity), [2a#validate_recent_git_changes-internal-25s-timeout](20260913T200750Z_roslyn-mcp-retro-evidence.md#validate_recent_git_changes-internal-25s-timeout); [2b#operation_start-operation_status](20260913T200750Z_roslyn-mcp-retro-evidence.md#2b) (real, recurring, cross-harness); 3#codex-exec-31s-cutoff-forces-poll. Sessions: codex:01a043bb@tradewise, codex:01a06e27@roslyn-backed-mcp, codex:01a0498c@tradewise, codex:01a06a0f@roslyn-backed-mcp, codex:01a048f7@tradewise, plus 49 more codex tags listed in 2a; claude:a3c84938@roslyn-backed-mcp (parity only).

| Q | agent | session | locator | call_id |
|---|---|---|---|---|
| Q4a | codex | codex:01a043bb@tradewise | `CX/rollout-2026-08-27T09-59-42-01a043bb-e556-74b3-9a43-728fb0843430.jsonl#L517` | `call_cpXsidbJdYhPkYD3GPtFrc0x` |
| Q4b | codex | codex:01a06e27@roslyn-backed-mcp | `CX/rollout-2026-09-04T15-41-42-01a06e27-df72-7b61-b670-eefdf5e498d9.jsonl#L398` | `call_uV8WgLVUPZPJQVBOrVpTNxh7` |
| Q4c | claude | claude:a3c84938@roslyn-backed-mcp | `CC/C--Code-Repo-Roslyn-Backed-MCP/<session-id:a3c84938>.jsonl#L748` | `toolu_01Szhbpt1VjWXzkaKPk92YjD` |
| Q4d | claude | claude:a3c84938@roslyn-backed-mcp | `CC/C--Code-Repo-Roslyn-Backed-MCP/<session-id:a3c84938>.jsonl#L758` | prose |
| Q4e | codex | codex:01a0498c@tradewise | `CX/rollout-2026-08-28T13-06-10-01a0498c-f978-7023-bf4e-71b5133a0ea0.jsonl#L365` | `call_4nkxuO4gNFyl0i8cg2o5GShF` |

### 4.5 `preview-refusal-public-reasons`

- **Title:** Replace generic InvalidOperation/InvalidArgument text with reviewed reasons
- **Priority hint:** medium. Preview refusals span 6 tools in 7 codex sessions (§3 scan: 12 envelopes). Generic argument text is deterministic in 8 codex sessions and 1 claude session (2a), so both harnesses hit it. Every refusal ended in hand edits, but no single failure mode appears in more than 4 sessions.
- **Surface:** server. 2a attributes every contributing row server-side, and the text comes from ToolErrorHandler.
- **Summary:** Previews refuse with "The operation is not valid in the current state. Check the tool contract and retry." (codex 01a054a4, `mcp__roslyn__move_type_to_file_preview` [Q5a]), even when the server knows the cause: the `mcp__roslyn__extract_type_preview` envelope in codex child 01a06ec1 carries `ExtractTypeBlockingDependencyException` behind that same sentence [Q5b]. Argument errors are just as vague:
  - "Parameter 'edits' is invalid. Check that all required parameters are provided and values match the expected types." (codex 01a04fb3 [Q5c])
  - "Parameter 'arguments' is invalid." for an unknown `solutionPath` key (codex child 01a06a49 [Q5d])
  - `Parameter '<unknown>' is invalid` for a loose `.cs` path, and "Parameter 'path' is invalid." for a `.csproj` outside the sanctioned roots (claude 9408fc2e [Q5e], [Q5f])

  With nothing to correct, agents dropped the tool: "Its extract-method preview could not represent the stateful region safely (`InvalidOperation`), so I’m applying the explicit fallback" (codex 01a05db7 [Q5g]).
- **Proposed action:**
  - Keep the redaction-safe fallbacks (ToolErrorHandler.cs:173-176 and :645), but stop sending known refusals through them. Throw `PublicInvalidOperationException` or `PublicArgumentException` with reviewed reasons that don't echo caller input; both already bypass the fallback (ToolErrorHandler.cs:159-161 and :579-582).
  - Start with three sites:
    1. TypeMoveService, which throws 6 plain `InvalidOperationException`s (e.g. "target file exists", "type not found"). `mcp__roslyn__move_type_to_file_preview` produced 6 of the 12 envelopes.
    2. EditService.cs:579-584, the only `nameof(edits)` throw in src. It builds a message with both edit indices and their ranges, which the generic fallback then discards. Keep the indices and ranges; drop only the file path.
    3. StructuredCallToolFilter, which already inspects raw arguments before the SDK binder (:128-130). Name the unknown key and the missing required parameter instead of `'arguments'`.
  - Today `PublicInvalidOperationException` is thrown in only 4 files (11 sites), none of them TypeMoveService, TypeExtractionService or ExtractMethodService.
- **Evidence:** [2a#move_type_to_file_preview-generic-invalidoperation](20260913T200750Z_roslyn-mcp-retro-evidence.md#move_type_to_file_preview-generic-invalidoperation), [2a#extract_type_preview-blocking-dependency-generic-message](20260913T200750Z_roslyn-mcp-retro-evidence.md#extract_type_preview-blocking-dependency-generic-message), [2a#extract_method_preview-invalidoperation-stateful-region](20260913T200750Z_roslyn-mcp-retro-evidence.md#extract_method_preview-invalidoperation-stateful-region), [2a#change_type_namespace_preview-generic-invalidoperation](20260913T200750Z_roslyn-mcp-retro-evidence.md#change_type_namespace_preview-generic-invalidoperation), [2a#symbol_refactor_preview-restructure-invalidoperation](20260913T200750Z_roslyn-mcp-retro-evidence.md#symbol_refactor_preview-restructure-invalidoperation), [2a#preview_multi_file_edit-invalidoperation](20260913T200750Z_roslyn-mcp-retro-evidence.md#preview_multi_file_edit-invalidoperation), [2a#preview_multi_file_edit-invalidargument-edits](20260913T200750Z_roslyn-mcp-retro-evidence.md#preview_multi_file_edit-invalidargument-edits), [2a#multi-tool-unknown-parameter-name-invalidargument](20260913T200750Z_roslyn-mcp-retro-evidence.md#multi-tool-unknown-parameter-name-invalidargument), [2a#workspace_load-invalidargument-hides-path-reason](20260913T200750Z_roslyn-mcp-retro-evidence.md#workspace_load-invalidargument-hides-path-reason); [2b#preview_patch_edit](20260913T200750Z_roslyn-mcp-retro-evidence.md#2b) (real gap); 3#opaque-preview-refusal-forces-apply-patch. Sessions: codex:01a054a4@dotnet-firewall-analyzer, codex:01a055af@dotnet-firewall-analyzer, codex:01a06e27@dotnet-network-documentation (child 01a06ec1), codex:01a05db7@dotnet-network-documentation, codex:01a049e6@dotnet-firewall-analyzer, codex:01a04e18@dotnet-firewall-analyzer, codex:01a04e3b@dotnet-firewall-analyzer, codex:01a08433@tradewise, codex:01a04fb3@dotnet-firewall-analyzer, codex:01a05439@dotnet-firewall-analyzer, codex:01a03eb6@dotnet-firewall-analyzer, codex:01a08434@it-chat-bot, codex:01a06a0f@roslyn-backed-mcp (child 01a06a49), codex:01a048f7@tradewise, codex:01a06aac@tradewise, codex:01a053ce@tradewise; claude:9408fc2e@claude-global-config.

| Q | agent | session | locator | call_id |
|---|---|---|---|---|
| Q5a | codex | codex:01a054a4@dotnet-firewall-analyzer | `CX/rollout-2026-08-30T16-47-45-01a054a4-8e8b-77b1-ae52-986453e7ad5a.jsonl#L277` | `call_3kncKsadhVxvDrCp8upKVwTX` |
| Q5b | codex | codex:01a06e27@dotnet-network-documentation (child 01a06ec1) | `CX/rollout-2026-09-04T18-29-13-01a06ec1-3f9b-7e42-ad5b-ab49ec89cbde.jsonl#L143` | `call_awYAvPuNbjTLkVpW5LGPxh6A` |
| Q5c | codex | codex:01a04fb3@dotnet-firewall-analyzer | `CX/rollout-2026-08-29T17-46-05-01a04fb3-9af1-7f20-9c0f-52ef9eae486c.jsonl#L273` | `call_3LlRYjfj1bDIAQaqP1Cm6jBB` |
| Q5d | codex | codex:01a06a0f@roslyn-backed-mcp (child 01a06a49) | `CX/rollout-2026-09-03T21-40-28-01a06a49-fc1e-7c31-8e94-cdec04c97ce8.jsonl#L258` | `call_5wH5DeHhaVcvSex7eF65Qjf9` |
| Q5e | claude | claude:9408fc2e@claude-global-config | `CC/<user-slug>--claude/<session-id:9408fc2e>/subagents/agent-ac9134b5bf9a1e457.jsonl#L40` | `toolu_01KbW7ZdGT53ECw4BT9NPuX3` |
| Q5f | claude | claude:9408fc2e@claude-global-config | `CC/<user-slug>--claude/<session-id:9408fc2e>/subagents/agent-ac9134b5bf9a1e457.jsonl#L49` | `toolu_014R2UMzd6JFDvRZYeaubqSq` |
| Q5g | codex | codex:01a05db7@dotnet-network-documentation | `CX/rollout-2026-09-01T11-05-23-01a05db7-d1c4-7b02-a1b0-2f87e1489620.jsonl#L1349` | prose |

### 4.6 `diagnostics-scope-and-filter-honesty`

- **Title:** Compile only owning projects; add a severity-filtered diagnostics total
- **Priority hint:** medium. It covers two of the four modes that 2a reproduced in both harnesses: file-scope widening (5 sessions) and severity totals (3 sessions), both deterministic. The cost is wall time and misread results, not failed calls.
- **Surface:** server. 2a attributes both server-side: one is server scope resolution, the other the server envelope.
- **Summary:** An `mcp__roslyn__compile_check` over one prod file and one test file reported "compile_check file filter fallback: supplied file scope resolved to multiple projects; compiled the full project scope and filtered returned diagnostics by file path." with `"requestedScope": "files"` and `"actualScope": "solution"` (claude 1bec7d73 [Q6a]); codex child 01a06d54 hit the same fallback [Q6b]. `mcp__roslyn__project_diagnostics` with `severity:"Warning"` returned `"totalInfo": 2932,` beside `"distinctDiagnosticIds": 0,` and `"diagnosticGroups": []` (claude 9c0caec1 [Q6c]), and in codex 01a05439 it returned `"totalDiagnostics": 29,` beside `"returnedDiagnostics": 0,` [Q6d]. At HEAD, the widening is reported in the structured `actualScope` field, and the `total*` fields ignore the severity filter by design (DiagnosticsResultDto.cs:11), but neither the tool description (AnalysisTools.cs:22) nor the `severity` parameter description (:31) says so. By contrast, `mcp__roslyn__compile_check`'s `totalDiagnostics` field counts only filter matches (CompileCheckDto.cs:11).
- **Proposed action:**
  - (a) When a file scope resolves to more than one project, compile only those projects. CompileCheckService.cs:330-352 already computes `owningProjects` but returns the full `filteredProjects` list, and the comment at :349-350 wrongly calls that widening correct. Report the narrower scope through the existing `actualScope` field; its vocabulary is tracked by the live row `compile-check-scope-vocab-and-untested-branches`.
  - (b) Add a new field to `mcp__roslyn__project_diagnostics`, next to the unfiltered `total*` fields (AnalysisTools.cs:93, :108), that counts only diagnostics matching `severity`/`diagnosticId`. Also say in the `severity` description (:31) that the `total*` fields ignore the filter.
- **Evidence:** [2a#compile_check-file-scope-widened-to-solution](20260913T200750Z_roslyn-mcp-retro-evidence.md#compile_check-file-scope-widened-to-solution), [2a#project_diagnostics-severity-filter-skips-totals](20260913T200750Z_roslyn-mcp-retro-evidence.md#project_diagnostics-severity-filter-skips-totals); 2b: none; 3: none (not a §3 pattern). Sessions: claude:9417cc0a@roslyn-backed-mcp, claude:1bec7d73@dotnet-network-documentation, claude:ca7969ce@dotnet-network-documentation, claude:a3c84938@roslyn-backed-mcp, claude:9c0caec1@tradewise; codex:01a06c9a@bioremote (child 01a06d54), codex:01a03fc6@dotnet-network-documentation, codex:01a05439@dotnet-firewall-analyzer.

| Q | agent | session | locator | call_id |
|---|---|---|---|---|
| Q6a | claude | claude:1bec7d73@dotnet-network-documentation | `CC/C--Code-Repo-DotNet-Network-Documentation/<session-id:1bec7d73>/subagents/workflows/wf_c8facf4c-9da/agent-a42e4a0a97fd333a0.jsonl#L81` | `toolu_01HfxjeEUstwS8RmTS3XLERw` |
| Q6b | codex | codex:01a06c9a@bioremote (child 01a06d54) | `CX/rollout-2026-09-04T11-50-33-01a06d54-414e-7422-adfb-31397cde393e.jsonl#L245` | `call_PUJ6cVE6g7PugAWyipfPj46C` |
| Q6c | claude | claude:9c0caec1@tradewise | `CC/C--Code-Repo-TradeWise/<session-id:9c0caec1>/subagents/agent-abbbbf5f911534c43.jsonl#L21` | `toolu_01Ryi6PBqM5geG772EYvWRHJ` |
| Q6d | codex | codex:01a05439@dotnet-firewall-analyzer | `CX/rollout-2026-08-30T14-50-37-01a05439-5059-7c92-8339-ca9372cc41d9.jsonl#L909` | `call_m2AO01KXjYBhdRqK9rNXI8RY` |

### 4.7 `server-guidance-callable-tools-autoreload`

- **Title:** Name callable tools and the auto-reload default in server guidance
- **Priority hint:** medium. §3's scan finds both habits in both harnesses:

  | agent | habit | sessions (§3 scan) |
  |---|---|---|
  | codex | explicit reloads | 117 |
  | claude | explicit reloads | 4 |
  | codex | tool-discovery lookups | 196 |
  | claude | tool-discovery lookups | 23 |

  However, the router dead end is quoted only in codex (2a: 5 sessions, deterministic), and all the reload quotes are codex.
- **Surface:** server. This is guidance text plus the router payload the server ships (2a attributes `mcp__roslyn__recommend_workflow` server-side). No behavior change is involved.
- **Summary:** `mcp__roslyn__recommend_workflow`'s no-match branch told codex 01a05ef7 "The task does not match a high-confidence first-hop rule; ask for a category-specific capability view before selecting tools." and returned `\\\"primaryTools\\\": [\\r\\n    \\\"discover_capabilities\\\"\\r\\n  ]` [Q7a], but `discover_capabilities` is registered as a prompt (RoslynPrompts.AnalysisWorkflows.cs:90), not a tool; codex 01a06417 got the same fallback [Q7b]. C# token searches went to text tools, `grep -rn "ValidationFilter<" --include=*.cs src | wc -l` (claude b0eb94cb [Q7c]) and `rg -n -F "UnexpectedExceptionReporting.Report" src tests` (codex 01a05952 [Q7d]), even though `mcp__roslyn__semantic_grep` covers this. The bootstrap's navigation line lists categories, not that tool, and 2b found no session that looked it up. Codex also reloads before its checks, as in `const reload=await tools.mcp__roslyn__workspace_reload({workspaceId:ws,autoRestore:false,verbose:false});` (codex 01a053cf [Q7e]), and each reload holds the gate (`"heldMs": 10345`, codex 01a048f7 [Q7f]), even though the server already reloads stale workspaces on its own and stamps `"staleAction": "auto-reloaded",` (codex 01a05d28 [Q7g]).
- **Proposed action:**
  1. In WorkflowRecommendationTools.cs:105-110, replace `discover_capabilities` with callable tools per category, e.g. `mcp__roslyn__symbol_search`, `mcp__roslyn__find_references`, `mcp__roslyn__semantic_grep`, `mcp__roslyn__get_source_text`, `mcp__roslyn__compile_check`. The payload itself uses bare names.
  2. In ServerInstructions.cs, name `mcp__roslyn__semantic_grep` on the navigation line of the experimental-profile `Text` (:15). It is experimental-tier, so leave `StableOnlyText` unchanged.
  3. In the same `Text`, add one sentence: workspace-scoped calls auto-reload a stale workspace that the file watcher has flagged (default `OnStale = StalenessPolicy.AutoReload`, ExecutionGateOptions.cs:59) and report it in `_meta.staleAction`. An explicit `mcp__roslyn__workspace_reload` is then needed only when a response shows `staleAction: "warn"` or `restoreRequired: true`, not before every check. `Text` is about 1,150 of the 2,048-character `ClientCharacterLimit`.
  4. Put the same default in the `mcp__roslyn__workspace_reload` description (WorkspaceTools.cs:103), which today presents reloading as the way to pick up file changes.
- **Evidence:** [2a#recommend_workflow-generic-discover-capabilities-fallback](20260913T200750Z_roslyn-mcp-retro-evidence.md#recommend_workflow-generic-discover-capabilities-fallback), [2a#workspace_reload-gate-hold-latency](20260913T200750Z_roslyn-mcp-retro-evidence.md#workspace_reload-gate-hold-latency), [2a#apply_composite_preview-token-stale-after-branch-switch](20260913T200750Z_roslyn-mcp-retro-evidence.md#apply_composite_preview-token-stale-after-branch-switch); [2b#token-search-semantic_grep](20260913T200750Z_roslyn-mcp-retro-evidence.md#2b) (discoverability, recurring, cross-harness), [2b#compile_check-autoReload](20260913T200750Z_roslyn-mcp-retro-evidence.md#2b) (real gap), [2b#compact-tool-index](20260913T200750Z_roslyn-mcp-retro-evidence.md#2b) (discoverability); 3#per-agent-tool-discovery-tax, 3#defensive-reload-after-out-of-band-edit. Sessions: codex:01a05ef7@dotnet-firewall-analyzer, codex:01a06417@tradewise, codex:01a05d28@tradewise, codex:01a06396@it-chat-bot, codex:01a03ecb@dotnet-network-documentation, codex:01a05952@roslyn-backed-mcp, codex:01a053cf@dotnet-firewall-analyzer, codex:01a048f7@tradewise, codex:01a03fee@dotnet-firewall-analyzer; claude:b0eb94cb@dotnet-firewall-analyzer.

| Q | agent | session | locator | call_id |
|---|---|---|---|---|
| Q7a | codex | codex:01a05ef7@dotnet-firewall-analyzer | `CX/rollout-2026-09-01T16-54-36-01a05ef7-8971-7f22-a7d7-408202623b8e.jsonl#L67` | `call_xFkjpWNWXYW5lgHWUXwYV3kk` |
| Q7b | codex | codex:01a06417@tradewise | `CX/rollout-2026-09-02T16-47-45-01a06417-9fb4-7452-b801-7d1b622d8a00.jsonl#L2401` | `call_gdUcZP7AdXgnHuH9EuNhfXSg` |
| Q7c | claude | claude:b0eb94cb@dotnet-firewall-analyzer | `CC/C--Code-Repo-DotNet-Firewall-Analyzer/<session-id:b0eb94cb>/subagents/workflows/wf_d0bb8729-f3a/agent-a1ad84295f911f887.jsonl#L52` | `toolu_01VChRgZMW36ZHVAyrnJBAB6` |
| Q7d | codex | codex:01a05952@roslyn-backed-mcp | `CX/rollout-2026-08-31T14-35-48-01a05952-1bf5-7cc2-b5cc-958992c5eaef.jsonl#L159` | `exec-844eb5dd-508e-4685-8143-4353687821c0` |
| Q7e | codex | codex:01a053cf@dotnet-firewall-analyzer | `CX/rollout-2026-08-30T12-54-35-01a053cf-1559-7790-a369-5e252a8faf5c.jsonl#L393` | `call_afB3XiceJgX0xymDy0S4ZprE` |
| Q7f | codex | codex:01a048f7@tradewise | `CX/rollout-2026-08-28T10-23-09-01a048f7-b7a5-77c1-af06-4f5c8a249500.jsonl#L140` | `call_oFPhOIWHzTiDt8KakP3BLc2W` |
| Q7g | codex | codex:01a05d28@tradewise | `CX/rollout-2026-09-01T08-29-13-01a05d28-da2b-7d12-a5c9-2915d2ad8b03.jsonl#L909` | `call_hrWYv1xSDxGfskNuRxJah6rN` |

### 4.8 `server-info-update-unknown-not-false`

- **Title:** Report updateAvailable as unknown while the update check is pending
- **Priority hint:** medium. It is deterministic in 5 claude release and version-check sessions (all 10 probes, 2a). By quote it is single-harness: §3's scan shows codex receiving the same `pending` block in 83 sessions, with no quoted impact. The cost lands in release cuts, where 2a records one session treating the value as authoritative.
- **Surface:** server. 2a attributes the pending-update row server-side: the update block is server JSON, identical for every client. The adjacent stale-running-version symptom is not part of this finding; 2a attributes it `unknown` and routes it to docs/process, so it is listed below the cut.
- **Summary:** `mcp__roslyn__server_info` probes returned `"update":{"current":"4.1.1","latest":null,"updateAvailable":false,"command":null,"checkStatus":"pending","lastCheckedAt":null}` (claude 532d14a3 [Q8a]), and the same block at 4.1.0 (claude cb593a23 [Q8b]) and 4.0.0 (claude 3c572d4b [Q8c]). In each case `false` meant "not checked yet", not "up to date". Release agents then queried the feed by hand, `curl -s "https://api.nuget.org/v3/registration5-gz-semver2/darylmcd.roslynmcp/index.json" --compressed` (claude 532d14a3 [Q8d]), and one live-version check got "Version 4.1.1 of package darylmcd.roslynmcp is not found in NuGet feeds https://api.nuget.org/v3/index.json." (claude b4a3a083 [Q8e]).
- **Proposed action:**
  - At ServerTools.cs:281-299, emit `updateAvailable: null` unless the check status is succeeded.
  - Today `updateAvailable = latestVersion is not null && …` turns pending into `false`. The first probe of every process is pending because `GetLatestVersion` starts the fetch only on first access (NuGetVersionChecker.cs:195-199).
  - `ServerUpdateInfoDto.UpdateAvailable` is a non-nullable `bool` (ServerToolDtos.cs:136), so this changes the published wire shape and needs a migration note.
  - Forcing a check is the follow-on 2b gap, the proposed `mcp__roslyn__server_update_check{force}`. The live row `nuget-version-checker-fetch-decomposition` is a quality refactor and covers neither.
- **Evidence:** [2a#server_info-update-check-pending-reports-no-update](20260913T200750Z_roslyn-mcp-retro-evidence.md#server_info-update-check-pending-reports-no-update); [2b#server_update_check](20260913T200750Z_roslyn-mcp-retro-evidence.md#2b) (real gap), [2b#server_install_status](20260913T200750Z_roslyn-mcp-retro-evidence.md#2b) (real gap, recurring); 3#install-layer-version-drift. Sessions: claude:3c572d4b@roslyn-backed-mcp, claude:532d14a3@roslyn-backed-mcp, claude:cb593a23@roslyn-backed-mcp, claude:b4a3a083@roslyn-backed-mcp, claude:ee6273ee@roslyn-backed-mcp.

| Q | agent | session | locator | call_id |
|---|---|---|---|---|
| Q8a | claude | claude:532d14a3@roslyn-backed-mcp | `CC/C--Code-Repo-Roslyn-Backed-MCP/<session-id:532d14a3>.jsonl#L763` | `toolu_014WuqxnNgvYqMWxF7UubMXy` |
| Q8b | claude | claude:cb593a23@roslyn-backed-mcp | `CC/C--Code-Repo-Roslyn-Backed-MCP/<session-id:cb593a23>.jsonl#L45` | `toolu_018HG5Lvf5ZLypqM4CfHw7qJ` |
| Q8c | claude | claude:3c572d4b@roslyn-backed-mcp | `CC/C--Code-Repo-Roslyn-Backed-MCP/<session-id:3c572d4b>.jsonl#L45` | `toolu_01T786Cai2JUfq5s97eNPQdd` |
| Q8d | claude | claude:532d14a3@roslyn-backed-mcp | `CC/C--Code-Repo-Roslyn-Backed-MCP/<session-id:532d14a3>.jsonl#L923` | `toolu_013SfDEK77DL7fpEooum2grq` |
| Q8e | claude | claude:b4a3a083@roslyn-backed-mcp | `CC/C--Code-Repo-Roslyn-Backed-MCP/<session-id:b4a3a083>.jsonl#L320` | `toolu_017FQrpEssCaVwEZxa3qhpWD` |

### Below the cut (pinned in 2a, not ranked)

| agent | candidate | pointer | why not ranked |
|---|---|---|---|
| codex | `mcp__roslyn__validate_recent_git_changes` validates the full workspace after a 10 s git-status timeout | [2a#validate_recent_git_changes-git-status-timeout-full-workspace](20260913T200750Z_roslyn-mcp-retro-evidence.md#validate_recent_git_changes-git-status-timeout-full-workspace) (6 sessions) | single-harness; `mcp__roslyn__validate_workspace{changedFilePaths}` already skips git (2b discoverability) |
| claude | `mcp__roslyn__test_run` gives no partial results at its 120 s timeout and has no MSBuild property passthrough | [2a#test_run-server-timeout-120s](20260913T200750Z_roslyn-mcp-retro-evidence.md#test_run-server-timeout-120s) (3), [2a#test_run-no-msbuild-property-passthrough](20260913T200750Z_roslyn-mcp-retro-evidence.md#test_run-no-msbuild-property-passthrough) (2) | single-harness; adjacent live row `test-run-full-suite-timeout-envelope` |
| claude | `mcp__roslyn__find_unused_symbols` and `mcp__roslyn__find_dead_fields` report live symbols as dead | [2a#find_unused_symbols-false-positive-live-symbols](20260913T200750Z_roslyn-mcp-retro-evidence.md#find_unused_symbols-false-positive-live-symbols) (2), [2a#find_dead_fields-false-positive-never-read](20260913T200750Z_roslyn-mcp-retro-evidence.md#find_dead_fields-false-positive-never-read) (1) | single-harness, 2 sessions or fewer |
| claude | The running stdio server keeps its launch version until the host restarts, so the release-cut Step 6 probe cannot pass in-session | [2a#server_info-version-stale-until-host-restart](20260913T200750Z_roslyn-mcp-retro-evidence.md#server_info-version-stale-until-host-restart) (1 session) | split out of 4.8: 2a attributes it `unknown` with an N4 override routing the fix to the release-cut Step 6 probe (docs/process), not a server defect; single-harness, 1 session |
| both | `mcp__roslyn__workspace_load` FileNotFound on a guessed `.sln`/`.slnx` doesn't mention the sibling file | [2a#workspace_load-filenotfound-sln-slnx](20260913T200750Z_roslyn-mcp-retro-evidence.md#workspace_load-filenotfound-sln-slnx) (2) | costs one round trip per miss |

## 5. Meta-note

**Counting basis.** All call counts in this section come from 2a: calls in the 187 included sessions, grouped by session tag, after the window correction. Figures marked §3 are §3's own counts. They appear only where 2a gives no number. Rankings below compare 2a figures only. §0 and §3 report the same client-limit problems in other units, and their numbers do not match 2a:

| phenomenon | §0 | 2a (used here) | §3 |
|---|---|---|---|
| Codex 31 s cutoff | 257 Roslyn-bearing cells | 174 calls, 54 session tags | 155 cells, 76 sessions |
| Codex output truncation | 450 | 78 calls, 35 session tags | 243 cells, 100 sessions |
| Claude result cap | 24 | 25 calls | 36, in the same 4 sessions |
| Stale-workspace NotFound in b0eb94cb | — | 127 | 130 |

- For the Codex rows, the different units (cells vs calls, session tags vs sessions) may explain the gaps. This report does not show that they do.
- For the Claude result cap, units cannot explain the gap: the same 4 sessions give both 25 and 36. The count is wrong somewhere and still needs to be fixed. Nothing in this section depends on which figure is right.

**Dropped sessions per source** (`stats.dropped_by_source`, same figures as §0): claude 363, codex 131, both after the window correction. Separately, 2 in-window Codex sessions were never extracted (01a03e20@dotnet-firewall-analyzer, 01a03e21@dotnet-network-documentation; §0). They count as neither dropped nor included.

**Phase mix per harness**

| agent | refactoring | release-operational | planning-docs | mixed | sessions |
|---|---|---|---|---|---|
| claude | 0 | 4 | 1 | 12 | 17 |
| codex | 69 | 10 | 11 | 80 | 170 |
| both | 69 | 14 | 12 | 92 | 187 |

- **Sample balance.**
  - Claude is 9% of included sessions after the correction (17 of 187; 15% before). That is under the 20% line, so this report mostly describes Codex.
  - Most Claude evidence comes from one session. b0eb94cb holds 478 of 672 Claude calls (71%) and 127 of the 131 stale-workspace NotFound failures (2a).
  - 22 of 30 Claude-only 2a modes rest on a single session, against 17 of 30 Codex-only modes. Read Claude-only rows as proof that a failure mode exists, not as a measure of how often it happens.
- **Where friction concentrates.** The two harnesses differ.
  - **Codex:** mostly the ergonomics of its exec bridge. That means the 31 s cutoff (174 calls across 54 session tags, 2a), the output cap (78 calls across 35 session tags, 2a) and repeated catalog lookups. Second is the reliability of preview/apply refactorings: 9 modes, 7 of them refusals that give no reason.
  - **Claude:** mostly whether workspaces are ready and their ids stay valid. That means phantom compile errors on unrestored worktrees in 5 sessions, and stale workspace ids across Workflow subagents. Analyzer false positives and version reporting in release sessions add to it.
  - **Coverage:** 2b lists 29 real gaps, but only 4 recur and 3 appear in both harnesses.
  - **Docs and guidance:** the recommend_workflow fallback and the undocumented auto-reload default affect both harnesses.
- **Server-side vs harness-specific.**
  - By failure mode: 51 server-side, 8 harness-specific, 5 unknown.
  - By affected calls (2a), client limits lead. The Codex cutoff has 174 calls and Codex truncation 78, plus 25 Claude result-cap diversions. The largest server mode has 131 calls.
  - Server fixes should start with the 4 modes seen in both harnesses and with response size. A byte budget would also reduce truncation in both clients. The Codex exec cutoff needs a fix in the Codex harness; it is not a server defect.
- **Repo skew.**
  - **Specific to scale or one repo:**
    - TradeWise's 13-project solution causes the validation timeouts and has the most cutoff session tags (16 of 54, 2a).
    - b0eb94cb's Workflow fan-out in dotnet-firewall-analyzer causes the NotFound volume.
    - Maintainer release sessions in roslyn-backed-mcp supply every `mcp__roslyn__server_info` update-check row.
  - **Not tied to one repo:** wrong severity totals, file-scope widening, and `.sln`/`.slnx` FileNotFound each appear in 2–5 sessions across both harnesses. Refusals that give no reason span 3 repos.
- **One default-usage change per harness.**
  - **codex:** after an `apply_patch` edit, call `mcp__roslyn__compile_check` directly instead of pairing it with `mcp__roslyn__workspace_reload`. Reload only when a response shows `staleAction: warn` or `restoreRequired: true`. Per §3's figures, the server already auto-reloaded stale workspaces 187 times in 46 sessions. Meanwhile 178 reload+check cells in 69 sessions spent part of the 31 s cell budget waiting for the reload.
  - **claude:** every spawned subagent, Workflow runs included, should call `mcp__roslyn__workspace_load` with the solution path (loading the same path twice is safe). It should not trust a workspaceId passed in prompt text. That id was already dead for b0eb94cb's Workflow scorers 127 times (2a).
- **Window length.**
  - **Codex:** 14 days is enough. There are 170 sessions, and the top modes recur across 35–54 session tags (2a).
  - **Claude:** 14 days is too short. There are 17 sessions, one holds 71% of calls, and most Claude-only modes rest on a single session. Next time, widen the Claude side (for example to 28 days) or rebalance.
  - **Spec change:** select sessions by record timestamps (first record ≤ window end, last record ≥ window start), not by file mtime. Mtime failed on both harnesses:
    - Claude bulk rewrites pulled 15 pre-window sessions into the mtime window.
    - Codex mtime stays at file creation, which hid 2 in-window sessions.
    - The 4 post-window Codex sessions came in because the extractor had no end bound.

