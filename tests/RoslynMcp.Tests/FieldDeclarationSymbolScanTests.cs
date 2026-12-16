using Microsoft.CodeAnalysis;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// Field and field-like event declarations declare no symbol themselves: each symbol hangs off a
/// variable declarator. Covers the two consumers that must work per declarator, semantic search
/// and dead-code removal.
/// </summary>
// Apply records into the assembly-shared UndoService and ChangeTracker singletons.
[DoNotParallelize]
[TestClass]
public sealed class FieldDeclarationSymbolScanTests : IsolatedWorkspaceTestBase
{
    private const string ProbeSource = """
        using System;

        namespace SampleLib;

        public class DeclaratorProbe
        {
            private int _unusedCounter, _usedCounter;

            private event EventHandler? UnusedSignal, UsedSignal;

            public int Read()
            {
                _usedCounter = 1;
                UsedSignal?.Invoke(this, EventArgs.Empty);
                return _usedCounter;
            }
        }
        """;

    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    [TestMethod]
    public async Task SemanticSearch_PrivateFields_ReturnsOneEntryPerVariable()
    {
        await using var workspace = await LoadProbeWorkspaceAsync();

        var response = await CodePatternAnalyzer.SemanticSearchAsync(
            workspace.WorkspaceId, "private fields", "SampleLib", 1000, CancellationToken.None);

        var names = response.Results
            .Where(result => result.ContainingType == "DeclaratorProbe")
            .Select(result => result.SymbolName)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        CollectionAssert.AreEqual(new[] { "_unusedCounter", "_usedCounter" }, names);
    }

    [TestMethod]
    public async Task SemanticSearch_FieldLikeEvents_AreMatchedByName()
    {
        await using var workspace = await LoadProbeWorkspaceAsync();

        var response = await CodePatternAnalyzer.SemanticSearchAsync(
            workspace.WorkspaceId, "Signal", "SampleLib", 1000, CancellationToken.None);

        var names = response.Results
            .Where(result => result.SymbolKind == nameof(SymbolKind.Event))
            .Select(result => result.SymbolName)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        CollectionAssert.AreEqual(new[] { "UnusedSignal", "UsedSignal" }, names);
    }

    [TestMethod]
    public async Task RemoveDeadCode_DeadFieldHandle_KeepsTheOtherVariables()
    {
        await using var workspace = await LoadProbeWorkspaceAsync();
        var deadFields = await UnusedCodeAnalyzer.FindDeadFieldsAsync(
            workspace.WorkspaceId,
            new DeadFieldsAnalysisOptions { ProjectFilter = "SampleLib", Limit = 1000 },
            CancellationToken.None);
        var handle = deadFields.Single(field => field.SymbolName == "_unusedCounter").SymbolHandle!;

        var source = await RemoveAndReadProbeAsync(workspace, handle);

        Assert.MatchesRegex(@"private int\s+_usedCounter;", source);
        Assert.IsFalse(source.Contains("_unusedCounter", StringComparison.Ordinal), source);
        await AssertSampleLibCompilesAsync(workspace.WorkspaceId);
    }

    [TestMethod]
    public async Task RemoveDeadCode_EventFieldHandle_KeepsTheOtherVariables()
    {
        await using var workspace = await LoadProbeWorkspaceAsync();
        var compilation = await GetSampleLibCompilationAsync(workspace.WorkspaceId);
        var unused = compilation.GetTypeByMetadataName("SampleLib.DeclaratorProbe")!
            .GetMembers("UnusedSignal")
            .Single();

        var source = await RemoveAndReadProbeAsync(workspace, SymbolHandleSerializer.CreateHandle(unused));

        Assert.MatchesRegex(@"private event EventHandler\?\s+UsedSignal;", source);
        Assert.IsFalse(source.Contains("UnusedSignal", StringComparison.Ordinal), source);
        await AssertSampleLibCompilesAsync(workspace.WorkspaceId);
    }

    private static async Task<IsolatedWorkspaceScope> LoadProbeWorkspaceAsync()
    {
        var workspace = CreateIsolatedWorkspaceCopy();
        await File.WriteAllTextAsync(workspace.GetPath("SampleLib", "DeclaratorProbe.cs"), ProbeSource);
        return await InitializeWithCleanupAsync(
            workspace,
            static async (scope, token) => _ = await scope.LoadAsync(token).ConfigureAwait(false),
            CancellationToken.None);
    }

    private static async Task<string> RemoveAndReadProbeAsync(IsolatedWorkspaceScope workspace, string handle)
    {
        var preview = await DeadCodeService.PreviewRemoveDeadCodeAsync(
            workspace.WorkspaceId, new DeadCodeRemovalDto([handle]), CancellationToken.None);
        var applied = await RefactoringService.ApplyRefactoringAsync(preview.PreviewToken, "test_apply", CancellationToken.None);
        Assert.IsTrue(applied.Success, applied.Error);
        return await File.ReadAllTextAsync(workspace.GetPath("SampleLib", "DeclaratorProbe.cs"));
    }

    private static async Task<Compilation> GetSampleLibCompilationAsync(string workspaceId)
    {
        var project = WorkspaceManager.GetCurrentSolution(workspaceId).Projects.Single(p => p.Name == "SampleLib");
        return (await project.GetCompilationAsync())!;
    }

    private static async Task AssertSampleLibCompilesAsync(string workspaceId)
    {
        var compilation = await GetSampleLibCompilationAsync(workspaceId);
        var errors = compilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error
                && diagnostic.Location.SourceTree?.FilePath.EndsWith("DeclaratorProbe.cs", StringComparison.OrdinalIgnoreCase) == true)
            .ToArray();
        Assert.IsEmpty(errors, string.Join(Environment.NewLine, errors.Select(error => error.ToString())));
    }
}
