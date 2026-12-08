using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Services;

namespace RoslynMcp.Tests;

/// <summary>
/// Cluster integration smoke for remediate lane <c>bulk-low-roslyn-b</c>: one representative test
/// per row, executed together before lane sign-off.
/// </summary>
[TestClass]
public sealed class BulkLowRoslynBClusterIntegrationTests : SharedWorkspaceTestBase
{
    private static string WorkspaceId { get; set; } = null!;

    [ClassInitialize]
    public static async Task ClassInit(TestContext _)
    {
        InitializeServices();
        WorkspaceId = await LoadSharedSampleWorkspaceAsync(CancellationToken.None);
    }

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    [TestMethod]
    public async Task Cluster_CodeFixPreview_UsesSharedDiagnosticLookup()
    {
        var solution = WorkspaceManager.GetCurrentSolution(WorkspaceId);
        var document = solution.Projects.SelectMany(project => project.Documents)
            .Single(candidate => candidate.Name == "DiagnosticsProbe.cs");
        var compilation = await document.Project.GetCompilationAsync(CancellationToken.None);
        Assert.IsNotNull(compilation);
        var diagnostic = compilation.GetDiagnostics(CancellationToken.None)
            .First(candidate => candidate.Id == "CS0414" && candidate.Location.SourceTree?.FilePath == document.FilePath);
        var start = diagnostic.Location.GetLineSpan().StartLinePosition;
        var preview = await RefactoringService.PreviewCodeFixAsync(
            WorkspaceId, "CS0414", document.FilePath!, start.Line + 1, start.Character + 1, null, CancellationToken.None);
        Assert.IsNotNull(preview);
    }

    [TestMethod]
    public void Cluster_PersistentCompositeStorage_PeekDoesNotConsume()
    {
        var root = Path.Combine(TestTempRoot.Current, "bulk-low-b-peek", Guid.NewGuid().ToString("N"));
        var store = new PersistentCompositeStorage(root, TimeSpan.FromMinutes(5));
        var token = Guid.NewGuid().ToString("N");
        var target = Path.Combine(root, "Peek.cs");
        store.Write(
            token,
            new CompositePreviewStore.Entry(
                "ws",
                1,
                "peek",
                [new CompositeFileMutation(target, "// x", CompositeFileMutationMode.Edit)],
                DateTime.UtcNow,
                ClusterWorkspaceIdentity,
                [new CompositeSourceFingerprint(target, false, null)]));
        Assert.IsNotNull(store.TryPeek(token));
        Assert.IsNotNull(store.TryClaim(token, entry => entry.WorkspaceId));
    }

    [TestMethod]
    public async Task Cluster_TypeConsumers_LogAndResults()
    {
        var (results, _) = await TypeConsumersService.FindTypeConsumersAsync(
            WorkspaceId, "SampleLib.IAnimal", limit: 5, CancellationToken.None);
        Assert.IsTrue(results.Count >= 1);
    }

    [TestMethod]
    public async Task Cluster_AtomicFileWriter_RoundTrip()
    {
        var directory = Path.Combine(TestTempRoot.Current, "bulk-low-b-atomic", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "payload.txt");
        await AtomicFileWriter.WriteAllTextAsync(path, "ok", CancellationToken.None);
        Assert.AreEqual("ok", await File.ReadAllTextAsync(path));
    }

    private static readonly string ClusterWorkspaceIdentity =
        Path.GetFullPath(Path.Combine(Path.GetTempPath(), "proj", "Sample.slnx"));
}