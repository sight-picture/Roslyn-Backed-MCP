# Multi-session retrospective — Roslyn MCP issues, gaps, and recommendations (all harnesses, cross-repo, last N days)
<!-- purpose: Prompt for producing a multi-session Roslyn MCP retrospective report from local agent transcripts. -->

Review recent agent sessions from **every harness on this machine** (Claude Code, Codex, Antigravity, Cursor, Grok) across all repos and write one local report file in this repo capturing Roslyn MCP server issues, missing-tool gaps, and recommendations. The report is the only deliverable: no commit, no PR, no backlog write.

Each harness reaches the server through different plumbing (tool-name prefixing, lazy tool-search, context budget, retry policy), so a single-harness read misattributes harness bugs as server bugs.

**This repo is public.** Read [Privacy](#privacy-required) before writing anything.

---

## 0. Window, sources, filter

**Window** — default last 14 days; honor a window the user named. Record timestamps select, not file mtime (mtime is only a discovery pre-filter). State the window, the resolved report path, and per-harness session counts in your first user-facing line.

**Extract first.** Do not hand-parse the stores. Run, with `--out` in your scratchpad (the script refuses a git checkout):

```
python eng/extract-roslyn-mcp-calls.py --out <scratchpad>/retro --days 14
```

It takes `--since` / `--until` for a named window. Expect minutes: the stores total many GB. Outputs:

| File | Content |
|---|---|
| `calls.jsonl` | One record per call: `agent`, `tool` (flat `mcp__roslyn__<tool>`), `call_id`, `session_id`, `parent_session_id`, `is_subagent`, `ts`, `repo` (private repos aliased), `inputs`, `errored`, `result` (truncated), `locator` |
| `summary.json` | `sources` (status and counts per harness), `usage` (calls / errored / unknown per harness and tool), `sessions` (with `server_versions`) |
| `aliases.json` | Private repo name → alias. Local only; never copy into the report |

**Sources** — what the script reads, and what each format cannot tell you:

| Harness | Store | Limits |
|---|---|---|
| Claude Code | `~/.claude/projects/**/*.jsonl` (subagents nest under `<session>/subagents/`) | — |
| Codex | `~/.codex/sessions/**` and `~/.codex/archived_sessions/`; calls are `tools.mcp__…()` text inside `exec` scripts | One output covers a whole script: with `exec_calls` > 1, `errored` is null; read `exec_errored` and the result before blaming a tool. Calls are counted from script text, so a loop counts once and an untaken branch counts |
| Antigravity | `~/.gemini/antigravity*/conversations/*.db`, table `steps`, protobuf | `bad_lines` counts steps interrupted before their arguments were stored |
| Cursor | `~/.cursor/projects/*/agent-transcripts/**/*.jsonl` | No timestamps and no tool results: `ts` is file mtime, `errored` is null. Usage evidence only |
| Grok | `~/.grok/sessions/**` | No verified call format, so no extractor |

**Status per harness** — `used`, `not-used`, `absent` (no store), `partial` / `unreadable` (files failed), `no-extractor` (Grok has in-window files). Set `sources_degraded: true` only for `partial`, `unreadable`, or a `no-extractor` harness whose files you could not inspect by hand; name it in §0 and §5. `absent` and `not-used` are findings about usage, not degradation. A `used` or `not-used` status on a harness that you know was busy with C# work is suspect: open one of its files and check the format still matches.

**Relevance filter** — include a session if it has a call in `calls.jsonl`, or appears in `mention_only_sessions` (a `/roslyn-mcp:*` skill invocation or discussion in user/assistant text; not collected for Antigravity — say so in §0). Never a bare full-file grep for `roslyn`: instruction preambles and schema dumps name it in most sessions. Dropped sessions are counted per harness in §0 and §5, not listed.

**Budget** — no fixed session cap; extraction is cheap, deep reads are not. Deep-read only sessions that carry findings, through `locator`. If you must truncate, keep per-harness balance, list the dropped sessions and why in §0, and set `truncated: true`.

**Report path** — `ai_docs/reports/<UTC YYYYMMDDTHHMMSSZ>_<repo-slug>_roslyn-mcp-multisession-retro.md` in this repo, `<repo-slug>` being this repo's name slugified `[a-z0-9-]` (not a worktree folder name). Write once, at the end.

**Size budget** — keep the routed report near 25k tokens (about 100 KB). When the full report would exceed it, write the §0 detail tables, §1, §2, §2a and §2b verbatim to a companion `<same UTC timestamp>_roslyn-mcp-retro-evidence.md` beside the report (never a name ending `_roslyn-mcp-multisession-retro.md` or `_roslyn-mcp-retro.md`: `eng/stage-review-inbox.ps1` stages those suffixes as reports). The report keeps the frontmatter, a §0 per-harness coverage table, a one-line stub per moved section linking into the companion, and §3–§5 with every `2a#…` / `2b#…` evidence tag linked to its companion anchor.

---

## Privacy (required)

The report and companion are tracked files in a public repo.

| Rule | Detail |
|---|---|
| Alias private repos | Use the `repo` value from `calls.jsonl`. Also alias their solution, project, namespace, and type names |
| No private source | Never quote code, file contents, or data from a private repo. Quote the tool name, error category, and server message; replace identifiers with `<symbol>`, `<path>` |
| No local paths or secrets | No drive paths, user names, tokens, or connection strings |
| Security findings | Anything that bypasses a path, auth, or confirmation boundary goes to `<scratchpad>/retro/security-findings.md`, not the report. Tell the user it exists |
| Gate | Before finishing, run the check on the report and the companion; fix every finding until it exits 0 |

```
python eng/extract-roslyn-mcp-calls.py --check-report <report.md> --aliases <scratchpad>/retro/aliases.json
```

The check knows repo names and local paths only. Source, symbols, and secrets are yours to catch.

---

## 0a. Normalize

`calls.jsonl` is the normalized stream. `agent` (`claude` | `codex` | `antigravity` | `cursor` | `grok`) is a required column on every downstream table row. Roll subagent sessions up under `parent_session_id`. Note harness facts that affect interpretation: model and CLI version, context-window size, and whether tool schemas were lazily loaded via tool-search (read these from the transcript; the script does not emit them).

---

## 1. Classify sessions

One row per included session: `| agent | session_id (short) | repo | date | phase | subagent? | notes |`. Phase is one of refactoring / release-operational / planning-docs / mixed (name the split). With more than about 50 sessions, classify parent sessions and count their subagents. Compute the aggregate mix and the per-harness mix; a lopsided split is itself a finding about which harness the report characterizes.

---

## 2. Task inventory

For every task that touched a file or ran a non-trivial command: `| Agent(s) | Session(s) | Task | Tool actually used | File type / domain | Right tool? |`. Open with the `usage` totals (calls, errored, unknown) per harness and tool: a failure count means nothing without them. Collapse repeats into one row with a count and per-agent breakdown (`codex ×3, claude ×1`). Right tool: Roslyn MCP for C# semantic work; `Edit`/`Write` for markdown/JSON/XML/small text; `git`/`gh`/`dotnet` for their domains. Mark **missed opportunity** only when the Roslyn surface covered the task and was bypassed. Where a harness loads tools lazily (Codex `tool_search_output`), check that first: a tool the harness never surfaced is a **discoverability** finding, not model judgment — say which.

---

## 2a. Roslyn MCP issues (required)

One row per distinct failure mode (errored, wrong or partial result, timeout, flaky, confusing output, needed retry), collapsed across sessions and harnesses:

| Tool | Agents (every harness that hit it) | Sessions (harness-tagged) | Server versions | Inputs (summarized) | Symptom (verbatim quote; one per harness when more than one) | Impact | Workaround | Repro confidence | Attribution | Status |

- Repro confidence: one-shot (1 session) / intermittent (2–3) / deterministic (≥4, or same input → same failure). Reproduction in two or more harnesses upgrades one level.
- Attribution: `server-side` (two or more harnesses, or error text unambiguously from the server) / `harness-specific` (one harness, and the failure implicates client plumbing — marshalling, namespace, timeout, truncation) / `unknown`. Fill it on every row; it is the point of reading every harness.
- Status, checked against `CHANGELOG.md`, `ai_docs/backlog.md`, and current source: `new` / `filed` (name the row) / `fixed-since` (name the version) / `regressed`. A failure seen only on an old server version is not a current defect until re-checked.

Zero issues is a data point — say so, and say which harnesses were clean.

---

## 2b. Missing tool gaps (required)

One row per task where no Roslyn MCP tool fit but one semantically should have (fallback to Grep / Edit / raw `dotnet`):

| Task | Agents / Sessions | Why Roslyn-shaped | Proposed tool shape (name, one-liner, in/out) | Closest existing tool + why it fell short | Real gap or discoverability gap? |

Flag ≥3 sessions as **recurring** and two or more harnesses as **cross-harness**. Step 2 missed opportunities whose root cause is a capability gap belong here.

---

## 3. Recurring friction patterns

Up to 8 patterns seen in ≥2 sessions, or a single costly pattern that is structurally likely to recur. Each: what happened (quote-backed), session spread with the per-harness split and phases, harness sensitivity (cross-harness, or client-specific — and what that implies about root cause), why it recurs, one concrete fix. Pick the lens from the Step 1 mix: refactoring → symbol precision, rename cascades, preview/apply, test-fixup; release → version-bump, nuget-preflight, workspace health; planning/docs → mostly out of scope, note briefly. Reserve one slot for a **cross-harness parity** pattern (same operation, different behavior per client); if none, say so.

---

## 4. Write the report

Frontmatter (YAML):

| key | value |
|---|---|
| `generated_at` | ISO-8601 UTC |
| `window` | `"last N days (<start> → <end>)"` |
| `host_repo` | slug of this repo (no path; see [Privacy](#privacy-required)) |
| `sources_scanned` | harnesses with a status other than `absent` |
| `source_status` | `{harness: status}` from `summary.json` |
| `sources_degraded`, `sources_degraded_reason` | bool; reason string or null |
| `sessions_scanned`, `sessions_included` | `{<harness>: n, total}`; scanned = `files_in_window` |
| `subagent_sessions_rolled_up` | `{<harness>: n}` |
| `server_versions_seen` | list |
| `repos_covered` | list of slugs |
| `phase_mix`, `phase_mix_by_agent` | `{refactoring, release_operational, planning_docs, mixed}`; the latter keyed by harness |
| `issues_by_attribution` | `{server_side, harness_specific, unknown}` |
| `truncated` | bool; if true, which sessions, which source, why |

Body, in order:

- `# Roslyn MCP multi-session retrospective — <date> — <N>-day window`
- `## 0. Sources and coverage` — per-harness status, found / included / dropped counts, degradation, subagent roll-up. A reader must see at a glance which harnesses were read.
- `## 1. Session classification` — Step 1 table, aggregate mix, per-harness mix
- `## 2. Task inventory (aggregated, with agent + session ids)`
- `## 2a. Roslyn MCP issues encountered`
- `## 2b. Missing tool gaps`
- `## 3. Recurring friction patterns`, then **Since last retro**: each finding of the newest earlier report as recurred / fixed / not seen
- `## 4. Suggested findings (up to 8)` — ranked, informational only. Each: **id** (kebab slug), **priority hint** (low / medium / high plus a one-line justification from cross-session and cross-harness recurrence), **title** (imperative, ≤80 chars), **summary** (2–4 sentences, quote-backed), **proposed action**, **surface** (`server` / `<harness>-harness` / `docs`, derived from the 2a attribution — a client-side fix is not a server defect), **evidence** (`2a#<tool>`, `2b#<task>`, `3#<pattern>` plus agent-tagged session ids). Skip anything not pinned to a quote; mark single-session or single-harness findings as such. Exclude `fixed-since` items.
- `## 5. Meta-note`

Evidence rule for every section: quote server messages verbatim, subject to [Privacy](#privacy-required); tag each quote with agent, session id, and `locator` so a reader can find it without a text search; no hypotheticals.

---

## 5. Meta-note

Brief. Cover: phase mix per harness; sample balance and whether it biases the findings (name any harness under 20% of included sessions, and which harness dominates); where friction concentrates (coverage / reliability / ergonomics / docs) and whether that differs by harness; the server-side vs harness-specific split and where fix effort should go; repo-specific skew (scale-specific vs tool-general); one default-usage change per harness; whether the window was long enough (findings resting on 1–2 sessions or one harness → widen or rebalance next time).

---

## 6. Confirm and stop

Print the report path (and the companion path when split) and one summary line (window; sessions scanned and included per harness; repos; phase mix; 2a issues by attribution; 2b gaps; §4 findings). State that the privacy check exited 0. If a source was degraded, print a second line naming it; if a security-findings file exists, a third line naming it. Then stop: no commit, branch, PR, or backlog write.
