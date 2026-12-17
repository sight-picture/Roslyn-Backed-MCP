using System.Text.Json;
using Microsoft.CodeAnalysis;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Host.Stdio.Tools;

namespace RoslynMcp.Tests;

/// <summary>
/// Verifies the unresolved-analyzer-reference-crash fix: an UnresolvedAnalyzerReference in any
/// project must be stripped at workspace_load so SymbolFinder, Compilation.GetDiagnostics, and
/// related Roslyn-internal switches over AnalyzerReference subtypes never throw
/// <c>InvalidOperationException("Unexpected value 'UnresolvedAnalyzerReference'")</c>.
///
/// The 6 tools previously blocked were find_unused_symbols, type_hierarchy, find_implementations,
/// member_hierarchy, impact_analysis, and suggest_refactorings — the test below exercises the
/// load path and verifies the WORKSPACE_UNRESOLVED_ANALYZER warning is surfaced through
/// workspace_status so callers can still see what was stripped.
/// </summary>
[TestClass]
public sealed class UnresolvedAnalyzerReferenceTests : IsolatedWorkspaceTestBase
{
    [ClassInitialize]
    public static void ClassInit(TestContext _)
    {
        InitializeServices();
    }

    [TestMethod]
    public async Task WorkspaceLoad_WithUnresolvedAnalyzerRef_StripsAndWarns()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        UnresolvedAnalyzerReferenceStripperTests.InjectUnresolvedAnalyzerReference(
            workspace.GetPath("SampleLib", "SampleLib.csproj"));

        var workspaceId = await workspace.LoadAsync();

        var status = await WorkspaceManager.GetStatusAsync(workspaceId, CancellationToken.None);
        var warning = status.WorkspaceDiagnostics
            .FirstOrDefault(d => d.Id == "WORKSPACE_UNRESOLVED_ANALYZER");

        Assert.IsNotNull(warning, "Expected a WORKSPACE_UNRESOLVED_ANALYZER warning to surface in workspace_status.");
        Assert.AreEqual("Warning", warning.Severity);
        StringAssert.Contains(warning.Message, "SampleLib");
        StringAssert.Contains(warning.Message, "DefinitelyMissingAnalyzer.dll");

        // Confirm the project's AnalyzerReferences no longer contains an UnresolvedAnalyzerReference
        var solution = WorkspaceManager.GetCurrentSolution(workspaceId);
        var sampleLib = solution.Projects.First(p => p.Name == "SampleLib");
        Assert.IsFalse(
            sampleLib.AnalyzerReferences.Any(r => r is Microsoft.CodeAnalysis.Diagnostics.UnresolvedAnalyzerReference),
            "UnresolvedAnalyzerReference must be stripped from project state after load.");
    }

    [TestMethod]
    public async Task FindUnusedSymbols_OnSolutionWithUnresolvedAnalyzerRef_DoesNotCrash()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        UnresolvedAnalyzerReferenceStripperTests.InjectUnresolvedAnalyzerReference(
            workspace.GetPath("SampleLib", "SampleLib.csproj"));

        var workspaceId = await workspace.LoadAsync();

        // Pre-fix: would throw InvalidOperationException("Unexpected value 'UnresolvedAnalyzerReference'").
        // Post-fix: returns a result list, even if empty.
        var result = await UnusedCodeAnalyzer.FindUnusedSymbolsAsync(
            workspaceId,
            new UnusedSymbolsAnalysisOptions
            {
                Limit = 50,
                ExcludeConventionInvoked = false,
            },
            CancellationToken.None);

        Assert.IsNotNull(result, "find_unused_symbols must return a result list, not throw.");
    }

    [TestMethod]
    public async Task TypeHierarchy_OnSolutionWithUnresolvedAnalyzerRef_DoesNotCrash()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        UnresolvedAnalyzerReferenceStripperTests.InjectUnresolvedAnalyzerReference(
            workspace.GetPath("SampleLib", "SampleLib.csproj"));

        var workspaceId = await workspace.LoadAsync();

        var animalSearch = await SymbolSearchService.SearchSymbolsAsync(
            workspaceId, "IAnimal", projectFilter: null, kindFilter: "Interface", namespaceFilter: null, maxResults: 5, CancellationToken.None);
        var iAnimal = animalSearch.FirstOrDefault();
        Assert.IsNotNull(iAnimal, "Sample fixture must contain IAnimal symbol.");

        var locator = SymbolLocator.ByMetadataName("SampleLib.IAnimal");
        var hierarchy = await SymbolRelationshipService.GetTypeHierarchyAsync(
            workspaceId, locator, CancellationToken.None);

        Assert.IsNotNull(hierarchy, "type_hierarchy must return a result, not throw, when an unresolved analyzer ref is present.");
    }

    [TestMethod]
    public async Task LoadAndReload_DirectAnalyzerReference_PreservesCsprojOnDisk_SurvivesReload_AndReportsNotStale()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var csprojPath = workspace.GetPath("SampleLib", "SampleLib.csproj");
        UnresolvedAnalyzerReferenceStripperTests.InjectUnresolvedAnalyzerReference(csprojPath);

        var backdatedWriteUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(csprojPath, backdatedWriteUtc);
        var baselineWriteUtc = File.GetLastWriteTimeUtc(csprojPath);
        var baselineBytes = await File.ReadAllBytesAsync(csprojPath);

        var server = await GetPathAuthorizedServerAsync();
        string? workspaceId = null;
        try
        {
            var loadJson = await WorkspaceTools.LoadWorkspace(
                server,
                WorkspaceExecutionGate,
                WorkspaceManager,
                WorkspaceWarmService,
                GatedCommandExecutor,
                ValidationOptions,
                workspace.SolutionPath,
                verbose: true,
                autoRestore: false,
                prewarm: false,
                ct: CancellationToken.None);

            using var loadDoc = JsonDocument.Parse(loadJson);
            workspaceId = loadDoc.RootElement.GetProperty("workspaceId").GetString();
            Assert.IsFalse(string.IsNullOrWhiteSpace(workspaceId));
            Assert.IsFalse(loadDoc.RootElement.GetProperty("isStale").GetBoolean());
            AssertHasUnresolvedAnalyzerDiagnostic(loadDoc.RootElement);

            CollectionAssert.AreEqual(
                baselineBytes,
                await File.ReadAllBytesAsync(csprojPath),
                "LoadWorkspace must not delete <Analyzer> from csproj on disk.");
            Assert.AreEqual(
                baselineWriteUtc,
                File.GetLastWriteTimeUtc(csprojPath),
                "LoadWorkspace must not update csproj LastWriteTimeUtc on disk.");

            var reloadJson = await WorkspaceTools.ReloadWorkspace(
                WorkspaceExecutionGate,
                WorkspaceManager,
                GatedCommandExecutor,
                ValidationOptions,
                workspaceId,
                autoRestore: false,
                verbose: true,
                ct: CancellationToken.None);

            using var reloadDoc = JsonDocument.Parse(reloadJson);
            Assert.IsFalse(reloadDoc.RootElement.GetProperty("isStale").GetBoolean());
            AssertHasUnresolvedAnalyzerDiagnostic(reloadDoc.RootElement);

            CollectionAssert.AreEqual(
                baselineBytes,
                await File.ReadAllBytesAsync(csprojPath),
                "ReloadWorkspace must not modify csproj bytes on disk.");
            Assert.AreEqual(
                baselineWriteUtc,
                File.GetLastWriteTimeUtc(csprojPath),
                "ReloadWorkspace must not update csproj LastWriteTimeUtc on disk.");

            var compileJson = await CompileCheckTools.CompileCheck(
                WorkspaceExecutionGate,
                CompileCheckService,
                workspaceId,
                projectName: null,
                emitValidation: false,
                severity: null,
                file: null,
                files: null,
                offset: 0,
                limit: 50,
                workspaceManager: WorkspaceManager,
                ct: CancellationToken.None);

            using var compileDoc = JsonDocument.Parse(compileJson);
            Assert.AreEqual("analyzer-limited", compileDoc.RootElement.GetProperty("readiness").GetString());
            AssertNoCs8032Diagnostics(compileDoc.RootElement);
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(workspaceId))
            {
                WorkspaceManager.Close(workspaceId);
            }
        }
    }

    [TestMethod]
    public async Task LoadAndReload_AnalyzerProjectReference_PreservesCsprojOnDisk_AndReportsNotStale()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var sampleAppCsprojPath = workspace.GetPath("SampleApp", "SampleApp.csproj");
        InjectUnresolvedAnalyzerProjectReference(sampleAppCsprojPath);

        var backdatedWriteUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(sampleAppCsprojPath, backdatedWriteUtc);
        var baselineWriteUtc = File.GetLastWriteTimeUtc(sampleAppCsprojPath);
        var baselineBytes = await File.ReadAllBytesAsync(sampleAppCsprojPath);

        var server = await GetPathAuthorizedServerAsync();
        string? workspaceId = null;
        try
        {
            var loadJson = await WorkspaceTools.LoadWorkspace(
                server,
                WorkspaceExecutionGate,
                WorkspaceManager,
                WorkspaceWarmService,
                GatedCommandExecutor,
                ValidationOptions,
                workspace.SolutionPath,
                verbose: true,
                autoRestore: false,
                prewarm: false,
                ct: CancellationToken.None);

            using var loadDoc = JsonDocument.Parse(loadJson);
            workspaceId = loadDoc.RootElement.GetProperty("workspaceId").GetString();
            Assert.IsFalse(string.IsNullOrWhiteSpace(workspaceId));
            Assert.IsFalse(loadDoc.RootElement.GetProperty("isStale").GetBoolean());
            Assert.IsFalse(loadDoc.RootElement.GetProperty("restoreRequired").GetBoolean());
            AssertHasUnresolvedAnalyzerDiagnostic(loadDoc.RootElement);

            CollectionAssert.AreEqual(
                baselineBytes,
                await File.ReadAllBytesAsync(sampleAppCsprojPath),
                "LoadWorkspace must not rewrite csproj bytes for OutputItemType=Analyzer ProjectReference.");
            Assert.AreEqual(
                baselineWriteUtc,
                File.GetLastWriteTimeUtc(sampleAppCsprojPath),
                "LoadWorkspace must not update csproj LastWriteTimeUtc for OutputItemType=Analyzer ProjectReference.");

            var reloadJson = await WorkspaceTools.ReloadWorkspace(
                WorkspaceExecutionGate,
                WorkspaceManager,
                GatedCommandExecutor,
                ValidationOptions,
                workspaceId,
                autoRestore: false,
                verbose: true,
                ct: CancellationToken.None);

            using var reloadDoc = JsonDocument.Parse(reloadJson);
            Assert.IsFalse(reloadDoc.RootElement.GetProperty("isStale").GetBoolean(),
                "ReloadWorkspace must report isStale=false when stripping unresolved analyzer references.");
            AssertHasUnresolvedAnalyzerDiagnostic(reloadDoc.RootElement);

            CollectionAssert.AreEqual(
                baselineBytes,
                await File.ReadAllBytesAsync(sampleAppCsprojPath),
                "ReloadWorkspace must not rewrite csproj bytes for OutputItemType=Analyzer ProjectReference.");
            Assert.AreEqual(
                baselineWriteUtc,
                File.GetLastWriteTimeUtc(sampleAppCsprojPath),
                "ReloadWorkspace must not update csproj LastWriteTimeUtc for OutputItemType=Analyzer ProjectReference.");

            var compileJson = await CompileCheckTools.CompileCheck(
                WorkspaceExecutionGate,
                CompileCheckService,
                workspaceId,
                projectName: null,
                emitValidation: false,
                severity: null,
                file: null,
                files: null,
                offset: 0,
                limit: 50,
                workspaceManager: WorkspaceManager,
                ct: CancellationToken.None);

            using var compileDoc = JsonDocument.Parse(compileJson);
            Assert.AreEqual("analyzer-limited", compileDoc.RootElement.GetProperty("readiness").GetString());
            AssertNoCs8032Diagnostics(compileDoc.RootElement);

            var statusAfter = await WorkspaceManager.GetStatusAsync(workspaceId, CancellationToken.None);
            Assert.IsFalse(statusAfter.IsStale, "WorkspaceManager status must remain isStale=false after reload and compile_check.");
            Assert.IsFalse(FileWatcher.IsStale(workspaceId), "FileWatcher must remain non-stale after reload and compile_check.");
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(workspaceId))
            {
                WorkspaceManager.Close(workspaceId);
            }
        }
    }

    private static void AssertHasUnresolvedAnalyzerDiagnostic(JsonElement root)
    {
        var diagnostics = root.GetProperty("workspaceDiagnostics").EnumerateArray();
        Assert.IsTrue(
            diagnostics.Any(d => d.GetProperty("id").GetString() == "WORKSPACE_UNRESOLVED_ANALYZER"),
            "Expected WORKSPACE_UNRESOLVED_ANALYZER in workspaceDiagnostics.");
    }

    private static void AssertNoCs8032Diagnostics(JsonElement compileRoot)
    {
        if (!compileRoot.TryGetProperty("diagnostics", out var diagnostics))
        {
            return;
        }

        Assert.IsFalse(
            diagnostics.EnumerateArray().Any(d => d.GetProperty("id").GetString() == "CS8032"),
            "compile_check must not emit CS8032 after stripping unresolved analyzer references.");
    }

    private static void InjectUnresolvedAnalyzerProjectReference(string csprojPath)
    {
        var content = File.ReadAllText(csprojPath);
        var snippet = """
              <ItemGroup>
                <ProjectReference Include="..\SampleLib\SampleLib.csproj" OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
              </ItemGroup>
            </Project>
            """;

        var newContent = content.Replace("</Project>", snippet);
        File.WriteAllText(csprojPath, newContent);
    }
}
