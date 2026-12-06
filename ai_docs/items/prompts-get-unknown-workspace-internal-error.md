# prompts-get-unknown-workspace-internal-error — prompts/get reports an unknown workspaceId as a -32603 server fault

**row:** `prompts-get-unknown-workspace-internal-error` · **pri:** `Medium` · **size:** `M`

## Anchors

- `src/RoslynMcp.Host.Stdio/Prompts/RoslynPrompts.cs`
- `src/RoslynMcp.Host.Stdio/Prompts/PromptMessageBuilder.cs`

## Acceptance

- [ ] `prompts/get analyze_dependencies {workspaceId:"x"}` (no such workspace) returns the same caller-error category the tools/call path returns for an unknown workspace, not -32603 "unexpected internal error".
- [ ] The fix is at the shared prompt invocation boundary (root cause), so the other prompts that take `workspaceId` and call `IWorkspaceManager` first behave the same; a wire test covers one representative prompt per family.
- [ ] No prompt text or workspace internals leak into the error.

## Evidence

- Trigger -> harm: a caller passes a stale or mistyped `workspaceId` to `prompts/get`; the server answers -32603 with a correlation id, which tells an agent the server is broken instead of that its input is wrong, so retries and bug reports target the wrong thing.
- Found 2026-12-05 during the MCP SDK 2.4.1 raw-wire comparison (PR #2296 evidence): identical on SDK 2.3.0 and 2.4.1, so pre-existing and independent of the SDK. `AnalyzeDependencies` calls `workspace.GetProjectGraph(workspaceId)` (`RoslynPrompts.cs`, first statement after the caps) with no workspace-not-found mapping.
- Origin: pre-existing. Reach: L1 (any `prompts/get` with a bad id). The get_prompt_text shim path was not compared; row `prompt-shim-json-options-and-type-describer-dedup` is adjacent but is about argument binding.
