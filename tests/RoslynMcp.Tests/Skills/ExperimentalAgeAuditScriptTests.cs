using Microsoft.VisualStudio.TestTools.UnitTesting;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests.Skills;

/// <summary>
/// eternal-experimental-age-audit: behavior tests for `eng/audit-experimental-age.ps1`.
///
/// The script walks `ServerSurfaceCatalog.*.cs` partials, extracts experimental-tier
/// factory call lines, runs `git blame` on each to compute age, and emits a Markdown
/// table for entries older than `$ThresholdDays` days (default 180).
///
/// Strategy: all tests run the script against an ISOLATED temp directory — never the
/// real Code-Repo tree. To avoid a live git-blame dependency (which requires committed
/// history), tests use `-ThresholdDays 0` so the age check passes for any entry whose
/// blame timestamp is readable. Tests that specifically probe the table format seed a
/// real git repo in the temp directory so blame returns valid output.
/// </summary>
[TestClass]
public sealed class ExperimentalAgeAuditScriptTests
{
    private string _tempDir = string.Empty;

    [TestInitialize]
    public void TestInitialize()
    {
        _tempDir = Path.Combine(TestTempRoot.Current, "ExperimentalAgeAudit", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [TestCleanup]
    public void TestCleanup()
    {
        if (!Directory.Exists(_tempDir)) return;
        // .git directories may contain readonly files on Windows; clear attributes before delete.
        foreach (var file in Directory.EnumerateFiles(_tempDir, "*", SearchOption.AllDirectories))
        {
            try { File.SetAttributes(file, FileAttributes.Normal); } catch { /* best effort */ }
        }
        TestFixtureFileSystem.DeleteDirectoryIfExists(_tempDir);
    }

    [TestMethod]
    public void Script_FileExistsAtDocumentedPath()
    {
        var scriptPath = ResolveScriptPath();
        Assert.IsTrue(
            File.Exists(scriptPath),
            $"audit-experimental-age.ps1 was not found at '{scriptPath}'. " +
            "publish-preflight Step 8.5 references this exact path; without the file the docs ship dead links.");
    }

    [TestMethod]
    public async Task Script_NoEntriesFound_EmitsNoEntriesMessage()
    {
        // Catalog dir with a file that has NO experimental entries.
        var catalogDir = CreateCatalogDir();
        File.WriteAllText(
            Path.Combine(catalogDir, "ServerSurfaceCatalog.Empty.cs"),
            "// No experimental entries here.\n");

        var result = await RunScriptAsync(repoRoot: _tempDir, thresholdDays: 0);

        Assert.AreEqual(0, result.ExitCode, $"Script exited non-zero: stderr={result.StdErr}");
        Assert.IsTrue(
            result.StdOut.Contains("No experimental entries found", StringComparison.OrdinalIgnoreCase),
            $"Expected 'no entries' message when catalog has no experimental entries. stdout: {result.StdOut}");
    }

    [TestMethod]
    public async Task Script_ExperimentalEntryPresent_WithThresholdZeroAndRealGit_EmitsEntryInTable()
    {
        // Seed a minimal git repo in _tempDir so git blame can return real output.
        await InitGitRepoAsync(_tempDir);

        var catalogDir = CreateCatalogDir();
        var catalogFile = Path.Combine(catalogDir, "ServerSurfaceCatalog.Test.cs");

        // Write a catalog partial with one experimental Tool entry.
        var content = "namespace X; public static partial class ServerSurfaceCatalog {\n" +
                      "    static object[] Tools = { Tool(\"test_audit_tool\", \"tools\", \"experimental\", true, false, \"desc\") };\n" +
                      "}\n";
        File.WriteAllText(catalogFile, content);
        await CommitFileAsync(_tempDir, catalogFile, "add test catalog entry");

        // ThresholdDays=0 means emit ALL entries regardless of age.
        var result = await RunScriptAsync(repoRoot: _tempDir, thresholdDays: 0);

        Assert.AreEqual(0, result.ExitCode, $"Script exited non-zero: stderr={result.StdErr}");
        Assert.IsTrue(
            result.StdOut.Contains("test_audit_tool", StringComparison.Ordinal),
            $"Expected 'test_audit_tool' in output table. stdout:\n{result.StdOut}");
        Assert.IsTrue(
            result.StdOut.Contains("Experimental-Tier Age Audit", StringComparison.OrdinalIgnoreCase),
            $"Expected table header in output. stdout:\n{result.StdOut}");
    }

    [TestMethod]
    public async Task Script_MultipleKinds_AllAppearInTableWithThresholdZero()
    {
        await InitGitRepoAsync(_tempDir);
        var catalogDir = CreateCatalogDir();

        // Seed one Tool, one Resource, one Prompt — all experimental.
        var content =
            "namespace X; public static partial class ServerSurfaceCatalog {\n" +
            "    static object a = Tool(\"my_tool\", \"tools\", \"experimental\", true, false, \"t\");\n" +
            "    static object b = Resource(\"my_resource\", \"resources\", \"experimental\", true, false, \"r\");\n" +
            "    static object c = Prompt(\"my_prompt\", \"prompts\", \"experimental\", true, false, \"p\");\n" +
            "}\n";
        var catalogFile = Path.Combine(catalogDir, "ServerSurfaceCatalog.Multi.cs");
        File.WriteAllText(catalogFile, content);
        await CommitFileAsync(_tempDir, catalogFile, "add multi-kind catalog entries");

        var result = await RunScriptAsync(repoRoot: _tempDir, thresholdDays: 0);

        Assert.AreEqual(0, result.ExitCode, $"Script exited non-zero: stderr={result.StdErr}");
        Assert.IsTrue(result.StdOut.Contains("my_tool", StringComparison.Ordinal),
            $"Expected 'my_tool' in output. stdout:\n{result.StdOut}");
        Assert.IsTrue(result.StdOut.Contains("my_resource", StringComparison.Ordinal),
            $"Expected 'my_resource' in output. stdout:\n{result.StdOut}");
        Assert.IsTrue(result.StdOut.Contains("my_prompt", StringComparison.Ordinal),
            $"Expected 'my_prompt' in output. stdout:\n{result.StdOut}");
    }

    [TestMethod]
    public async Task Script_HighThreshold_SkipsRecentEntries()
    {
        await InitGitRepoAsync(_tempDir);
        var catalogDir = CreateCatalogDir();

        var catalogFile = Path.Combine(catalogDir, "ServerSurfaceCatalog.Recent.cs");
        File.WriteAllText(
            catalogFile,
            "namespace X; public static partial class S {\n" +
            "    static object x = Tool(\"recent_tool\", \"tools\", \"experimental\", true, false, \"d\");\n" +
            "}\n");
        await CommitFileAsync(_tempDir, catalogFile, "add recent tool");

        // ThresholdDays=9999 — a brand-new commit will NEVER be this old.
        var result = await RunScriptAsync(repoRoot: _tempDir, thresholdDays: 9999);

        Assert.AreEqual(0, result.ExitCode, $"Script exited non-zero: stderr={result.StdErr}");
        Assert.IsFalse(
            result.StdOut.Contains("recent_tool", StringComparison.Ordinal),
            $"Expected 'recent_tool' NOT to appear when threshold is 9999 days. stdout:\n{result.StdOut}");
    }

    // ---------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------

    private static string ResolveScriptPath()
    {
        var repoRoot = TestFixtureFileSystem.FindRepositoryRoot();
        return Path.Combine(repoRoot, "eng", "audit-experimental-age.ps1");
    }

    private string CreateCatalogDir()
    {
        var dir = Path.Combine(_tempDir, "src", "RoslynMcp.Host.Stdio", "Catalog");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static async Task InitGitRepoAsync(string dir)
    {
        await RunGitAsync(dir, "init", "-b", "main");
        await RunGitAsync(dir, "config", "user.email", "test@test.local");
        await RunGitAsync(dir, "config", "user.name", "Test");
        await RunGitAsync(dir, "config", "commit.gpgsign", "false");
        // Create an initial commit so HEAD exists.
        var readme = Path.Combine(dir, "README.md");
        File.WriteAllText(readme, "test");
        await RunGitAsync(dir, "add", "README.md");
        await RunGitAsync(dir, "commit", "-m", "init");
    }

    private static async Task CommitFileAsync(string repoDir, string absoluteFilePath, string message)
    {
        // Stage using relative path from repo root.
        var relPath = Path.GetRelativePath(repoDir, absoluteFilePath).Replace('\\', '/');
        await RunGitAsync(repoDir, "add", relPath);
        await RunGitAsync(repoDir, "commit", "-m", message);
    }

    private static async Task RunGitAsync(string workDir, params string[] args)
    {
        var result = await PwshScriptRunner.RunExecutableAsync(
            "git",
            args,
            environment: null,
            workingDirectory: workDir,
            timeout: TimeSpan.FromSeconds(30),
            description: $"git {string.Join(' ', args)}");
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"git {string.Join(' ', args)} exited {result.ExitCode}. stdout=[{result.StdOut}] stderr=[{result.StdErr}]");
        }
    }

    private Task<PwshScriptResult> RunScriptAsync(string repoRoot, int thresholdDays)
    {
        var scriptPath = ResolveScriptPath();
        return PwshScriptRunner.RunAsync(
            [
                "-NoProfile",
                "-NonInteractive",
                "-File", scriptPath,
                "-RepoRoot", repoRoot,
                "-ThresholdDays", thresholdDays.ToString()
            ],
            timeout: TimeSpan.FromSeconds(60),
            description: "pwsh audit-experimental-age.ps1");
    }
}
