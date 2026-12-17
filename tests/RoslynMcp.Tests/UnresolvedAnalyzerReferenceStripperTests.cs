using System.Collections.Concurrent;
using System.Linq;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcp.Core.Models;
using RoslynMcp.Roslyn;
using RoslynMcp.Roslyn.Services;

namespace RoslynMcp.Tests;

/// <summary>
/// Unit coverage for <see cref="UnresolvedAnalyzerReferenceStripper"/> — extracted from
/// <see cref="WorkspaceManager"/> by workspace-manager-decompose-restore-and-analyzer-
/// subsystems as a zero-external-caller, purely code-moved collaborator. Opens a raw
/// <see cref="Microsoft.CodeAnalysis.MSBuild.MSBuildWorkspace"/> directly via
/// <see cref="WorkspaceSessionLoader"/> (bypassing <c>WorkspaceManager.LoadIntoSessionAsync</c>,
/// which would strip the reference automatically) so the stripper's own strip-count and
/// diagnostic-emission behavior can be exercised in isolation.
/// </summary>
// donotparallelize-audit-wave-32: [DoNotParallelize] removed. Each test opens its own
// GUID-unique SampleSolution copy under TestTempRoot.Current through a private MSBuildWorkspace
// (WorkspaceSessionLoader), never through WorkspaceManager, so no shared session, slot or cache
// is touched. The csproj injection writes only that copy, StripAsync mutates only in-memory Workspace state, the
// analyzer shadow lease is rooted at a per-lease GUID directory, the diagnostics queue is
// test-local, and MsBuildInitializer is a lock-guarded one-time registration. Validated by a
// bounded repeated (3x) concurrent run alongside its wave-32 siblings and parallel-enabled
// workspace-loading classes, green every time.
[TestClass]
public sealed class UnresolvedAnalyzerReferenceStripperTests : IsolatedWorkspaceTestBase
{
    [ClassInitialize]
    public static void ClassInit(TestContext _)
    {
        InitializeServices();
    }

    [TestMethod]
    public async Task StripAsync_RemovesUnresolvedReferences_AndEmitsDiagnostic()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var csprojPath = workspace.GetPath("SampleLib", "SampleLib.csproj");
        InjectUnresolvedAnalyzerReference(csprojPath);

        MsBuildInitializer.EnsureInitialized();
        var loader = new WorkspaceSessionLoader();
        var diagnosticsSink = new WorkspaceDiagnosticsSink(200);
        var (msbuildWorkspace, analyzerLease) = await loader.CreateAndOpenAsync(
            "test-workspace-unresolved",
            workspace.SolutionPath,
            globalProperties: null,
            diagnosticsSink,
            NullLogger.Instance,
            CancellationToken.None);
        using var _ = msbuildWorkspace;
        using var __ = analyzerLease;

        var sampleLibBefore = msbuildWorkspace.CurrentSolution.Projects.First(p => p.Name == "SampleLib");
        Assert.IsTrue(
            sampleLibBefore.AnalyzerReferences.OfType<UnresolvedAnalyzerReference>().Any(),
            "Fixture setup must produce an UnresolvedAnalyzerReference before stripping.");

        var backdatedWriteUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(csprojPath, backdatedWriteUtc);
        var baselineWriteUtc = File.GetLastWriteTimeUtc(csprojPath);
        var baselineBytes = await File.ReadAllBytesAsync(csprojPath);

        var diagnosticsQueue = new ConcurrentQueue<DiagnosticDto>();
        var stripper = new UnresolvedAnalyzerReferenceStripper();

        await stripper.StripAsync(
            "test-workspace-unresolved",
            msbuildWorkspace,
            diagnosticsQueue,
            maxDiagnosticsPerWorkspace: 200,
            NullLogger.Instance,
            CancellationToken.None);

        CollectionAssert.AreEqual(
            baselineBytes,
            await File.ReadAllBytesAsync(csprojPath),
            "StripAsync must not rewrite project file bytes on disk.");
        Assert.AreEqual(
            baselineWriteUtc,
            File.GetLastWriteTimeUtc(csprojPath),
            "StripAsync must not update project file LastWriteTimeUtc on disk.");

        var sampleLibAfter = msbuildWorkspace.CurrentSolution.Projects.First(p => p.Name == "SampleLib");
        Assert.IsFalse(
            sampleLibAfter.AnalyzerReferences.OfType<UnresolvedAnalyzerReference>().Any(),
            "UnresolvedAnalyzerReference must be stripped from project state after StripAsync.");

        Assert.AreEqual(1, diagnosticsQueue.Count);
        Assert.IsTrue(diagnosticsQueue.TryPeek(out var dto));
        Assert.AreEqual("WORKSPACE_UNRESOLVED_ANALYZER", dto!.Id);
        Assert.AreEqual("Warning", dto.Severity);
        StringAssert.Contains(dto.Message, "SampleLib");
        StringAssert.Contains(dto.Message, "Run `dotnet build`");
        Assert.IsFalse(dto.Message.Contains("package path", StringComparison.Ordinal));
        Assert.IsNull(dto.Location,
            "A project-only diagnostic has no complete source span and must not fabricate a nested location.");
    }

    [TestMethod]
    public async Task StripAsync_NoUnresolvedReferences_IsNoOp()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        MsBuildInitializer.EnsureInitialized();
        var loader = new WorkspaceSessionLoader();
        var diagnosticsSink = new WorkspaceDiagnosticsSink(200);
        var (msbuildWorkspace, analyzerLease) = await loader.CreateAndOpenAsync(
            "test-workspace-clean",
            workspace.SolutionPath,
            globalProperties: null,
            diagnosticsSink,
            NullLogger.Instance,
            CancellationToken.None);
        using var _ = msbuildWorkspace;
        using var __ = analyzerLease;

        var diagnosticsQueue = new ConcurrentQueue<DiagnosticDto>();
        var stripper = new UnresolvedAnalyzerReferenceStripper();

        await stripper.StripAsync(
            "test-workspace-clean",
            msbuildWorkspace,
            diagnosticsQueue,
            maxDiagnosticsPerWorkspace: 200,
            NullLogger.Instance,
            CancellationToken.None);

        Assert.AreEqual(0, diagnosticsQueue.Count);
    }

    [TestMethod]
    public async Task StripAsync_NullInMemoryRemovalDelegate_ThrowsFailClosedWithoutMutatingCsproj()
    {
        Assert.IsNotNull(
            UnresolvedAnalyzerReferenceStripper.DefaultRemoveAnalyzerReferenceInMemory,
            "Workspace.OnAnalyzerReferenceRemoved(ProjectId, AnalyzerReference) must resolve on the loaded Roslyn assembly.");

        await using var cleanWorkspace = CreateIsolatedWorkspaceCopy();
        MsBuildInitializer.EnsureInitialized();
        var loader = new WorkspaceSessionLoader();
        var cleanSink = new WorkspaceDiagnosticsSink(200);
        var (cleanMsbuildWorkspace, cleanLease) = await loader.CreateAndOpenAsync(
            "test-workspace-null-delegate-clean",
            cleanWorkspace.SolutionPath,
            globalProperties: null,
            cleanSink,
            NullLogger.Instance,
            CancellationToken.None);
        using (cleanMsbuildWorkspace)
        using (cleanLease)
        {
            var stripper = new UnresolvedAnalyzerReferenceStripper(removeAnalyzerReferenceInMemory: null);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => stripper.StripAsync(
                "test-workspace-null-delegate-clean",
                cleanMsbuildWorkspace,
                new ConcurrentQueue<DiagnosticDto>(),
                maxDiagnosticsPerWorkspace: 200,
                NullLogger.Instance,
                CancellationToken.None));
        }

        await using var unresolvedWorkspace = CreateIsolatedWorkspaceCopy();
        var csprojPath = unresolvedWorkspace.GetPath("SampleLib", "SampleLib.csproj");
        InjectUnresolvedAnalyzerReference(csprojPath);
        var unresolvedSink = new WorkspaceDiagnosticsSink(200);
        var (unresolvedMsbuildWorkspace, unresolvedLease) = await loader.CreateAndOpenAsync(
            "test-workspace-null-delegate-unresolved",
            unresolvedWorkspace.SolutionPath,
            globalProperties: null,
            unresolvedSink,
            NullLogger.Instance,
            CancellationToken.None);
        using (unresolvedMsbuildWorkspace)
        using (unresolvedLease)
        {
            var backdatedWriteUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(csprojPath, backdatedWriteUtc);
            var baselineWriteUtc = File.GetLastWriteTimeUtc(csprojPath);
            var baselineBytes = await File.ReadAllBytesAsync(csprojPath);

            var stripper = new UnresolvedAnalyzerReferenceStripper(removeAnalyzerReferenceInMemory: null);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => stripper.StripAsync(
                "test-workspace-null-delegate-unresolved",
                unresolvedMsbuildWorkspace,
                new ConcurrentQueue<DiagnosticDto>(),
                maxDiagnosticsPerWorkspace: 200,
                NullLogger.Instance,
                CancellationToken.None));

            CollectionAssert.AreEqual(
                baselineBytes,
                await File.ReadAllBytesAsync(csprojPath),
                "Fail-closed StripAsync must not mutate project file bytes on disk.");
            Assert.AreEqual(
                baselineWriteUtc,
                File.GetLastWriteTimeUtc(csprojPath),
                "Fail-closed StripAsync must not update project file LastWriteTimeUtc on disk.");
        }
    }

    internal static void InjectUnresolvedAnalyzerReference(string csprojPath)
    {
        // MSBuildWorkspace turns <Analyzer Include="…"/> entries into UnresolvedAnalyzerReference
        // when the path does not resolve to an existing file. Inject one such entry into the
        // project file so the load reproduces the original crash trigger.
        var content = File.ReadAllText(csprojPath);
        var unresolvedAnalyzerSnippet = """
              <ItemGroup>
                <Analyzer Include="DefinitelyMissingAnalyzer.dll" />
              </ItemGroup>
            </Project>
            """;

        var newContent = content.Replace("</Project>", unresolvedAnalyzerSnippet);
        File.WriteAllText(csprojPath, newContent);
    }
}
