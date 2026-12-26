---
name: mcp-server-stress
installed_as: mcp-server-stress
description: "Maintainer-only thin alias for `/mcp-server-surface-test --output-mode=fragments`. Repo-local skill (lives under `.claude/skills/`, only discoverable from a Claude Code session whose project root is Roslyn-Backed-MCP). Invokes the canonical audit prompt at `${CLAUDE_PLUGIN_ROOT}/skills/mcp-server-surface-test/prompts/full.md` with fragments-mode emission so findings land as `<audited-repo-root>/backlog.d/<finding-id>.md` files for `/backlog-intake` to consume — the maintainer's intake-pipeline destination, distinct from the consumer auto-file path to GitHub Issues. The single prompt (full.md) drives both consumer surface-test runs and maintainer stress runs; the only difference is the output-mode flag. Prose reports write to `audit-reports/`. Use when: running an audit against a maintainer-managed repo with a `backlog.d/` ingestion pipeline. **Limitation:** the Roslyn MCP server's sanctioned-root restriction means `workspace_load` refuses paths outside the current session's repo root, so `--target=<other-repo>` does NOT work from this skill — open Claude Code in the audited repo directly and use `/mcp-server-surface-test --output-mode=fragments` from that session instead."
user-invocable: true
argument-hint: "[--no-worktree] [--single-agent]"
---

# /mcp-server-stress $ARGUMENTS

Maintainer-only repo-local alias for `/mcp-server-surface-test --output-mode=fragments`. Routes to the canonical audit prompt at `${CLAUDE_PLUGIN_ROOT}/skills/mcp-server-surface-test/prompts/full.md` with fragments-mode emission so findings produce `<audited-repo-root>/backlog.d/<finding-id>.md` files for the `/backlog-intake` pipeline. Prose reports write to `audit-reports/`.

## What this skill does

Invoke `/mcp-server-surface-test --output-mode=fragments` against the current Claude Code session's repo root (the only path the Roslyn MCP server's sanctioned-root restriction permits — see *Limitations* below). Forward any additional flags (`--no-worktree`, `--single-agent`, `--quick`) verbatim.

## Why this skill exists

`/mcp-server-stress` is a one-line alias for `/mcp-server-surface-test --output-mode=fragments`. Fragments mode (backlog.d/ fragment emission, `audit-reports/` report path) lives in the shared `full.md` prompt, so the alias carries no prompt text of its own. It exists because the maintainer types it reflexively, and because it is discoverable only from sessions rooted in this repo (`.claude/skills/` discovery), which signals that fragments mode is the maintainer-standard invocation.

## Invocation

The skill body delegates entirely to `/mcp-server-surface-test`. The agent should:

1. Read `${CLAUDE_PLUGIN_ROOT}/skills/mcp-server-surface-test/SKILL.md` for the canonical preconditions, flag handling, hard rules, and prompt-execution flow.
2. Execute that skill with `--output-mode=fragments` prepended to any `$ARGUMENTS` the operator passed.
3. The audited repo is the current Claude Code session's repo root (no `--target=<path>` — see *Limitations*).

Functionally equivalent to typing `/mcp-server-surface-test --output-mode=fragments $ARGUMENTS`.

## Limitations

- **No cross-repo `--target=<path>` flag.** The Roslyn MCP server's `workspace_load` refuses any path outside the Claude Code client's sanctioned root, which is fixed at session-start time to the directory Claude Code was opened in. To audit a different repo, **open Claude Code in that repo** and invoke `/mcp-server-surface-test --output-mode=fragments` from that session (the skill is plugin-shipped, so it's available from any repo). This is a structural limitation of the MCP root-sanction model; the cross-repo `--target=` invocation that the prior version of this skill advertised never actually worked end-to-end and has been removed.

## Hard rules

Inherit the hard rules from `${CLAUDE_PLUGIN_ROOT}/skills/mcp-server-surface-test/SKILL.md`. Do not restate them here.

## Exit annotation

This skill is a thin alias and does not track its own semantic-call count. To verify that the underlying surface-test run made meaningful Roslyn tool calls, check the audit report's **tool-invocation section** (Phase 17 in `full.md`): it records the complete list of MCP tools called and their call counts for the session. If the tool-invocation section is absent or shows zero semantic calls (only infrastructure calls such as `workspace_load` / `server_info`), treat the run as potentially incomplete and re-invoke with an explicit `--single-agent` flag to reduce context-budget pressure.
