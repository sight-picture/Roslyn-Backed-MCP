---
generated_at: 2026-12-31T05:35:37Z
window: "last 14 days (2026-12-17 → 2026-12-31)"
host_repo: roslyn-backed-mcp
host_repo_path: "omitted: the privacy rule forbids local paths"
sources_scanned: ["claude", "codex", "antigravity", "cursor", "grok"]
source_status: { claude: used, codex: used, antigravity: used, cursor: not-used, grok: not-used }
sources_degraded: false
sources_degraded_reason: null
sessions_scanned: { claude: 3650, codex: 1012, antigravity: 1177, cursor: 0, grok: 0, total: 5839 }
sessions_included: { claude: 123, codex: 353, antigravity: 154, cursor: 0, grok: 0, total: 630 }
subagent_sessions_rolled_up: { claude: 57, codex: 340, antigravity: 140 }
server_versions_seen: ["5.4.1", "5.5.0", "5.5.1", "5.6.0"]
repos_covered: ["roslyn-backed-mcp", "claude-home", "private-repo-1", "private-repo-2", "private-repo-3", "private-repo-4", "private-repo-5", "private-repo-6"]
phase_mix: { refactoring: 2, release_operational: 2, planning_docs: 8, mixed: 29 }
phase_mix_by_agent:
  claude: { refactoring: 1, release_operational: 0, planning_docs: 0, mixed: 12 }
  codex: { refactoring: 0, release_operational: 1, planning_docs: 5, mixed: 7 }
  antigravity: { refactoring: 1, release_operational: 1, planning_docs: 3, mixed: 10 }
issues_by_attribution: { server_side: 7, harness_specific: 6, unknown: 2 }
truncated: true
---

# Roslyn MCP multi-session retrospective — 2026-12-31 — 14-day window

## 0. Sources and coverage

| Harness | Status | Transcripts in window | Sessions with calls | Mention-only | Included | Subagents rolled up | Parent sessions | Calls |
|---|---|---|---|---|---|---|---|---|
| claude | used | 3650 | 60 | 63 | 123 | 57 | 13 | 337 |
| codex | used | 1012 | 353 | 0 | 353 | 340 | 13 | 1993 |
| antigravity | used | 1177 | 154 | not collected | 154 | 140 | 15 | 1647 |
| cursor | not-used | 0 | 0 | 0 | 0 | 0 | 0 | 0 |
| grok | not-used | 0 | 0 | 0 | 0 | 0 | 0 | 0 |

- **Truncated:** only the 41 parent sessions with calls are classified, from their opening prompt, title and call mix. Mention-only sessions are counted, not classified. Session bodies were read only where a call failed.
- **Antigravity:** 14 stored steps had no arguments and are not counted.
- **Harness facts:** Claude Code ran `claude-sonnet-5-6`, `-5-5`, `claude-opus-5-6` and `claude-fable-5-2`, loading tools lazily. Codex CLI 0.179.0–0.180.0-alpha ran `gpt-6.1-sol`, `gpt-6.2-sol` and `gpt-6.3-astra` with 258k or 475k context. Antigravity reads one schema file per tool from disk; its model was not read.
- **Codex limit:** 735 of 1993 calls share one script output with other calls, so their success is unknown.
- **Live probes:** rows marked *probed* were reproduced on 5.6.0 on 2026-12-31 against `samples/SampleSolution`.

## 1. Session classification

| agent | session | repo | date | phase | subagents | notes |
|---|---|---|---|---|---|---|
| antigravity | `0f8613a1` | private-repo-3 | 12-22 | planning-docs | 0 | screenshot question; 2 calls, 0 errored |
| antigravity | `1fb93d22` | private-repo-1 | 12-28 | refactoring | 26 | refactor audit; 319 calls, 42 errored |
| antigravity | `543b65c8` | private-repo-2 | 12-17 | mixed | 22 | backlog remediation; 482 calls, 20 errored |
| antigravity | `60d01589` | private-repo-4 | 12-21 | mixed | 0 | opening prompt not decoded; 4 calls, 0 errored |
| antigravity | `60dc6395` | private-repo-4 | 12-31 | mixed | 10 | backlog remediation; 57 calls, 16 errored |
| antigravity | `7440b6fc` | private-repo-4 | 12-22 | mixed | 0 | opening prompt not decoded; 17 calls, 1 errored |
| antigravity | `82039a84` | private-repo-6 | 12-27 | planning-docs | 6 | backlog question; 43 calls, 3 errored |
| antigravity | `841f5231` | private-repo-4 | 12-30 | mixed | 11 | backlog remediation; 71 calls, 14 errored |
| antigravity | `91c0c992` | private-repo-4 | 12-31 | mixed | 8 | opening prompt not decoded; 48 calls, 8 errored |
| antigravity | `a851eea7` | private-repo-5 | 12-29 | mixed | 3 | backlog remediation; 9 calls, 3 errored |
| antigravity | `c799df0f` | private-repo-4 | 12-30 | mixed | 14 | backlog remediation; 128 calls, 33 errored |
| antigravity | `c7c34f43` | private-repo-1 | 12-28 | release-operational | 2 | MCP surface audit; 13 calls, 7 errored |
| antigravity | `ca97fa8b` | Roslyn-Backed-MCP | 12-17 | mixed | 26 | backlog remediation; 415 calls, 20 errored |
| antigravity | `e03fc844` | private-repo-4 | 12-19 | planning-docs | 0 | UI review; 1 calls, 0 errored |
| antigravity | `f68ecff5` | private-repo-5 | 12-28 | mixed | 12 | backlog remediation; 38 calls, 0 errored |
| claude | `0a3e19c8` | private-repo-2 | 12-29 | mixed | 3 | backlog remediation; 10 calls, 0 errored |
| claude | `34988674` | private-repo-2 | 12-29 | mixed | 6 | backlog remediation; 14 calls, 0 errored |
| claude | `4175478c` | private-repo-4 | 12-29 | mixed | 4 | backlog remediation; 14 calls, 0 errored |
| claude | `4c74dd84` | Roslyn-Backed-MCP | 12-25 | mixed | 8 | remediation lane; 22 calls, 1 errored |
| claude | `51de1b55` | claude-home | 12-19 | refactoring | 5 | refactor audit review; 173 calls, 0 errored |
| claude | `63e95a60` | Roslyn-Backed-MCP | 12-23 | mixed | 3 | backlog remediation; 3 calls, 2 errored |
| claude | `669bf33f` | private-repo-2 | 12-23 | mixed | 4 | backlog remediation; 14 calls, 0 errored |
| claude | `880659db` | private-repo-4 | 12-22 | mixed | 0 | collab builder; 9 calls, 0 errored |
| claude | `90ed6b02` | Roslyn-Backed-MCP | 12-29 | mixed | 2 | backlog remediation; 2 calls, 2 errored |
| claude | `afc64bbf` | Roslyn-Backed-MCP | 12-23 | mixed | 2 | backlog remediation; 3 calls, 0 errored |
| claude | `bd9a7a92` | Roslyn-Backed-MCP | 12-23 | mixed | 9 | remediation lane; move-type probes; 34 calls, 7 errored |
| claude | `cae6bf41` | private-repo-3 | 12-29 | mixed | 4 | backlog remediation; 10 calls, 0 errored |
| claude | `cef35a42` | private-repo-1 | 12-23 | mixed | 7 | backlog remediation; 29 calls, 0 errored |
| codex | `01a295a2` | private-repo-4 | 12-20 | planning-docs | 0 | backlog planning; 6 calls, 0 errored |
| codex | `01a295b9` | private-repo-4 | 12-20 | planning-docs | 0 | design review; 7 calls, 0 errored |
| codex | `01a295dc` | private-repo-4 | 12-20 | mixed | 0 | implementation; 4 calls, 0 errored |
| codex | `01a29ab3` | private-repo-4 | 12-22 | release-operational | 0 | land a branch; 14 calls, 0 errored |
| codex | `01a29bdd` | private-repo-6 | 12-22 | planning-docs | 0 | documentation lookup; 3 calls, 0 errored |
| codex | `01a2a9c8` | private-repo-4 | 12-24 | planning-docs | 0 | research; 5 calls, 0 errored |
| codex | `01a2b05e` | private-repo-3 | 12-26 | mixed | 162 | backlog remediation; 876 calls, 39 errored |
| codex | `01a2b05e` | private-repo-2 | 12-26 | mixed | 77 | backlog remediation; 767 calls, 8 errored |
| codex | `01a2b05f` | private-repo-1 | 12-26 | mixed | 0 | backlog remediation; 4 calls, 1 errored |
| codex | `01a2b082` | claude-home | 12-26 | mixed | 1 | backlog remediation; 4 calls, 2 errored |
| codex | `01a2b3a9` | private-repo-1 | 12-26 | planning-docs | 1 | doc audit; 2 calls, 0 errored |
| codex | `01a2c353` | private-repo-1 | 12-29 | mixed | 0 | backlog remediation; 2 calls, 0 errored |
| codex | `01a2c353` | private-repo-5 | 12-29 | mixed | 99 | backlog remediation; 299 calls, 22 errored |

Aggregate: 2 refactoring / 2 release-operational / 8 planning-docs / 29 mixed. The window is dominated by backlog remediation runs, in all three harnesses.

## 2. Task inventory (aggregated)

### Usage totals

`calls (errored)`; Codex adds `?N` for calls whose outcome is unknown.

| tool | claude | codex | antigravity |
|---|---|---|---|
| `mcp__roslyn__find_references` | 56 (0) | 245 (5) ?143 | 555 (117) |
| `mcp__roslyn__symbol_search` | 7 (0) | 152 (1) ?74 | 454 (22) |
| `mcp__roslyn__get_source_text` | 0 (0) | 491 (12) ?288 | 10 (4) |
| `mcp__roslyn__workspace_load` | 58 (5) | 323 (43) ?36 | 102 (0) |
| `mcp__roslyn__server_info` | 1 (0) | 292 (4) ?44 | 39 (0) |
| `mcp__roslyn__compile_check` | 3 (0) | 113 (0) ?28 | 64 (0) |
| `mcp__roslyn__semantic_grep` | 0 (0) | 60 (0) ?32 | 118 (10) |
| `mcp__roslyn__server_heartbeat` | 0 (0) | 76 (2) ?6 | 2 (0) |
| `mcp__roslyn__find_references_bulk` | 7 (0) | 67 (1) ?12 | 2 (0) |
| `mcp__roslyn__document_symbols` | 1 (0) | 26 (1) ?16 | 38 (3) |
| `mcp__roslyn__project_diagnostics` | 18 (0) | 2 (0) ?0 | 40 (0) |
| `mcp__roslyn__evaluate_csharp` | 4 (0) | 0 (0) ?0 | 54 (0) |
| `mcp__roslyn__workspace_status` | 0 (0) | 28 (0) ?12 | 23 (1) |
| `mcp__roslyn__workspace_close` | 37 (1) | 4 (0) ?0 | 9 (1) |
| `mcp__roslyn__workspace_list` | 6 (0) | 36 (0) ?12 | 6 (0) |
| `mcp__roslyn__workspace_reload` | 0 (0) | 35 (0) ?9 | 13 (0) |
| `mcp__roslyn__find_implementations` | 8 (0) | 2 (0) ?1 | 23 (5) |
| `mcp__roslyn__symbol_info` | 0 (0) | 13 (2) ?5 | 14 (1) |
| `mcp__roslyn__find_overloads` | 0 (0) | 0 (0) ?0 | 16 (1) |
| `mcp__roslyn__list_analyzers` | 7 (0) | 0 (0) ?0 | 8 (0) |
| `mcp__roslyn__format_check` | 6 (0) | 0 (0) ?0 | 7 (0) |
| `mcp__roslyn__go_to_definition` | 0 (0) | 8 (1) ?6 | 4 (1) |
| `mcp__roslyn__get_namespace_dependencies` | 9 (0) | 0 (0) ?0 | 2 (0) |
| `mcp__roslyn__get_complexity_metrics` | 9 (0) | 0 (0) ?0 | 1 (0) |
| `mcp__roslyn__find_dead_fields` | 6 (0) | 0 (0) ?0 | 4 (0) |
| `mcp__roslyn__analyze_snippet` | 8 (0) | 0 (0) ?0 | 2 (0) |
| `mcp__roslyn__organize_usings_preview` | 0 (0) | 5 (0) ?4 | 4 (0) |
| `mcp__roslyn__find_duplicated_methods` | 7 (0) | 0 (0) ?0 | 1 (0) |
| `mcp__roslyn__get_cohesion_metrics` | 7 (0) | 0 (0) ?0 | 1 (0) |
| `mcp__roslyn__find_unused_symbols` | 7 (0) | 0 (0) ?0 | 1 (0) |
| `mcp__roslyn__workspace_health` | 5 (0) | 2 (0) ?0 | 1 (0) |
| `mcp__roslyn__move_type_to_project_preview` | 8 (6) | 0 (0) ?0 | 0 (0) |
| 28 other tools, under 8 calls each | 52 (0) | 13 (0) ?7 | 29 (1) |

| Totals | claude | codex | antigravity |
|---|---|---|---|
| Calls / errored / unknown | 337 / 12 / 0 | 1993 / 72 / 735 | 1647 / 167 / 0 |

Codex `errored` includes script failures that are not server errors (see 2a, last row).

### Tasks (session level)

| Agent(s) | Parent sessions | Task | Tool used | Domain | Right tool? |
|---|---|---|---|---|---|
| claude ×12, codex ×7, antigravity ×10 | see §1 | Backlog remediation: navigate, check, verify C# changes | `find_references`, `symbol_search`, `get_source_text`, `compile_check` | C# | Yes |
| claude ×1, antigravity ×1 | `51de1b55`, `1fb93d22` | Refactor audit | metrics, duplicate and unused-symbol tools, `semantic_grep` | C# | Yes |
| antigravity ×1 | `c7c34f43` | MCP surface audit | read tools | server audit | Yes |
| codex ×1 | `01a29ab3` | Land a branch | `workspace_load`, `project_diagnostics` | release | Yes |
| codex ×5, antigravity ×3 | see §1 | Planning, research, documentation lookup | few navigation calls | docs | Yes |

No missed opportunity is claimed: hand edits were not compared against the refactoring surface. **Observation:** no `rename_*`, `extract_*` or `code_fix_*` call appears in 3977 calls.

## 2a. Roslyn MCP issues encountered

Counts are server error envelopes unless stated. Identifiers and paths are replaced.

<a id="position"></a>

| Tool | Agents | Sessions | Versions | Inputs | Symptom | Impact | Workaround | Repro | Attribution | Status |
|---|---|---|---|---|---|---|---|---|---|---|
| `mcp__roslyn__find_references` (also `find_implementations`, `symbol_info`) | antigravity | 34 | 5.4.1, 5.6.0 | `filePath` + `line`, no `column`; often `symbolName` | "Source location is incomplete. Provide all of filePath, line, and column. Missing: column." `antigravity:0103c29b` `0103c29b-3264-4b46-aed4-92cb2886986b.db#steps.idx=19` | 77 refusals on `find_references`; after this or the name-only refusal, 58 of 99 next calls were another failed `find_references` | retry with `column` | deterministic (*probed*) | harness-specific | new |
| `mcp__roslyn__find_references` | antigravity | 8 | 5.4.1, 5.6.0 | name only, under `query`, `symbolName` or `symbol` | "Provide one of: filePath with line and column, symbolHandle, or metadataName." `antigravity:2d6ad764` `2d6ad764-d255-4e06-9c6a-673e526dca5c.db#steps.idx=27` | 17 refusals, 19 with `find_implementations` | `symbol_search` first | deterministic | harness-specific | new |
| `mcp__roslyn__symbol_search`, `mcp__roslyn__semantic_grep` | antigravity | 9 | 5.4.1, 5.6.0 | `pattern` sent to `symbol_search`, `query` to `semantic_grep` | "Required parameter 'query' is missing. Provide a value and retry." `_meta.unknownArguments: pattern`, no suggestion. `antigravity:0103c29b` `0103c29b-3264-4b46-aed4-92cb2886986b.db#steps.idx=25` | 16 refusals | retry with the right name | deterministic | harness-specific | new |
| `mcp__roslyn__symbol_search`, `semantic_grep`, `get_source_text`, `document_symbols`, `find_references`, `workspace_status` | antigravity | 10 | 5.4.1, 5.6.0 | no `workspaceId`, several workspaces loaded | "workspaceId was omitted and filePath did not identify one loaded workspace. Candidates: {\u0022workspaceId\u0022:…" `antigravity:0c964075` `0c964075-e4e0-4e21-a0aa-64d1e859fcda.db#steps.idx=13` | 23 refusals; candidates are escaped JSON and span other repositories | pass `workspaceId` | deterministic | harness-specific | new |
| `mcp__roslyn__get_source_text`, `mcp__roslyn__document_symbols`, `mcp__roslyn__find_references` | antigravity, claude (*probe*) | 3 observed + probe | 5.6.0 | relative `filePath` | "The requested source file is not a document in the loaded workspace." / "The requested path is outside the configured sanctioned-root boundary." `antigravity:66eca343` `66eca343-9d38-43de-a5be-4f4b4df84939.db#steps.idx=12` | Misleading: the file is in the workspace. A path relative to the server's working directory works; one relative to the solution does not | absolute path | deterministic (*probed*) | server-side | new |
| `mcp__roslyn__get_source_text` | codex, antigravity | 9 | 5.5.1, 5.6.0 | mostly absolute paths built in a script | "The requested source file is not a document in the loaded workspace. Choose a workspace document and retry." `codex:01a2c362` `rollout-2026-12-29T13-58-54-01a2c362-5f73-77d1-ad0c-2737be3efbbf.jsonl:88` | 13 refusals; the message does not say why | read from disk | intermittent → deterministic (two harnesses) | unknown | new |
| `mcp__roslyn__go_to_definition` | codex, claude (*probe*) | 1 observed + probe | 5.5.1, 5.6.0 | `metadataName` of a referenced-assembly type | "The requested item was not found. Ensure the workspace is loaded and the identifier is correct." `codex:01a2b1cb` `rollout-2026-12-26T04-00-42-01a2b1cb-a47f-7b51-9426-a020515e4967.jsonl:184` | The identifier is valid; the message sends the caller to recheck it | none | deterministic (*probed* with `System.Console`) | server-side | new |
| `mcp__roslyn__server_heartbeat`, `server_info`, `find_references` | codex | 3 | 5.5.1 | ordinary reads, 2026-12-27 04:10–04:56 UTC | "tool call failed for `roslyn/server_heartbeat` … Transport closed" `codex:01a2b05e` `rollout-2026-12-25T21-21-31-01a2b05e-2a7a-75e2-8d9b-705684996270.jsonl:17427` | Workers fell back to text search | `rg` | intermittent | unknown | filed: `roslyn-mcp-transport-closes-during-audit` |
| `mcp__roslyn__workspace_reload` | codex | 1 | 5.5.1 or 5.6.0 | one call inside a script | "The Request timer expired after 254.1s (configured for 120.0s)." `codex:01a2b35b` `rollout-2026-12-26T11-17-22-01a2b35b-69f0-7f73-80f2-9337bf6e71ad.jsonl:88` | 254 s lost; ran to twice the configured limit | retry | one-shot | server-side | new |
| `mcp__roslyn__get_source_text` | codex | 1 | 5.5.1 | a script looping over files | "The request rate limit was exceeded. Wait for the current rate-limit window to reset, then retry." `codex:01a2b062` `rollout-2026-12-25T21-25-48-01a2b062-174f-75d3-ba52-e4df6bac6b71.jsonl:136` | 6 refusals at the default 120 per 60 s | wait | one-shot | harness-specific | by design |
| `mcp__roslyn__workspace_load` | claude, codex | 6 | 5.5.1 | scratch or out-of-repo project | "The requested path is outside the configured sanctioned-root boundary." `claude:agent-a1ad52db` `agent-a1ad52dbb0f30757a.jsonl:51` | No remedy named | move the fixture | deterministic | server-side | filed: `sanctioned-root-refusal-names-no-remedy` |
| position tools | codex, antigravity | 14 | 5.4.1–5.6.0 | wrong `line`/`column` | "column 54 is out of range for line 317 (valid range: 1..42)." `codex:01a2b09a` `rollout-2026-12-25T22-27-48-01a2b09a-daea-7292-bea8-d4c48e6d17ab.jsonl:92` | Caller error; the message is actionable | correct the position | deterministic | server-side | working as intended |
| `mcp__roslyn__workspace_close`, `get_source_text`, `symbol_search`, `find_references` | claude, codex, antigravity | 8 | 5.4.1–5.6.0 | stale or foreign `workspaceId` | "The workspaceId is unknown to this server (never loaded, or lost after a restart). Call workspace_list …" `claude:agent-a5a18297` `agent-a5a182971e4445aae.jsonl:106` | Recoverable | reload | deterministic | server-side | working as intended (fixed 5.0.0) |
| `mcp__roslyn__move_type_to_project_preview` | claude | 1 | 5.5.1 | probe fixtures using `#if` | "The operation is not valid in the current state. Check the tool contract and retry." `claude:agent-acdc3029` `agent-acdc302962080308d.jsonl:89` | 4 opaque refusals | none | one-shot | server-side | fixed-since 5.6.0 (`#if` refusal now explained) |
| `mcp__roslyn__workspace_load` (script wrapper) | codex | many | 5.5.x, 5.6.0 | call plus post-processing in one script | "Script error: TypeError: Cannot read properties of undefined (reading 'workspaceId')" | Counts as errored though most outputs show a successful load | rerun | deterministic | harness-specific | not a server defect |

## 2b. Missing tool gaps

| Task | Agents / sessions | Why Roslyn-shaped | Proposed shape | Closest existing tool | Gap or discoverability |
|---|---|---|---|---|---|
| <a id="gap-line-name"></a>Look up a symbol by file, line and name | antigravity, 34 sessions — **recurring** | The server can bind the identifier; the agent knows the line and name, not the column | `filePath` + `line` + optional `symbolName` on position tools; refuse when ambiguous | `symbol_search` then `find_references` (two calls) | Both. Only 4 of 29 sessions with wrong-argument errors referenced any tool schema file, against 90 of 125 others |
| <a id="gap-metadata"></a>Identify a symbol that comes from a package | codex, 1 session + probe | Signature and assembly are compiler knowledge | `go_to_definition` returns assembly, version and signature with no source location | `symbol_info` (not probed for this case) | Real gap |
| <a id="gap-clones"></a>Find near-duplicate methods | claude, 1 session | Semantic similarity needs syntax and symbols | near-match mode on duplicate detection | `find_duplicated_methods` — "near-copies that Roslyn's exact-match tool missed" (`claude:51de1b55`) | Real gap, weak evidence |

## 3. Recurring friction patterns

1. **Antigravity guesses argument names.** `symbolName`, `pattern`, `query`, `symbol`, `maxResults` are sent to tools that do not declare them; the call then fails on the missing required one. 29 sessions, antigravity only, mostly remediation. It recurs because the schema is a file the model may skip. Fix: put the unknown name and the likely right one in the error message.
2. **Line-only positions.** <a id="p-line"></a>See [2a](#position). Fix: the 2b line-and-name lookup.
3. **Path refusals that hide the cause.** "Not a document" and "outside the boundary" cover relative paths (antigravity, probe) and other causes not identified here (codex, antigravity). Fix: say which of these applies.
4. **Shared server, several workspaces.** Antigravity subagents omit `workspaceId` while other repositories are loaded. Fix: plain-text candidate list; harness guidance to pass the id.
5. **Workspaces are rarely closed.** Loads / closes: codex 323 / 4, antigravity 102 / 9, claude 58 / 37. No capacity error occurred. Memory cost not measured. Fix: skill guidance in the lagging harnesses.
6. **Status calls are a large share.** `server_info` plus `server_heartbeat` are 410 of 3977 calls, 368 of them codex, about one per session. Fix: check whether skill preflights need more than one.
7. **Codex batching hides outcomes.** 735 calls cannot be judged, and script errors look like server errors. Client-side.
8. **Cross-harness parity.** The server attaches `unknownArguments` in every harness, but only antigravity sent undeclared names in failing calls. Claude, which validates against a loaded schema, had 12 errors in 337 calls.

### Since last retro (2026-09-13)

| Earlier finding | Now |
|---|---|
| `unknown-workspace-id-error-category` | fixed (5.0.0); new envelope seen this window |
| `list-tool-response-byte-budget` | partly: ambiguous-name replies are paged; client truncation could not be attributed this window |
| `compile-check-restore-required-gate` | fixed; `compile_check` returns restore-required early |
| `codex-exec-cell-mcp-await-cutoff` | not assessed |
| `preview-refusal-public-reasons` | recurred once on 5.5.1, that case fixed in 5.6.0; related rows remain filed and blocked on a major |
| `diagnostics-scope-and-filter-honesty` | not seen |
| `server-guidance-callable-tools-autoreload` | not seen |
| `server-info-update-unknown-not-false` | fixed; `updateAvailable` is null while pending (*probed*) |

## 4. Suggested findings

Informational only; nothing was filed.

| # | id | Priority | Surface | Title | Summary and proposed action | Evidence |
|---|---|---|---|---|---|---|
| 1 | `position-lookup-without-column` | high: 34 sessions, one harness | server + antigravity-harness | Accept file, line and symbol name on position tools | "Missing: column." 77 refusals on `find_references`. Add `symbolName` lookup on the line; refuse when ambiguous. Additive | [2a](#position), [2b](#gap-line-name), 3#1 `antigravity:0103c29b`, `543b65c8`, `ca97fa8b` |
| 2 | `relative-filepath-diagnosis` | medium: observed in one harness, reproduced in a second | server | Resolve or clearly refuse relative file paths | Relative paths resolve against the server's working directory and fail as "not a document" or "outside … boundary". Resolve against the solution folder, or say the path is relative | 2a relative-path row; `antigravity:66eca343`, `b616be01`; probe |
| 3 | `metadata-symbol-notfound-message` | medium: deterministic, few sessions | server | Explain that a symbol comes from metadata | `go_to_definition` says "identifier is correct?" for a valid referenced type. Report assembly and that no source exists | 2a `go_to_definition`; `codex:01a2b1cb`; probe |
| 4 | `unknown-argument-suggestion-synonyms` | medium: 9 sessions, one harness | server | Name the wrong argument and its replacement in the error | `_meta.unknownArguments` lists `pattern` with no suggestion, and the message omits it. Add synonym hints (`pattern`↔`query`) | 2a argument-name row; `antigravity:0103c29b` |
| 5 | `transport-closed-under-codex` | medium: 3 sessions, one harness | server | Diagnose transport closure during semantic reads | New sightings for the filed row: 2026-12-27, server 5.5.1 | 2a transport row; `codex:01a2b05e` |
| 6 | `request-timer-overshoot` | low: one session | server | Check why a 120 s limit expired at 254 s | "expired after 254.1s (configured for 120.0s)". Cause not investigated | 2a `workspace_reload`; `codex:01a2b35b` |
| 7 | `readable-workspace-candidates` | low: one harness | server | Print workspace candidates as plain text | Candidates arrive as `\u0022`-escaped JSON inside the message | 2a `workspaceId` row; `antigravity:0c964075` |
| 8 | `antigravity-schema-and-close-guidance` | low: one harness, correlation only | antigravity-harness | Make agents read tool schemas and close workspaces | 4 of 29 failing sessions referenced a schema file; loads/closes 102 / 9 | 3#1, 3#5 |

## 5. Meta-note

- **Mix:** remediation dominates all three harnesses, so navigation and verification tools are what was exercised; refactoring tools were not.
- **Balance:** claude is 19.5% of included sessions and 8.5% of calls, under the 20% line. Codex has most sessions; antigravity has 70% of the errors.
- **Friction:** concentrated in argument ergonomics and error messages, mostly antigravity. Codex friction is its script wrapper and transport.
- **Server vs client:** 7 rows server-side, 6 harness-specific, 2 unknown. Findings 1 and 4 are harness behavior that a server change would absorb.
- **Skew:** one codex lane session holds 876 of 1993 codex calls; one antigravity run accounts for all 415 antigravity calls on this repo.
- **Next time:** claude — keep loading schemas first; codex — one MCP call per script where the outcome matters; antigravity — read the schema, pass `workspaceId` and `column`.
- **Window:** long enough for antigravity argument errors; findings 3, 6 and the clone gap rest on one or two sessions.
