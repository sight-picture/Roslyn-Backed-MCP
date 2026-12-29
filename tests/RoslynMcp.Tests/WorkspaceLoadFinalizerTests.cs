using System.Collections.Concurrent;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Helpers;
using RoslynMcp.Roslyn.Services;

namespace RoslynMcp.Tests;

/// <summary>
/// Covers <see cref="WorkspaceLoadFinalizer"/> (<c>workspace-manager-load-finalization-collaborator-extraction</c>):
/// the projection it builds from an opened workspace and the requirement that projection precedes cache writes.
/// A finalization failure during reload must dispose the new workspace without writing to the cache
/// and leave the prior session observable and unchanged.
/// The link-refusal cases live in <see cref="WorkspaceLoadLinkRefusalTests"/>.
/// </summary>
// Private manager per test (same isolation rationale as WorkspaceLoadCleanupGateReleaseTests); no shared state beyond
// the checked-in samples/SampleSolution obj/ artifacts.
[TestClass]
public sealed class WorkspaceLoadFinalizerTests
{
    private static string _sampleSolutionPath = null!;

    [ClassInitialize]
    public static void ClassInit(TestContext _)
    {
        var repoRoot = TestFixtureFileSystem.FindRepositoryRoot();
        _sampleSolutionPath = TestFixtureFileSystem.FindFixturePath(
            repoRoot,
            "SampleSolution",
            "SampleSolution.slnx");
    }

    [TestMethod]
    public void LoadFinalizer_HasNoDependencyOnWorkspaceManager()
    {
        var path = Path.Combine(TestFixtureFileSystem.FindRepositoryRoot(),
            "src", "RoslynMcp.Roslyn", "Services", "WorkspaceLoadFinalizer.cs");
        var root = CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot();
        var managerReferences = root.DescendantNodes().OfType<IdentifierNameSyntax>()
            .Where(identifier => identifier.Identifier.ValueText == nameof(WorkspaceManager))
            .ToArray();

        Assert.IsEmpty(managerReferences, "The load finalizer must use the shared path guard directly.");
    }

    private static CancellationToken Bounded(int seconds = 120) => new CancellationTokenSource(TimeSpan.FromSeconds(seconds)).Token;

    private static WorkspaceManager CreateManager(
        IWorkspaceCacheStore? cacheStore,
        RestoreStalenessDetector? detector = null,
        WorkspaceLoadFinalizer? loadFinalizer = null) =>
        new(
            NullLogger<WorkspaceManager>.Instance,
            new PreviewStore(),
            new FileWatcherService(NullLogger<FileWatcherService>.Instance),
            new WorkspaceManagerOptions { MaxConcurrentWorkspaces = 2 },
            cacheStore,
            sessionLoader: null,
            restoreStalenessDetector: detector,
            ownsFileWatcher: true,
            loadFinalizer: loadFinalizer);

    private static DiagnosticDto Diagnostic(string id, string severity, string message = "diagnostic") =>
        new(id, message, severity, "Workspace", FilePath: null);

    [TestMethod]
    public async Task BuildLoadProjection_OpenedSampleSolution_ProjectsStatusesAndPhysicalDocumentIndex()
    {
        var (workspace, lease) = await new WorkspaceSessionLoader().CreateAndOpenAsync(
            "finalizer-projection", _sampleSolutionPath, globalProperties: null,
            new WorkspaceDiagnosticsSink(200), NullLogger.Instance, Bounded());
        try
        {
            var projection = new WorkspaceLoadFinalizer(new StubRestoreStalenessDetector())
                .BuildLoadProjection(workspace, new ConcurrentQueue<DiagnosticDto>(), NullLogger.Instance);

            var solution = workspace.CurrentSolution;
            Assert.AreEqual(solution.Projects.Count(), projection.ProjectStatuses.Length);
            Assert.IsTrue(projection.ProjectStatuses.Length > 1, "The sample solution must project more than one project.");
            foreach (var project in solution.Projects)
            {
                var status = projection.ProjectStatuses.Single(s => s.Name == ProjectMetadataParser.ResolveProjectName(project));
                Assert.AreEqual(project.Documents.Count(), status.DocumentCount);
                Assert.AreEqual(ProjectMetadataParser.ResolveProjectPath(project), status.FilePath);
            }

            var expectedDocuments = solution.Projects
                .SelectMany(project => project.Documents)
                .Select(document => PhysicalPathResolver.Resolve(document.FilePath!))
                .ToArray();
            Assert.IsTrue(expectedDocuments.Length > 0);
            Assert.IsTrue(projection.DocumentPaths.SetEquals(expectedDocuments));
            Assert.IsFalse(projection.RestoreRequired);
            Assert.IsFalse(projection.BuildRequired);
            Assert.IsTrue(
                projection.DocumentPaths.SetEquals(WorkspaceLoadFinalizer.BuildDocumentPathIndex(solution)),
                "TryApplyChanges republishes through the same static index builder.");
        }
        finally
        {
            workspace.Dispose();
            lease.Dispose();
        }
    }

    [TestMethod]
    public async Task BuildLoadProjection_OpenedSampleSolution_EvaluatesEachProjectOnce()
    {
        var (workspace, lease) = await new WorkspaceSessionLoader().CreateAndOpenAsync(
            "finalizer-eval-count", _sampleSolutionPath, globalProperties: null,
            new WorkspaceDiagnosticsSink(200), NullLogger.Instance, Bounded());
        try
        {
            using var evaluation = new MsBuildMetadataHelper.SharedEvaluation(workspace.Properties);
            var projection = new WorkspaceLoadFinalizer(new RestoreStalenessDetector())
                .BuildLoadProjection(workspace, new ConcurrentQueue<DiagnosticDto>(), NullLogger.Instance, evaluation);

            Assert.AreEqual(0, evaluation.Misses);
            Assert.AreEqual(projection.ProjectStatuses.Length, evaluation.Loads.Count,
                "Each project is loaded once for the projection's global properties.");
            Assert.AreEqual(evaluation.Loads.Count, evaluation.Loads.Select(call => call.ProjectPath + "\n" + call.GlobalProperties).Distinct().Count());
        }
        finally
        {
            workspace.Dispose();
            lease.Dispose();
        }
    }

    [TestMethod]
    public async Task Reload_OutputTypeEditedOnDisk_PublishesTheNewValue()
    {
        var root = Path.Combine(TestTempRoot.Current, "h6-output-type-" + Guid.NewGuid().ToString("N"));
        var projectDirectory = Path.Combine(root, "App");
        Directory.CreateDirectory(projectDirectory);
        var projectPath = Path.Combine(projectDirectory, "App.csproj");
        var projectText = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """;
        File.WriteAllText(projectPath, projectText);
        File.WriteAllText(Path.Combine(projectDirectory, "Program.cs"), "System.Console.WriteLine(\"hi\");");
        var solutionPath = Path.Combine(root, "App.slnx");
        File.WriteAllText(solutionPath, """
            <Solution>
              <Project Path="App/App.csproj" />
            </Solution>
            """);

        var manager = CreateManager(cacheStore: null);
        try
        {
            var loaded = await manager.LoadAsync(solutionPath, Bounded(180));
            Assert.AreEqual("Exe", loaded.Projects.Single().OutputType);

            File.WriteAllText(projectPath, projectText.Replace(
                "<OutputType>Exe</OutputType>",
                "<OutputType>Library</OutputType>",
                StringComparison.Ordinal));

            var reloaded = await manager.ReloadAsync(loaded.WorkspaceId, Bounded(180));
            Assert.AreEqual("Library", reloaded.Projects.Single().OutputType);
        }
        finally
        {
            manager.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task Load_ProjectNamedWithParentheses_KeepsEmbedInteropTypes()
    {
        var root = Path.Combine(TestTempRoot.Current, "embed-name-" + Guid.NewGuid().ToString("N"));
        foreach (var (name, items) in new[]
        {
            ("Lib", ""),
            ("App (old)", "<ProjectReference Include=\"../Lib/Lib.csproj\" EmbedInteropTypes=\"true\" Condition=\"'$(TargetFramework)' == 'net10.0'\" />"),
        })
        {
            var directory = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            File.WriteAllText(Path.Combine(directory, name + ".csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>"
                + $"<ItemGroup>{items}</ItemGroup></Project>");
        }
        var solutionPath = Path.Combine(root, "App.slnx");
        File.WriteAllText(solutionPath, """
            <Solution>
              <Project Path="Lib/Lib.csproj" />
              <Project Path="App (old)/App (old).csproj" />
            </Solution>
            """);

        var manager = CreateManager(cacheStore: null);
        try
        {
            var loaded = await manager.LoadAsync(solutionPath, Bounded(180));

            var references = manager.GetCurrentSolution(loaded.WorkspaceId).Projects
                .SelectMany(project => project.ProjectReferences);
            Assert.IsTrue(references.Single().EmbedInteropTypes);
        }
        finally
        {
            manager.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void SharedEvaluation_InvalidProjectMidScope_DisposesTheCollection()
    {
        var root = Path.Combine(TestTempRoot.Current, "h6-bad-project-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var goodPath = Path.Combine(root, "Good.csproj");
        var badPath = Path.Combine(root, "Bad.csproj");
        File.WriteAllText(goodPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(badPath, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType>");
        var properties = MsBuildMetadataHelper.DefaultGlobalProperties;
        var evaluation = new MsBuildMetadataHelper.SharedEvaluation(properties);
        try
        {
            var thrown = Assert.ThrowsExactly<InvalidOperationException>(() =>
            {
                var outputType = MsBuildMetadataHelper.EvaluateProperties(goodPath, properties, evaluation, "OutputType")[0];
                Assert.AreEqual("Exe", outputType);
                MsBuildMetadataHelper.EvaluateProperties(badPath, properties, evaluation, "OutputType");
            });

            Assert.IsTrue(MsBuildMetadataHelper.IsExpectedEvaluationFailure(thrown));
            evaluation.Dispose();
            Assert.IsTrue(evaluation.IsDisposed, "The projection's collection must be disposed when the caller leaves it.");
            Assert.AreEqual("Exe", MsBuildMetadataHelper.EvaluateProperties(goodPath, properties, "OutputType")[0],
                "A later evaluation must not reuse the disposed collection.");
        }
        finally
        {
            evaluation.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void SharedEvaluation_SecondInstance_KeepsItsOwnLoads()
    {
        var root = Path.Combine(TestTempRoot.Current, "h6-two-loads-" + Guid.NewGuid().ToString("N"));
        var firstPath = Path.Combine(root, "First.csproj");
        var secondPath = Path.Combine(root, "Second.csproj");
        Directory.CreateDirectory(root);
        const string project = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """;
        try
        {
            File.WriteAllText(firstPath, project);
            File.WriteAllText(secondPath, project);
            var properties = MsBuildMetadataHelper.DefaultGlobalProperties;
            using var first = new MsBuildMetadataHelper.SharedEvaluation(properties);
            using var second = new MsBuildMetadataHelper.SharedEvaluation(properties);
            MsBuildMetadataHelper.EvaluateProperties(firstPath, properties, first, "OutputType");
            MsBuildMetadataHelper.EvaluateProperties(secondPath, properties, second, "OutputType");

            Assert.AreEqual(0, first.Misses);
            Assert.AreEqual(0, second.Misses);
            Assert.AreEqual(firstPath, first.Loads.Single().ProjectPath);
            Assert.AreEqual(secondPath, second.Loads.Single().ProjectPath);

            var mismatched = new Dictionary<string, string> { ["Configuration"] = "Debug" };
            using var offered = new MsBuildMetadataHelper.SharedEvaluation(mismatched);
            var outputType = MsBuildMetadataHelper.EvaluateProperties(firstPath, properties, offered, "OutputType")[0];
            Assert.AreEqual("Exe", outputType);
            Assert.AreEqual(1, offered.Misses);
            Assert.AreEqual(0, offered.Loads.Count);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task BuildLoadProjection_DetectorReportsRestoreRequired_SurfacesRestoreRequiredNotBuildRequired()
    {
        var (workspace, lease) = await new WorkspaceSessionLoader().CreateAndOpenAsync(
            "finalizer-detector", _sampleSolutionPath, globalProperties: null,
            new WorkspaceDiagnosticsSink(200), NullLogger.Instance, Bounded());
        try
        {
            var detector = new StubRestoreStalenessDetector(restoreRequired: true);

            var projection = new WorkspaceLoadFinalizer(detector)
                .BuildLoadProjection(workspace, new ConcurrentQueue<DiagnosticDto>(), NullLogger.Instance);

            Assert.IsTrue(projection.RestoreRequired);
            Assert.IsFalse(projection.BuildRequired);
            Assert.AreEqual(1, detector.DetectCalls);
        }
        finally
        {
            workspace.Dispose();
            lease.Dispose();
        }
    }

    [TestMethod]
    public async Task BuildLoadProjection_RestoreSymptomDiagnostics_SetRestoreRequiredWithoutDetectorVerdict()
    {
        var (workspace, lease) = await new WorkspaceSessionLoader().CreateAndOpenAsync(
            "finalizer-restore-diagnostics", _sampleSolutionPath, globalProperties: null,
            new WorkspaceDiagnosticsSink(200), NullLogger.Instance, Bounded());
        try
        {
            var diagnostics = new ConcurrentQueue<DiagnosticDto>();
            for (var i = 0; i < 3; i++) diagnostics.Enqueue(Diagnostic("CS0234", "Error"));

            var projection = new WorkspaceLoadFinalizer(new StubRestoreStalenessDetector(restoreRequired: false))
                .BuildLoadProjection(workspace, diagnostics, NullLogger.Instance);

            Assert.IsTrue(projection.RestoreRequired, "Three restore-symptom diagnostics must mark the workspace restore-required.");
            Assert.IsFalse(projection.BuildRequired);
        }
        finally
        {
            workspace.Dispose();
            lease.Dispose();
        }
    }

    [TestMethod]
    public async Task BuildLoadProjection_UnresolvedAnalyzerDiagnostic_SetsBuildRequiredNotRestoreRequired()
    {
        var (workspace, lease) = await new WorkspaceSessionLoader().CreateAndOpenAsync(
            "finalizer-build-required", _sampleSolutionPath, globalProperties: null,
            new WorkspaceDiagnosticsSink(200), NullLogger.Instance, Bounded());
        try
        {
            var diagnostics = new ConcurrentQueue<DiagnosticDto>();
            diagnostics.Enqueue(Diagnostic("WORKSPACE_UNRESOLVED_ANALYZER", "Warning", "Unresolved analyzer reference removed."));

            var projection = new WorkspaceLoadFinalizer(new StubRestoreStalenessDetector(restoreRequired: false))
                .BuildLoadProjection(workspace, diagnostics, NullLogger.Instance);

            Assert.IsTrue(projection.BuildRequired);
            Assert.IsFalse(projection.RestoreRequired, "A missing build output is not a missing NuGet package.");
        }
        finally
        {
            workspace.Dispose();
            lease.Dispose();
        }
    }

    [TestMethod]
    public async Task Load_InjectedRestoreDetector_FlowsThroughTheDefaultFinalizer()
    {
        using var manager = CreateManager(cacheStore: null, detector: new StubRestoreStalenessDetector(restoreRequired: true));

        var status = await manager.LoadAsync(_sampleSolutionPath, Bounded());

        Assert.IsTrue(status.RestoreRequired, "The manager's detector double must reach the finalizer it constructs.");
        Assert.IsFalse(status.BuildRequired);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Reload_FinalizationFailure_DisposesNewWorkspace_AndPriorSessionStaysObservableAndUnchanged(bool overrideConfiguration)
    {
        var events = new ConcurrentQueue<string>();
        var finalizer = new ScriptedFinalizer(new RestoreStalenessDetector(), events) { ThrowOnCall = 2 };
        using var manager = CreateManager(new RecordingCacheStore(events), loadFinalizer: finalizer);
        // Global property overrides bypass the cache probe and take the fresh-entry write path.
        var properties = overrideConfiguration ? new Dictionary<string, string> { ["Configuration"] = "Release" } : null;
        var loaded = await manager.LoadAsync(_sampleSolutionPath, properties, Bounded());
        var before = manager.GetStatus(loaded.WorkspaceId);
        var solutionBefore = manager.GetCurrentSolution(loaded.WorkspaceId);
        var indexedDocument = solutionBefore.Projects.SelectMany(p => p.Documents).First(d => d.FilePath is not null).FilePath!;

        var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => manager.ReloadAsync(loaded.WorkspaceId, Bounded()));

        Assert.AreEqual(ScriptedFinalizer.FailureMessage, thrown.Message);
        CollectionAssert.AreEqual(new[] { "projected", "put", "rejected" }, events.ToArray(),
            $"Only the successful projection may write to the cache. Observed {string.Join(", ", events)}.");
        Assert.IsNotNull(finalizer.RejectedWorkspace, "The failing call must have been handed the freshly opened workspace.");
        Assert.AreNotSame(solutionBefore.Workspace, finalizer.RejectedWorkspace);
        Assert.AreEqual(0, finalizer.RejectedWorkspace.CurrentSolution.ProjectIds.Count,
            "A finalization failure must dispose the new workspace (a disposed MSBuildWorkspace holds an empty solution).");

        var after = manager.GetStatus(loaded.WorkspaceId);
        Assert.IsTrue(after.IsLoaded);
        Assert.AreEqual(before.WorkspaceVersion, after.WorkspaceVersion, "A failed finalization must not swap or bump the version.");
        Assert.AreEqual(before.LoadedPath, after.LoadedPath);
        Assert.AreEqual(before.LoadedAtUtc, after.LoadedAtUtc);
        Assert.AreEqual(before.ProjectCount, after.ProjectCount);
        Assert.AreEqual(before.DocumentCount, after.DocumentCount);
        CollectionAssert.AreEqual(before.Projects.ToArray(), after.Projects.ToArray());
        Assert.AreEqual(before.RestoreRequired, after.RestoreRequired);
        Assert.AreEqual(before.BuildRequired, after.BuildRequired);
        Assert.AreSame(solutionBefore, manager.GetCurrentSolution(loaded.WorkspaceId),
            "The prior workspace must remain the observable one.");
        Assert.IsTrue(solutionBefore.ProjectIds.Count > 0 && manager.GetCurrentSolution(loaded.WorkspaceId).ProjectIds.Count > 0,
            "The prior workspace must not have been disposed.");
        CollectionAssert.AreEqual(
            new[] { loaded.WorkspaceId },
            manager.FindWorkspaceIdsContainingFile(indexedDocument).ToArray(),
            "The prior document-path index must remain published.");

        var recovered = await manager.ReloadAsync(loaded.WorkspaceId, Bounded(60));
        Assert.AreEqual(before.WorkspaceVersion + 1, recovered.WorkspaceVersion, "LoadLock must be released after the failed finalization.");
        CollectionAssert.AreEqual(new[] { "projected", "put", "rejected", "projected", "put" }, events.ToArray(),
            "Recovery must write to the cache after projection succeeds.");
    }

    private sealed class RecordingCacheStore(ConcurrentQueue<string> events) : IWorkspaceCacheStore
    {
        public Task<WorkspaceCacheEntry?> TryGetAsync(WorkspaceCacheKey key, CancellationToken ct) =>
            Task.FromResult<WorkspaceCacheEntry?>(null);

        public Task<bool> PutAsync(WorkspaceCacheKey key, WorkspaceCacheEntry entry, CancellationToken ct)
        {
            events.Enqueue("put");
            return Task.FromResult(true);
        }

        public Task InvalidateAsync(WorkspaceCacheKey key, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class ScriptedFinalizer(RestoreStalenessDetector detector, ConcurrentQueue<string> events) : WorkspaceLoadFinalizer(detector)
    {
        internal const string FailureMessage = "scripted finalization failure";

        private int _calls;

        public int ThrowOnCall { get; set; }
        public MSBuildWorkspace? RejectedWorkspace { get; private set; }

        public override WorkspaceLoadProjection BuildLoadProjection(
            MSBuildWorkspace workspace,
            ConcurrentQueue<DiagnosticDto> diagnostics,
            ILogger logger)
        {
            if (Interlocked.Increment(ref _calls) != ThrowOnCall)
            {
                var projection = base.BuildLoadProjection(workspace, diagnostics, logger);
                events.Enqueue("projected");
                return projection;
            }

            RejectedWorkspace = workspace;
            events.Enqueue("rejected");
            throw new InvalidOperationException(FailureMessage);
        }
    }
}
