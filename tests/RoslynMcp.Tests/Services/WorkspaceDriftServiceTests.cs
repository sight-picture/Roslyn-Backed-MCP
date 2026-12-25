using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Host.Stdio.Tools;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests.Services;

/// <summary>
/// Integration tests for <see cref="Roslyn.Services.WorkspaceDriftService"/>. Uses
/// <see cref="IsolatedWorkspaceTestBase"/> so each test has a private on-disk solution
/// copy that can be mutated (overwrite, delete) without polluting the shared SampleSolution
/// fixture used by other test classes.
/// </summary>
[TestClass]
public sealed class WorkspaceDriftServiceTests : IsolatedWorkspaceTestBase
{
    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    [TestMethod]
    public async Task WorkspaceDriftCheck_UsesStructuredReadDispatch_AndPreservesInputs()
    {
        const string workspaceId = "workspace-with-identity";
        using var callerCancellation = new CancellationTokenSource();
        using var gateCancellation = new CancellationTokenSource();
        var expected = new WorkspaceDriftResult(
            Stale: true,
            FilesDrifted: ["/workspace/Changed.cs"],
            Recommended: "reload");
        var gate = new RecordingReadGate(gateCancellation.Token);
        var service = new RecordingWorkspaceDriftService(expected);

        var result = await WorkspaceDriftTool.WorkspaceDriftCheck(
            gate,
            service,
            workspaceId,
            callerCancellation.Token);

        Assert.AreEqual(1, gate.ReadCallCount, "Structured dispatch must use exactly one read gate hop.");
        Assert.AreEqual(workspaceId, gate.WorkspaceId, "The caller's workspace id must reach the gate unchanged.");
        Assert.AreEqual(callerCancellation.Token, gate.CallerCancellationToken,
            "The caller's cancellation token must reach the gate unchanged.");
        Assert.AreEqual(workspaceId, service.WorkspaceId,
            "The caller's workspace id must reach the service unchanged.");
        Assert.AreEqual(gateCancellation.Token, service.CancellationToken,
            "The gate-provided cancellation token must reach the service unchanged.");

        Assert.IsNotNull(result.StructuredContent);
        var structured = result.StructuredContent.Value;
        Assert.IsTrue(structured.GetProperty("stale").GetBoolean());
        Assert.AreEqual("/workspace/Changed.cs", structured.GetProperty("filesDrifted")[0].GetString());
        Assert.AreEqual("reload", structured.GetProperty("recommended").GetString());
        Assert.AreEqual(
            structured.GetRawText(),
            ((TextContentBlock)result.Content![0]).Text,
            "Structured and legacy text channels must retain the same projected payload.");
    }

    [TestMethod]
    public async Task CheckDriftAsync_CaseDistinctDocuments_UsePlatformPathIdentityAndCollapseLinks()
    {
        const string workspaceId = "drift-case";
        var root = Path.Combine(Path.GetTempPath(), "drift-" + Guid.NewGuid().ToString("N"));
        var upperPath = Path.Combine(root, "Feature.cs");
        var lowerPath = Path.Combine(root, "feature.cs");
        using var workspace = new AdhocWorkspace();
        var firstProject = ProjectId.CreateNewId();
        var secondProject = ProjectId.CreateNewId();
        var solution = workspace.CurrentSolution
            .AddProject(ProjectInfo.Create(firstProject, VersionStamp.Create(), "First", "First", LanguageNames.CSharp))
            .AddProject(ProjectInfo.Create(secondProject, VersionStamp.Create(), "Second", "Second", LanguageNames.CSharp))
            .AddDocument(DocumentId.CreateNewId(firstProject), "Feature.cs", SourceText.From("class A { }"), filePath: upperPath)
            .AddDocument(DocumentId.CreateNewId(secondProject), "Feature.cs", SourceText.From("class A { }"), filePath: upperPath)
            .AddDocument(DocumentId.CreateNewId(secondProject), "feature.cs", SourceText.From("class B { }"), filePath: lowerPath);
        var service = CreateStubbedService(solution);

        // None of the paths exist on disk, so every document is reported as drifted.
        var result = await service.CheckDriftAsync(workspaceId, CancellationToken.None);

        var expected = OperatingSystem.IsWindows()
            ? new[] { upperPath }
            : new[] { upperPath, lowerPath }.OrderBy(p => p, StringComparer.Ordinal).ToArray();
        CollectionAssert.AreEqual(expected, result.FilesDrifted.ToArray());
    }

    /// <summary>
    /// Clean workspace: no on-disk changes since load → drift check returns
    /// <c>{ stale: false, files_drifted: [], recommended: "noop" }</c>. This is the
    /// hot-path agents will hit most often when the workspace and disk are in sync.
    /// </summary>
    [TestMethod]
    public async Task CheckDriftAsync_CleanWorkspace_ReturnsNotStale()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync(CancellationToken.None);

        var result = await WorkspaceDriftService.CheckDriftAsync(
            workspace.WorkspaceId,
            CancellationToken.None);

        Assert.IsFalse(result.Stale, "Fresh workspace with no on-disk edits should not be stale.");
        Assert.AreEqual(0, result.FilesDrifted.Count, "files_drifted should be empty when not stale.");
        Assert.AreEqual("noop", result.Recommended, "Recommendation should be 'noop' when not stale.");
    }

    /// <summary>
    /// Out-of-band edit after load → drift detected, the touched file appears in
    /// <c>files_drifted</c>, recommendation is <c>"reload"</c>. This is the central
    /// motivator for the tool: agents that <c>Edit</c>/<c>Write</c> a tracked .cs file
    /// directly need to know the workspace's in-memory copy is now stale.
    /// </summary>
    [TestMethod]
    public async Task CheckDriftAsync_FileEditedAfterLoad_ReturnsStaleWithPath()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync(CancellationToken.None);

        // Pick any tracked .cs file in the loaded solution and bump its mtime past the
        // workspace's LoadedAtUtc. The workspace was loaded synchronously above; a small
        // delay guarantees the post-load mtime is strictly greater on every filesystem
        // (NTFS resolves to ~100ns but the WriteAllText / GetLastWriteTimeUtc round-trip
        // is observed at >50ms in practice).
        var solution = WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId);
        var targetPath = solution.Projects
            .SelectMany(p => p.Documents)
            .Select(d => d.FilePath)
            .First(p => !string.IsNullOrEmpty(p) && p!.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))!;

        await Task.Delay(50, CancellationToken.None);
        var original = File.ReadAllText(targetPath);
        File.WriteAllText(targetPath, original + "\n// drift-test\n");

        var result = await WorkspaceDriftService.CheckDriftAsync(
            workspace.WorkspaceId,
            CancellationToken.None);

        Assert.IsTrue(result.Stale, "Workspace should be stale after an out-of-band edit to a tracked file.");
        Assert.AreEqual("reload", result.Recommended, "Recommendation should be 'reload' when drifted.");
        CollectionAssert.Contains(
            result.FilesDrifted.ToArray(),
            targetPath,
            $"files_drifted should include the edited path. Got: [{string.Join(", ", result.FilesDrifted)}]");
    }

    /// <summary>
    /// Tracked file deleted from disk after load → still treated as drift so the caller
    /// reloads and the deletion surfaces through the normal Roslyn diagnostic path
    /// rather than as a stale read against an in-memory <c>SourceText</c>.
    /// </summary>
    [TestMethod]
    public async Task CheckDriftAsync_FileDeletedAfterLoad_ReturnsStaleWithPath()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync(CancellationToken.None);

        var solution = WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId);
        var targetPath = solution.Projects
            .SelectMany(p => p.Documents)
            .Select(d => d.FilePath)
            .First(p => !string.IsNullOrEmpty(p) && p!.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))!;

        File.Delete(targetPath);

        var result = await WorkspaceDriftService.CheckDriftAsync(
            workspace.WorkspaceId,
            CancellationToken.None);

        Assert.IsTrue(result.Stale, "Workspace should be stale after a tracked file is deleted.");
        Assert.AreEqual("reload", result.Recommended, "Recommendation should be 'reload' when a tracked file vanishes.");
        CollectionAssert.Contains(
            result.FilesDrifted.ToArray(),
            targetPath,
            $"files_drifted should include the deleted path. Got: [{string.Join(", ", result.FilesDrifted)}]");
    }

    /// <summary>
    /// Output determinism: the <c>files_drifted</c> list must be sorted ordinally so
    /// repeat calls on the same drifted state produce byte-identical JSON. Agents and
    /// snapshot tests key on this — an unordered diff would break their caching.
    /// </summary>
    [TestMethod]
    public async Task CheckDriftAsync_MultipleDrifts_ReturnsSortedList()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync(CancellationToken.None);

        var solution = WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId);
        var paths = solution.Projects
            .SelectMany(p => p.Documents)
            .Select(d => d.FilePath)
            .Where(p => !string.IsNullOrEmpty(p) && p!.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            .Cast<string>()
            .Take(2)
            .ToArray();

        // Need at least 2 drifted files for the sort assertion to be meaningful.
        if (paths.Length < 2)
        {
            Assert.Inconclusive("SampleSolution does not expose enough .cs files to validate sort order.");
        }

        await Task.Delay(50, CancellationToken.None);
        foreach (var path in paths)
        {
            File.WriteAllText(path, File.ReadAllText(path) + "\n// drift-test\n");
        }

        var result = await WorkspaceDriftService.CheckDriftAsync(
            workspace.WorkspaceId,
            CancellationToken.None);

        var expected = result.FilesDrifted.OrderBy(p => p, StringComparer.Ordinal).ToArray();
        CollectionAssert.AreEqual(
            expected,
            result.FilesDrifted.ToArray(),
            "files_drifted must be sorted ordinally for deterministic output.");
    }

    [TestMethod]
    public async Task CheckDriftAsync_FileAddedAfterLoad_ReturnsStale()
    {
        await RunWithDriftProjectAsync(async (fixture, id) =>
        {
            var added = Path.Combine(fixture.Root, "Added.cs");
            File.WriteAllText(added, "public class Added { }");

            var result = await WorkspaceDriftService.CheckDriftAsync(id, CancellationToken.None);

            CollectionAssert.Contains(result.FilesDrifted.ToArray(), added);
            Assert.AreEqual("reload", result.Recommended);
        });
    }

    [TestMethod]
    [DataRow("unread", DisplayName = "unread under root")]
    [DataRow("linked", DisplayName = "never read, linked outside root")]
    [DataRow("analyzerConfig", DisplayName = "analyzer config, held from the load")]
    public async Task CheckDriftAsync_ContentChangedWithOlderWriteTime_ReturnsStale(string kind)
    {
        await RunWithDriftProjectAsync(async (fixture, id) =>
        {
            var target = kind switch
            {
                "unread" => fixture.Source,
                "linked" => fixture.Linked,
                _ => fixture.AnalyzerConfig,
            };
            File.WriteAllText(target, "# changed");
            File.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddDays(-30));

            var result = await WorkspaceDriftService.CheckDriftAsync(id, CancellationToken.None);

            CollectionAssert.Contains(result.FilesDrifted.ToArray(), target);
        });
    }

    /// <summary>
    /// The workspace read the file while it held other content, then disk returned to the loaded bytes
    /// and write time: only the text the workspace holds shows the difference.
    /// </summary>
    [TestMethod]
    [DataRow("linked", DisplayName = "linked outside root")]
    [DataRow("additional", DisplayName = "additional document")]
    public async Task CheckDriftAsync_ReadAfterEditThenRestored_ReturnsStale(string kind)
    {
        await RunWithDriftProjectAsync(async (fixture, id) =>
        {
            var target = kind == "linked" ? fixture.Linked : fixture.Additional;
            var original = File.ReadAllBytes(target);
            var written = File.GetLastWriteTimeUtc(target);
            File.AppendAllText(target, Environment.NewLine + "# transient" + Environment.NewLine);
            await ReadHeldTextAsync(id, target);
            File.WriteAllBytes(target, original);
            File.SetLastWriteTimeUtc(target, written);
            ForceCollection();

            var result = await WorkspaceDriftService.CheckDriftAsync(id, CancellationToken.None);

            CollectionAssert.Contains(result.FilesDrifted.ToArray(), target);
        });
    }

    [TestMethod]
    public async Task CheckDriftAsync_TouchedButUnchanged_ReturnsNotStale()
    {
        await RunWithDriftProjectAsync(async (fixture, id) =>
        {
            foreach (var path in new[] { fixture.Source, fixture.Linked, fixture.Additional, fixture.Props })
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(1));

            var result = await WorkspaceDriftService.CheckDriftAsync(id, CancellationToken.None);

            AssertNoDrift(result);
        });
    }

    [TestMethod]
    public async Task CheckDriftAsync_HeldCodePageDocumentUnchanged_ReturnsNotStale()
    {
        await RunWithDriftProjectAsync(
            async (fixture, id) =>
            {
                await ReadHeldTextAsync(id, fixture.Source);
                ForceCollection();

                var result = await WorkspaceDriftService.CheckDriftAsync(id, CancellationToken.None);

                AssertNoDrift(result);
            },
            // 0xE9 alone is not valid UTF-8, so the loader falls back to a code page.
            fixture => File.WriteAllBytes(
                fixture.Source, [.. "public class Entry { } // caf"u8, 0xE9, .. Padding("//")]));
    }

    [TestMethod]
    public async Task CheckDriftAsync_Cancelled_Throws()
    {
        await RunWithDriftProjectAsync(async (_, id) =>
        {
            using var cancellation = new CancellationTokenSource();
            await cancellation.CancelAsync();

            await Assert.ThrowsAsync<OperationCanceledException>(
                () => WorkspaceDriftService.CheckDriftAsync(id, cancellation.Token));
        });
    }

    /// <summary>
    /// A reload that stays stale leaves the watcher's own baseline on the retired load; the check must
    /// compare with what the served workspace read.
    /// </summary>
    [TestMethod]
    public async Task CheckDriftAsync_ReloadKeptStaleThenFileReverted_ReturnsStale()
    {
        using var fixture = new DriftProject();
        using var watcher = new Roslyn.Services.FileWatcherService(NullLogger<Roslyn.Services.FileWatcherService>.Instance);
        var time = new HookTimeProvider();
        using var manager = new Roslyn.Services.WorkspaceManager(
            NullLogger<Roslyn.Services.WorkspaceManager>.Instance,
            new Roslyn.Services.PreviewStore(),
            watcher,
            options: null,
            cacheStore: null,
            sessionLoader: null,
            ownsFileWatcher: false,
            timeProvider: time);
        var service = new Roslyn.Services.WorkspaceDriftService(
            manager, manager, NullLogger<Roslyn.Services.WorkspaceDriftService>.Instance);
        var id = (await manager.LoadAsync(fixture.Project, CancellationToken.None)).WorkspaceId;
        var original = File.ReadAllBytes(fixture.Props);
        File.AppendAllText(fixture.Props, "<!-- changed -->");
        // The reload reads the clock again while it swaps, after its capture.
        time.OnRead = () => watcher.MarkStale(id, StaleReasons.ExternalEdit);
        var reloaded = await manager.ReloadAsync(id, CancellationToken.None);
        time.OnRead = null;
        Assert.IsTrue(reloaded.IsStale, "Precondition: the reload must not clear the stale state.");
        File.WriteAllBytes(fixture.Props, original);

        var result = await service.CheckDriftAsync(id, CancellationToken.None);

        CollectionAssert.Contains(result.FilesDrifted.ToArray(), fixture.Props);
    }

    [TestMethod]
    public async Task CheckDriftAsync_WatchedNonDocumentUnreadableAtLoadAndNow_ReturnsNotStale()
    {
        FileStream? held = null;
        await RunWithDriftProjectAsync(
            async (_, id) =>
            {
                // Released here so the fixture can delete the file.
                using var release = held;

                var result = await WorkspaceDriftService.CheckDriftAsync(id, CancellationToken.None);

                AssertNoDrift(result);
            },
            fixture =>
            {
                var locked = Path.Combine(fixture.Root, "Unused.props");
                File.WriteAllText(locked, "<Project />");
                held = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None);
            });
    }

    [TestMethod]
    public async Task CheckDriftAsync_WatchedNonDocumentRemovedAfterLoad_ReturnsStale()
    {
        await RunWithDriftProjectAsync(async (fixture, id) =>
        {
            File.Delete(fixture.Props);

            var result = await WorkspaceDriftService.CheckDriftAsync(id, CancellationToken.None);

            CollectionAssert.Contains(result.FilesDrifted.ToArray(), fixture.Props);
        });
    }

    /// <summary>A service over a fixed solution whose workspace has no record of a load.</summary>
    private static Roslyn.Services.WorkspaceDriftService CreateStubbedService(
        Solution solution, Roslyn.Services.LoadedInputs? inputs = null) =>
        new(
            new FailClosedWorkspaceManagerStub { GetCurrentSolutionHandler = _ => solution },
            new StubLoadedInputSource(inputs),
            NullLogger<Roslyn.Services.WorkspaceDriftService>.Instance);

    private sealed class StubLoadedInputSource(Roslyn.Services.LoadedInputs? inputs)
        : Roslyn.Services.ILoadedInputSource
    {
        public Roslyn.Services.LoadedInputs? GetLoadedInputs(string workspaceId) => inputs;
    }

    /// <summary>A server apply adds documents after the load, so there is nothing to compare them with.</summary>
    [TestMethod]
    [DataRow(true, DisplayName = "file present")]
    [DataRow(false, DisplayName = "file missing")]
    public async Task CheckDriftAsync_UnreadDocumentWithoutLoadRecord_IsDriftedOnlyWhenTheFileIsMissing(bool present)
    {
        using var fixture = new DriftProject();
        if (!present)
            File.Delete(fixture.Source);
        using var workspace = new AdhocWorkspace();
        var project = ProjectId.CreateNewId();
        var document = DocumentId.CreateNewId(project);
        var solution = workspace.CurrentSolution
            .AddProject(ProjectInfo.Create(project, VersionStamp.Create(), "Stub", "Stub", LanguageNames.CSharp))
            .AddDocument(DocumentInfo.Create(
                document, "Entry.cs", loader: new FileTextLoader(fixture.Source, null), filePath: fixture.Source));
        Assert.IsFalse(solution.GetDocument(document)!.TryGetTextVersion(out _), "Precondition: unread.");
        var inputs = new Roslyn.Services.LoadedInputs(
            fixture.Root, new Dictionary<string, Roslyn.Services.FileContent>(), Watched: null);

        var result = await CreateStubbedService(solution, inputs).CheckDriftAsync("unread", CancellationToken.None);

        CollectionAssert.AreEqual(present ? [] : new[] { fixture.Source }, result.FilesDrifted.ToArray());
    }

    /// <summary>The workspace dropped the document with the file, so the removal is not drift.</summary>
    [TestMethod]
    public async Task CheckDriftAsync_DocumentDeletedByServerApply_ReturnsNotStale()
    {
        await RunWithDriftProjectAsync(async (fixture, id) =>
        {
            var preview = await FileOperationService.PreviewDeleteFileAsync(
                id, new DeleteFileDto(fixture.Source), CancellationToken.None);
            var applied = await RefactoringService.ApplyRefactoringAsync(
                preview.PreviewToken, "test_apply", CancellationToken.None);
            Assert.IsTrue(applied.Success, applied.Error);
            Assert.IsFalse(File.Exists(fixture.Source), "Precondition: the apply deletes the file.");

            var result = await WorkspaceDriftService.CheckDriftAsync(id, CancellationToken.None);

            AssertNoDrift(result);
        });
    }

    private static void AssertNoDrift(WorkspaceDriftResult result)
    {
        Assert.AreEqual(0, result.FilesDrifted.Count, $"Drifted: [{string.Join(", ", result.FilesDrifted)}]");
        Assert.AreEqual("noop", result.Recommended);
    }

    /// <summary>Makes the workspace read the document from disk and keep it, as a compilation would.</summary>
    private static async Task ReadHeldTextAsync(string workspaceId, string path)
    {
        var document = WorkspaceManager.GetCurrentSolution(workspaceId).Projects
            .SelectMany(p => p.Documents.Cast<TextDocument>()
                .Concat(p.AdditionalDocuments)
                .Concat(p.AnalyzerConfigDocuments))
            .First(d => string.Equals(d.FilePath, path, StringComparison.OrdinalIgnoreCase));
        _ = await document.GetTextAsync(CancellationToken.None);
        Assert.IsTrue(document.TryGetTextVersion(out _), $"Precondition: {path} must be held as read.");
    }

    private static void ForceCollection()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    // Large enough that the workspace keeps read text in recoverable storage rather than in memory.
    private static byte[] Padding(string commentMarker) =>
        System.Text.Encoding.ASCII.GetBytes(Environment.NewLine + string.Concat(
            Enumerable.Repeat($"{commentMarker} padding padding{Environment.NewLine}", 512)));

    private static async Task RunWithDriftProjectAsync(
        Func<DriftProject, string, Task> body, Action<DriftProject>? beforeLoad = null)
    {
        using var fixture = new DriftProject();
        beforeLoad?.Invoke(fixture);
        var id = (await WorkspaceManager.LoadAsync(fixture.Project, CancellationToken.None)).WorkspaceId;
        try
        {
            await body(fixture, id);
        }
        finally
        {
            WorkspaceManager.Close(id);
        }
    }

    /// <summary>A small project with a linked file outside its root, an additional file and an .editorconfig.</summary>
    private sealed class DriftProject : IDisposable
    {
        private readonly string _outside;

        public DriftProject()
        {
            Root = Path.Combine(TestTempRoot.Current, "drift-project-" + Guid.NewGuid().ToString("N"));
            _outside = Root + "-outside";
            Project = Path.Combine(Root, "Entry.csproj");
            Source = Path.Combine(Root, "Entry.cs");
            Linked = Path.Combine(_outside, "Linked.cs");
            Additional = Path.Combine(Root, "extra.txt");
            AnalyzerConfig = Path.Combine(Root, ".editorconfig");
            Props = Path.Combine(Root, "Directory.Build.props");
            Directory.CreateDirectory(Root);
            Directory.CreateDirectory(_outside);
            File.WriteAllText(
                Project,
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework>" +
                "<NuGetAudit>false</NuGetAudit></PropertyGroup><ItemGroup>" +
                $"<Compile Include=\"../{Path.GetFileName(_outside)}/Linked.cs\" Link=\"Linked.cs\" />" +
                "<AdditionalFiles Include=\"extra.txt\" /></ItemGroup></Project>");
            WritePadded(Source, "public class Entry { }", "//");
            WritePadded(Linked, "public class Linked { }", "//");
            WritePadded(Additional, "extra", "#");
            WritePadded(AnalyzerConfig, "root = true", "#");
            File.WriteAllText(Props, "<Project />");
        }

        public string Root { get; }
        public string Project { get; }
        public string Source { get; }
        public string Linked { get; }
        public string Additional { get; }
        public string AnalyzerConfig { get; }
        public string Props { get; }

        private static void WritePadded(string path, string content, string commentMarker) =>
            File.WriteAllBytes(path, [.. System.Text.Encoding.ASCII.GetBytes(content), .. Padding(commentMarker)]);

        public void Dispose()
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(Root);
            TestFixtureFileSystem.DeleteDirectoryIfExists(_outside);
        }
    }

    private sealed class HookTimeProvider : TimeProvider
    {
        public Action? OnRead { get; set; }

        public override DateTimeOffset GetUtcNow()
        {
            OnRead?.Invoke();
            return base.GetUtcNow();
        }
    }

    private sealed class RecordingReadGate(CancellationToken gateCancellationToken) : IWorkspaceExecutionGate
    {
        public int ReadCallCount { get; private set; }

        public string? WorkspaceId { get; private set; }

        public CancellationToken CallerCancellationToken { get; private set; }

        public async Task<T> RunReadAsync<T>(
            string workspaceId,
            Func<CancellationToken, Task<T>> action,
            CancellationToken ct)
        {
            ReadCallCount++;
            WorkspaceId = workspaceId;
            CallerCancellationToken = ct;
            return await action(gateCancellationToken).ConfigureAwait(false);
        }

        public Task<T> RunWriteAsync<T>(
            string workspaceId,
            Func<CancellationToken, Task<T>> action,
            CancellationToken ct,
            bool applyStalenessPolicy = true) => throw Unsupported(nameof(RunWriteAsync));

        public Task<T> RunLoadGateAsync<T>(
            Func<CancellationToken, Task<T>> action,
            CancellationToken ct) => throw Unsupported(nameof(RunLoadGateAsync));

        public void RemoveGate(string workspaceId) => throw Unsupported(nameof(RemoveGate));

        private static NotSupportedException Unsupported(string member) =>
            new($"Structured read dispatch must not call {member}.");
    }

    private sealed class RecordingWorkspaceDriftService(WorkspaceDriftResult result) : IWorkspaceDriftService
    {
        public string? WorkspaceId { get; private set; }

        public CancellationToken CancellationToken { get; private set; }

        public Task<WorkspaceDriftResult> CheckDriftAsync(string workspaceId, CancellationToken ct)
        {
            WorkspaceId = workspaceId;
            CancellationToken = ct;
            return Task.FromResult(result);
        }
    }
}
