using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RoslynMcp.Tests.Skills;

/// <summary>
/// Static contract tests for the audit-phase-runner handoff.
///
/// After the unify-audit-prompt-single-source refactor (PR #633), the canonical audit prompt is
/// `skills/mcp-server-surface-test/prompts/full.md` (shipped), and its Phase 0.5 is the source of
/// truth for the dispatch plan that hands the runner-accepted read-side phases to `audit-phase-runner`
/// subagents while keeping Phase 6 + every preview/apply chain in the orchestrator's context.
///
/// The runtime subagent boundary is client-host behavior, not something the MSTest suite can
/// execute directly. These tests pin the file contracts that make the handoff reviewable.
/// </summary>
[TestClass]
public sealed class AuditPhaseRunnerHandoffTests
{
    [TestMethod]
    public void Runner_FileExists_WithStructuredSummaryContract()
    {
        var runner = File.ReadAllText(ResolveRunnerPath());

        StringAssert.Contains(runner, "## Audit Phase Runner Summary");
        StringAssert.Contains(runner, "| Phase | Phase <n> - <name> |");
        StringAssert.Contains(runner, "| Tool calls |");
        StringAssert.Contains(runner, "| Result counts |");
        StringAssert.Contains(runner, "| Anomalies |");
        StringAssert.Contains(runner, "No raw logs.");
    }

    [TestMethod]
    public void Prompt_DispatchesViaAuditPhaseRunner()
    {
        // Phase 0.5 hands read-side phases to the runner so their output stays out of the orchestrator's context.
        var prompt = File.ReadAllText(ResolveFullPromptPath());

        StringAssert.Contains(prompt, "audit-phase-runner");
        StringAssert.Contains(prompt, "Phase 0.5: Subagent dispatch plan");
        StringAssert.Contains(prompt, "Runner dispatches");
    }

    [TestMethod]
    public void Prompt_KeepsPhase6AndOrchestratorOwnedPhasesInline()
    {
        // Phase 6 (write-mode applies to disposable worktree) and its setup/teardown are explicitly
        // orchestrator-owned — a crashed subagent must not leak the worktree, so the try/finally
        // discipline lives in a single surviving caller.
        var prompt = File.ReadAllText(ResolveFullPromptPath());

        StringAssert.Contains(prompt, "Orchestrator-owned phases");
        StringAssert.Contains(prompt, "Phase 6 **setup**");
        StringAssert.Contains(prompt, "teardown");
        StringAssert.Contains(prompt, "try/finally");
    }

    [TestMethod]
    public void Runner_ForbidsMutationApplyAndGitActions()
    {
        var runner = File.ReadAllText(ResolveRunnerPath());

        StringAssert.Contains(runner, "Do not call any `*_apply`, `apply_*`, file-write, git-mutation, PR, or merge command.");
        StringAssert.Contains(runner, "Phase 6 refactoring and any preview/apply chain are forbidden");
    }

    [TestMethod]
    public void PromptDispatches_MatchRunnerAllowedPhasesExactly()
    {
        // Guards surface-test-prompt-drift-and-apply-dispatch: the prompt dispatched Phase 6 and other
        // phases the runner refuses. Both prompt surfaces must dispatch exactly the runner's allowed
        // `phase` values, one call each, under the same RD ids.
        var allowed = RunnerAllowedPhases();
        var setup = ParseDispatches(
            Slice(File.ReadAllText(ResolveSetupPromptPath()), "**Runner dispatches", "**Dispatch contract"), SetupDispatchRow);
        var full = ParseDispatches(
            Slice(File.ReadAllText(ResolveFullPromptPath()), "### Phase 0.5", "### Phase 1:"), FullDispatchItem);

        CollectionAssert.AreEquivalent(new[] { "1", "2", "3", "4", "8", "8b" }, allowed.ToList(),
            "the runner's allowed phase list changed: re-derive which phases the prompts may dispatch");
        CollectionAssert.AreEquivalent(allowed, setup.Select(d => d.Phase).ToList(),
            "setup-and-analysis.md runner dispatch phases differ from the runner's allowed phases");
        CollectionAssert.AreEquivalent(setup.Select(d => $"{d.Id}={d.Phase}").ToList(), full.Select(d => $"{d.Id}={d.Phase}").ToList(),
            "full.md Phase 0.5 dispatch list differs from the setup-and-analysis.md runner dispatch table");
    }

    [TestMethod]
    public void DispatchTable_KeepsWorkspaceLifecycleAndWriterProbesInline()
    {
        // Phase 8 step 1 reloads the workspace and 8b.3-8b.6 apply, write or close the workspace:
        // the runner forbids all of them, so the table must leave them with the orchestrator.
        var table = Slice(File.ReadAllText(ResolveSetupPromptPath()), "**Runner dispatches", "**Dispatch contract");
        StringAssert.Contains(DispatchRow(table, "8"), "`workspace_reload`");
        foreach (var step in new[] { "8b.3", "8b.4", "8b.5", "8b.6" })
        {
            StringAssert.Contains(DispatchRow(table, "8b"), step);
        }
    }

    [TestMethod]
    public void DispatchContract_NamesEveryRunnerInput()
    {
        var brief = Slice(File.ReadAllText(ResolveSetupPromptPath()), "**Dispatch contract", "data passthrough");
        foreach (var input in RunnerInputs())
        {
            StringAssert.Contains(brief, $"`{input}`", $"dispatch contract omits runner input `{input}`");
        }
    }

    private static readonly Regex SetupDispatchRow = new(@"^\| (RD\d+) \| `([^`]+)` \|", RegexOptions.Multiline);
    private static readonly Regex FullDispatchItem = new(@"^- \*\*(RD\d+)\*\* — runner `phase` `([^`]+)`", RegexOptions.Multiline);

    private static List<(string Id, string Phase)> ParseDispatches(string section, Regex pattern)
    {
        var dispatches = pattern.Matches(section).Select(m => (m.Groups[1].Value, m.Groups[2].Value)).ToList();
        Assert.IsTrue(dispatches.Count > 0, $"no runner dispatches matched {pattern}");
        Assert.AreEqual(dispatches.Count, dispatches.Select(d => d.Item1).Distinct().Count(), "duplicate dispatch id");
        return dispatches;
    }

    private static string DispatchRow(string table, string phase)
    {
        var rows = Regex.Matches(table, $@"^\| RD\d+ \| `{Regex.Escape(phase)}` \|.*$", RegexOptions.Multiline);
        Assert.AreEqual(1, rows.Count, $"expected one dispatch row for phase {phase}");
        return rows[0].Value;
    }

    private static List<string> RunnerAllowedPhases()
    {
        var bullet = Regex.Match(File.ReadAllText(ResolveRunnerPath()), @"^- `phase` — one of (?<list>.+)$", RegexOptions.Multiline);
        Assert.IsTrue(bullet.Success, "runner Input Contract has no `phase` bullet");
        var phases = Regex.Matches(bullet.Groups["list"].Value, "`([^`]+)`").Select(m => m.Groups[1].Value).ToList();
        Assert.IsTrue(phases.Count > 0, "runner `phase` bullet lists no phases");
        return phases;
    }

    private static List<string> RunnerInputs()
    {
        var contract = Slice(File.ReadAllText(ResolveRunnerPath()), "## Input Contract", "## Allowed Phases");
        var inputs = Regex.Matches(contract, @"^- `([A-Za-z]+)` —", RegexOptions.Multiline).Select(m => m.Groups[1].Value).ToList();
        Assert.IsTrue(inputs.Count > 0, "runner Input Contract lists no inputs");
        return inputs;
    }

    private static string Slice(string text, string startMarker, string endMarker)
    {
        var start = text.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.IsTrue(start >= 0, $"marker not found: {startMarker}");
        Assert.AreEqual(start, text.LastIndexOf(startMarker, StringComparison.Ordinal), $"marker not unique: {startMarker}");
        var end = text.IndexOf(endMarker, start + startMarker.Length, StringComparison.Ordinal);
        Assert.IsTrue(end > start, $"marker not found after {startMarker}: {endMarker}");
        Assert.AreEqual(end, text.LastIndexOf(endMarker, StringComparison.Ordinal), $"marker not unique: {endMarker}");
        return text[start..end];
    }

    private static string ResolveSetupPromptPath()
    {
        var repoRoot = TestFixtureFileSystem.FindRepositoryRoot();
        return Path.Combine(repoRoot, "skills", "mcp-server-surface-test", "prompts", "phases", "setup-and-analysis.md");
    }

    [TestMethod]
    public void Runner_IsShippedInPluginPackage()
    {
        // The runner agent only reaches the plugin cache when the package allowlist includes
        // agents/** AND plugin.json registers the agent file; the skill dispatches to it
        // by its plugin-namespaced name.
        var repoRoot = TestFixtureFileSystem.FindRepositoryRoot();
        var allowlist = File.ReadAllLines(Path.Combine(repoRoot, ".claude-plugin", "package-allowlist.txt"))
            .Select(line => line.Trim())
            .ToArray();
        CollectionAssert.Contains(allowlist, "agents/**");

        var pluginManifest = File.ReadAllText(Path.Combine(repoRoot, ".claude-plugin", "plugin.json"));
        StringAssert.Contains(pluginManifest, "./agents/audit-phase-runner.md");

        var skill = File.ReadAllText(Path.Combine(repoRoot, "skills", "mcp-server-surface-test", "SKILL.md"));
        StringAssert.Contains(skill, "roslyn-mcp:audit-phase-runner");
        StringAssert.Contains(File.ReadAllText(ResolveFullPromptPath()), "roslyn-mcp:audit-phase-runner");
    }

    private static string ResolveRunnerPath()
    {
        var repoRoot = TestFixtureFileSystem.FindRepositoryRoot();
        return Path.Combine(repoRoot, "agents", "audit-phase-runner.md");
    }

    private static string ResolveFullPromptPath()
    {
        var repoRoot = TestFixtureFileSystem.FindRepositoryRoot();
        return Path.Combine(repoRoot, "skills", "mcp-server-surface-test", "prompts", "full.md");
    }
}
