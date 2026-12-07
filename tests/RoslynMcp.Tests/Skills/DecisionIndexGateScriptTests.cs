using System.Text.Json;
using RoslynMcp.Tests.Helpers;
using RoslynMcp.Tests.Support;

namespace RoslynMcp.Tests.Skills;

[TestClass]
[TestCategory("Process")]
public sealed class DecisionIndexGateScriptTests
{
    private const string DecisionReadme = """
        # Decisions

        | File | Purpose | Status |
        |------|---------|--------|
        | [0001](0001-fake.md) | Fixture ADR | Accepted |
        """;

    [TestInitialize]
    public Task TestInitializeAsync() => GitFixtureRunner.RequireAvailableAsync();

    [TestMethod]
    public async Task DecisionIndex_ValidFixture_HasNoIssuesAsync()
    {
        var repoRoot = await CreateBaselineRepoAsync();
        try
        {
            var issues = await RunDecisionIndexAsync(repoRoot);
            Assert.IsEmpty(issues);
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(repoRoot);
        }
    }

    [TestMethod]
    public async Task DecisionIndex_UnindexedShippedAdr_IsReportedAsync()
    {
        var repoRoot = await CreateBaselineRepoAsync();
        try
        {
            var adrPath = Path.Combine(repoRoot, "docs", "decisions", "0002-other.md");
            await File.WriteAllTextAsync(adrPath, "# Other fixture ADR\n");
            await GitFixtureRunner.RunGitAsync(repoRoot, "add", "docs/decisions/0002-other.md");

            var issues = await RunDecisionIndexAsync(repoRoot);
            Assert.IsGreaterThanOrEqualTo(1, issues.Length);
            Assert.IsTrue(issues.Any(issue => issue.Contains("0002", StringComparison.Ordinal)),
                string.Join(Environment.NewLine, issues));
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(repoRoot);
        }
    }

    [TestMethod]
    public async Task DecisionIndex_DuplicateIndexEntry_IsReportedAsync()
    {
        var repoRoot = await CreateBaselineRepoAsync();
        try
        {
            var readmePath = Path.Combine(repoRoot, "docs", "decisions", "README.md");
            await File.WriteAllTextAsync(
                readmePath,
                DecisionReadme + Environment.NewLine + "| [0001](0001-fake.md) | Duplicate row | Accepted |" + Environment.NewLine);
            await GitFixtureRunner.RunGitAsync(repoRoot, "add", "docs/decisions/README.md");

            var issues = await RunDecisionIndexAsync(repoRoot);
            Assert.IsGreaterThanOrEqualTo(1, issues.Length);
            Assert.IsTrue(issues.Any(issue => issue.Contains("duplicate", StringComparison.OrdinalIgnoreCase)),
                string.Join(Environment.NewLine, issues));
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(repoRoot);
        }
    }

    private static async Task<string> CreateBaselineRepoAsync()
    {
        var repoRoot = Path.Combine(TestTempRoot.Current, nameof(DecisionIndexGateScriptTests), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(repoRoot, "docs", "decisions"));
        await GitFixtureRunner.InitializeRepositoryAsync(repoRoot);
        await File.WriteAllTextAsync(Path.Combine(repoRoot, "docs", "decisions", "README.md"), DecisionReadme);
        await File.WriteAllTextAsync(Path.Combine(repoRoot, "docs", "decisions", "0001-fake.md"), "# Fixture ADR\n");
        await GitFixtureRunner.RunGitAsync(repoRoot, "add", "docs/decisions/README.md", "docs/decisions/0001-fake.md");
        await GitFixtureRunner.RunGitAsync(repoRoot, "commit", "-q", "-m", "seed decision index fixture");
        return repoRoot;
    }

    private static async Task<string[]> RunDecisionIndexAsync(string repoRoot)
    {
        var driver = Path.Combine(repoRoot, "probe.ps1");
        var contract = Path.Combine(TestFixtureFileSystem.FindRepositoryRoot(), "eng", "decision-index-validation.ps1");
        await File.WriteAllTextAsync(
            driver,
            """
            $ErrorActionPreference = 'Stop'
            . $args[0]
            $result = @(Get-DecisionIndexIssue -RepoRoot $args[1])
            ConvertTo-Json -InputObject $result -Compress
            """);
        var result = await PwshScriptRunner.RunAsync(
            ["-NoProfile", "-NonInteractive", "-File", driver, contract, repoRoot],
            workingDirectory: repoRoot,
            timeout: TimeSpan.FromSeconds(30),
            description: "decision index validation contract");
        Assert.AreEqual(0, result.ExitCode, result.AllOutput);
        return JsonSerializer.Deserialize<string[]>(result.StdOut) ?? [];
    }
}
