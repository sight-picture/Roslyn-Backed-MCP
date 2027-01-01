using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// Covers <c>workspace-stale-after-external-edit-feedback</c>: when a tracked
/// <c>.cs</c>/<c>.csproj</c>/<c>.slnx</c> file changes on disk outside the server's apply
/// channel, <see cref="RoslynMcp.Roslyn.Services.FileWatcherService"/> must flip the
/// workspace's <c>isStale</c> flag AND record a <c>staleReason</c> of
/// <see cref="StaleReasons.ExternalEdit"/> so <c>workspace_status</c> can distinguish a
/// self-applied edit (<see cref="StaleReasons.Apply"/>) from a drift-by-external-tool.
/// Staleness policy for tools is <c>WorkspaceExecutionGate</c> + <c>ROSLYNMCP_ON_STALE</c>.
///
/// Uses an isolated sample-solution copy so real-file writes don't leak into the shared
/// fixture cache used by other tests.
/// </summary>
[TestClass]
public sealed class ExternalEditStalenessTests : IsolatedWorkspaceTestBase
{
    /// <summary>
    /// Per-attempt bound for awaiting the staleness signal off
    /// <see cref="IFileWatcherService.WaitForStaleAsync"/>. The wait is event-driven (it completes
    /// the instant the watcher flips the flag), so a slow-but-delivered OS event still passes
    /// well inside this window — this is a ceiling for a hung/never-fired watcher, not a
    /// fixed sleep. Generous because the CI host occasionally stalls under load.
    /// </summary>
    private const int WatcherFlushTimeoutMs = 5000;

    /// <summary>
    /// Number of times we re-touch the file and re-await the signal before failing. Guards the
    /// genuinely-dropped-event case: <see cref="System.IO.FileSystemWatcher"/> can silently drop
    /// a single event under buffer pressure, so one rewrite + re-wait turns a one-in-a-thousand
    /// dropped event into a pass instead of a CI-gating flake.
    /// </summary>
    private const int WatcherWriteAttempts = 3;

    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    [TestMethod]
    public void ConfigComparisonRead_DoesNotBlockUndoDeletion()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Requires Windows.");

        var configPath = Path.Combine(Path.GetTempPath(), $"roslyn-config-read-{Guid.NewGuid():N}.editorconfig");
        File.WriteAllText(configPath, "[*.cs]\nindent_size = 4\n");
        try
        {
            // Undo deletes a newly created config while the filesystem watcher can be
            // comparing its bytes. The comparison handle must permit that delete on Windows.
            using var comparison = FileWatcherService.OpenConfigReadStream(configPath);
            File.Delete(configPath);
            Assert.IsFalse(File.Exists(configPath));
        }
        finally
        {
            if (File.Exists(configPath)) File.Delete(configPath);
        }
    }

    [TestMethod]
    public void ConfigWriteTransaction_RejectsDriftBeforeAcquiringWriteHandle()
    {
        var configPath = Path.Combine(Path.GetTempPath(), $"roslyn-config-drift-{Guid.NewGuid():N}.editorconfig");
        var original = System.Text.Encoding.UTF8.GetBytes("[*.cs]\nindent_size = 4\n");
        File.WriteAllBytes(configPath, original);
        try
        {
            // The coordinator may observe original bytes before another writer changes
            // the file. The exclusive handle must verify that pre-image before writing.
            File.WriteAllText(configPath, "[*.cs]\nindent_size = 8\n");
            Assert.ThrowsExactly<EditorConfigConcurrentEditException>(() =>
                new EditorConfigFileTransaction(configPath, original));
            StringAssert.Contains(File.ReadAllText(configPath), "indent_size = 8");
        }
        finally
        {
            File.Delete(configPath);
        }
    }

    [TestMethod]
    public void FailedNewConfigWriteBeforeBytes_RemovesEmptyFileWithoutStaleness()
    {
        var root = Path.Combine(Path.GetTempPath(), $"roslyn-config-empty-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, ".editorconfig");
        using var watcher = new FileWatcherService(NullLogger<FileWatcherService>.Instance);
        var workspaceId = Guid.NewGuid().ToString("N");
        try
        {
            watcher.Watch(workspaceId, Path.Combine(root, "Sample.slnx"));
            var coordinator = (IEditorConfigWriteCoordinator)watcher;
            Assert.ThrowsExactly<IOException>(() => coordinator.RunOwnedWrite<object>(
                workspaceId, configPath, _ => throw new IOException("before write")));
            Assert.IsFalse(File.Exists(configPath));
            Assert.IsFalse(watcher.IsStale(workspaceId));
        }
        finally
        {
            watcher.Unwatch(workspaceId);
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    [DataRow(false, "create")]
    [DataRow(false, "change")]
    [DataRow(false, "delete")]
    [DataRow(true, "create")]
    [DataRow(true, "change")]
    [DataRow(true, "delete")]
    public async Task ExternalEditorConfigChange_InsideWorkspaceOrAncestor_IsExternalEdit(bool ancestor, string action)
    {
        var root = Path.Combine(Path.GetTempPath(), $"roslyn-config-watch-{Guid.NewGuid():N}");
        var workspaceRoot = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workspaceRoot);
        var solutionPath = Path.Combine(workspaceRoot, "Sample.slnx");
        await File.WriteAllTextAsync(solutionPath, "<Solution />");
        var configPath = ancestor
            ? Path.Combine(root, ".editorconfig")
            : Path.Combine(workspaceRoot, "nested", ".editorconfig");
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
        if (action != "create")
        {
            await File.WriteAllTextAsync(configPath, "[*.cs]\nindent_size = 4\n");
        }

        using var watcher = new FileWatcherService(NullLogger<FileWatcherService>.Instance);
        var workspaceId = Guid.NewGuid().ToString("N");
        try
        {
            watcher.Watch(workspaceId, solutionPath);
            if (action == "delete")
            {
                File.Delete(configPath);
            }
            else
            {
                await File.WriteAllTextAsync(configPath, "[*.cs]\nindent_size = 8\n");
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await watcher.WaitForStaleAsync(workspaceId, timeout.Token);
            Assert.AreEqual(StaleReasons.ExternalEdit, watcher.GetStaleReason(workspaceId));
        }
        finally
        {
            watcher.Unwatch(workspaceId);
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// Waits until the tree watcher has dispatched every event queued before this call. An unwatched
    /// file's Created event is reported after the service's handlers for earlier events, and a watcher
    /// dispatches serially, so no delayed event from the preceding writes can still be pending.
    /// </summary>
    private static async Task FenceAsync(RaisableWatcherFactory.RaisableWatcher tree, string root, string fenceName)
    {
        var seen = tree.ArmCreatedFence(fenceName, TimeSpan.FromSeconds(30));
        await File.WriteAllTextAsync(Path.Combine(root, fenceName), "fence");
        await seen();
    }

    /// <summary>A watched root holding an <c>src</c> directory, beside a directory outside it.</summary>
    private static async Task WithDirectoryTreeAsync(
        Action<string, string> arrange,
        Func<FileWatcherService, string, RaisableWatcherFactory.RaisableWatcher, string, string, Task> body)
    {
        var temp = Path.Combine(Path.GetTempPath(), $"roslyn-dir-move-{Guid.NewGuid():N}");
        var root = Path.Combine(temp, "workspace");
        var outside = Path.Combine(temp, "outside");
        Directory.CreateDirectory(Path.Combine(root, "src"));
        Directory.CreateDirectory(outside);
        arrange(root, outside);
        var factory = new RaisableWatcherFactory();
        using var watcher = new FileWatcherService(NullLogger<FileWatcherService>.Instance, factory.Create);
        var workspaceId = Guid.NewGuid().ToString("N");
        try
        {
            watcher.Watch(workspaceId, Path.Combine(root, "Sample.slnx"));
            await body(watcher, workspaceId, factory.Tree(root), root, outside);
        }
        finally
        {
            watcher.Unwatch(workspaceId);
            Directory.Delete(temp, recursive: true);
        }
    }

    private static void WriteProbe(string directory, string name)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, name), "// probe");
    }

    private static async Task AssertMarkedExternalEditAsync(FileWatcherService watcher, string workspaceId)
    {
        using var timeout = new CancellationTokenSource(WatcherFlushTimeoutMs);
        await watcher.WaitForStaleAsync(workspaceId, timeout.Token);
        Assert.AreEqual(StaleReasons.ExternalEdit, watcher.GetStaleReason(workspaceId));
    }

    [TestMethod]
    [DataRow("rename")]
    [DataRow("move-out")]
    [DataRow("move-in")]
    [DataRow("untracked")]
    public async Task DirectoryMove_MarksStaleOnlyWhenTrackedFilesMove(string move)
    {
        await WithDirectoryTreeAsync(
            (root, outside) => WriteProbe(
                move == "move-in" ? Path.Combine(outside, "A") : Path.Combine(root, "src", "A"),
                move == "untracked" ? "Notes.txt" : "X.cs"),
            async (watcher, workspaceId, tree, root, outside) =>
            {
                var generation = watcher.CaptureBaseline(workspaceId, CancellationToken.None);
                Assert.IsTrue(watcher.ClearStaleIfLoadInputsUnchanged(workspaceId, generation));
                Assert.IsFalse(watcher.IsStale(workspaceId), "Precondition: nothing changed since the watch.");

                var source = Path.Combine(root, "src", "A");
                var renamed = Path.Combine(root, "src", "B");
                switch (move)
                {
                    case "move-out":
                        Directory.Move(source, Path.Combine(outside, "A"));
                        break;
                    case "move-in":
                        Directory.Move(Path.Combine(outside, "A"), renamed);
                        break;
                    default:
                        Directory.Move(source, renamed);
                        break;
                }

                if (move == "untracked")
                {
                    await FenceAsync(tree, root, "Fence1.txt");
                    Assert.IsFalse(watcher.IsStale(workspaceId), "A directory without tracked files changes no input.");
                    return;
                }

                await AssertMarkedExternalEditAsync(watcher, workspaceId);
                var reload = watcher.CaptureBaseline(workspaceId, CancellationToken.None);
                Assert.IsTrue(watcher.ClearStaleIfLoadInputsUnchanged(workspaceId, reload),
                    "A reload that read the moved tree must clear the flag.");
            });
    }

    [TestMethod]
    public async Task DirectoryRemovedWithoutBaseline_MarksStale()
    {
        await WithDirectoryTreeAsync(
            (root, _) => WriteProbe(Path.Combine(root, "src", "A"), "X.cs"),
            async (watcher, workspaceId, _, root, outside) =>
            {
                Directory.Move(Path.Combine(root, "src", "A"), Path.Combine(outside, "A"));
                await AssertMarkedExternalEditAsync(watcher, workspaceId);
            });
    }

    [TestMethod]
    public async Task DirectoryRemovedAfterPendingCapture_KeepsStale()
    {
        await WithDirectoryTreeAsync(
            (_, _) => { },
            async (watcher, workspaceId, tree, root, outside) =>
            {
                watcher.CaptureBaseline(workspaceId, CancellationToken.None);
                var added = Path.Combine(root, "src", "B");
                WriteProbe(added, "Y.cs");
                await FenceAsync(tree, root, "Fence1.txt");
                var reload = watcher.CaptureBaseline(workspaceId, CancellationToken.None);

                Directory.Move(added, Path.Combine(outside, "B"));
                await FenceAsync(tree, root, "Fence2.txt");

                Assert.IsFalse(watcher.ClearStaleIfLoadInputsUnchanged(workspaceId, reload),
                    "Files only the pending reload captured are gone, so its clear must be refused.");
            });
    }

    [TestMethod]
    public async Task FailedOwnedEditorConfigWrite_TracksOnlyActualByteChanges()
    {
        var root = Path.Combine(Path.GetTempPath(), $"roslyn-config-failure-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var solutionPath = Path.Combine(root, "Sample.slnx");
        var configPath = Path.Combine(root, ".editorconfig");
        await File.WriteAllTextAsync(solutionPath, "<Solution />");
        await File.WriteAllTextAsync(configPath, "[*.cs]\nindent_size = 4\n");
        var factory = new RaisableWatcherFactory();
        using var watcher = new FileWatcherService(NullLogger<FileWatcherService>.Instance, factory.Create);
        var coordinator = (IEditorConfigWriteCoordinator)watcher;
        var workspaceId = Guid.NewGuid().ToString("N");
        try
        {
            watcher.Watch(workspaceId, solutionPath);
            var tree = factory.Tree(root);
            Assert.ThrowsExactly<IOException>(() => coordinator.RunOwnedWrite<object>(workspaceId, configPath,
                transaction =>
                {
                    transaction.WriteBytes(System.Text.Encoding.UTF8.GetBytes("[*.cs]\nindent_size = 4\n"));
                    throw new IOException("after identical bytes");
                }));
            Assert.IsFalse(watcher.IsStale(workspaceId));
            await FenceAsync(tree, root, "Fence1.txt");
            Assert.IsFalse(watcher.IsStale(workspaceId), "A delayed event for unchanged bytes must also be ignored.");

            Assert.ThrowsExactly<IOException>(() => coordinator.RunOwnedWrite<object>(workspaceId, configPath,
                transaction =>
                {
                    transaction.WriteBytes(System.Text.Encoding.UTF8.GetBytes("[*.cs]\nindent_size = 8\n"));
                    throw new IOException("after write");
                }));
            Assert.AreEqual("[*.cs]\nindent_size = 4\n", await File.ReadAllTextAsync(configPath));
            Assert.IsFalse(watcher.IsStale(workspaceId), "A restored failed write has no lasting mutation.");
            await FenceAsync(tree, root, "Fence2.txt");
            Assert.IsFalse(watcher.IsStale(workspaceId));

            Assert.ThrowsExactly<EditorConfigUnrecoveredWriteException>(() =>
                coordinator.RunOwnedWrite<object>(workspaceId, configPath, transaction =>
                {
                    transaction.WriteBytes(System.Text.Encoding.UTF8.GetBytes("[*.cs]\nindent_size = 8\n"));
                    transaction.Dispose(); // Deterministically prevent compensation after a partial write.
                    throw new IOException("after write with failed restoration");
                }));
            Assert.AreEqual(StaleReasons.Apply, watcher.GetStaleReason(workspaceId),
                "An unrecovered owned write must remain attributable to Apply.");
            Assert.AreEqual("[*.cs]\nindent_size = 8\n", await File.ReadAllTextAsync(configPath));
        }
        finally
        {
            watcher.Unwatch(workspaceId);
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task OwnedEditorConfigWrite_DoesNotMaskLaterDifferentExternalBytes()
    {
        var root = Path.Combine(Path.GetTempPath(), $"roslyn-config-race-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var solutionPath = Path.Combine(root, "Sample.slnx");
        var configPath = Path.Combine(root, ".editorconfig");
        await File.WriteAllTextAsync(solutionPath, "<Solution />");
        using var watcher = new FileWatcherService(NullLogger<FileWatcherService>.Instance);
        var coordinator = (IEditorConfigWriteCoordinator)watcher;
        var workspaceId = Guid.NewGuid().ToString("N");
        try
        {
            watcher.Watch(workspaceId, solutionPath);
            coordinator.RunOwnedWrite(workspaceId, configPath, transaction =>
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes("[*.cs]\nindent_size = 4\n");
                transaction.WriteBytes(bytes);
                return true;
            });
            Assert.AreEqual(StaleReasons.Apply, watcher.GetStaleReason(workspaceId));

            // A later write with different bytes is genuine drift even though this path was
            // previously owned and its first watcher event may still be queued.
            await File.WriteAllTextAsync(configPath, "[*.cs]\nindent_size = 8\n");
            Assert.IsTrue(SpinWait.SpinUntil(
                () => watcher.GetStaleReason(workspaceId) == StaleReasons.ExternalEdit,
                TimeSpan.FromSeconds(5)));

            coordinator.RunOwnedWrite(workspaceId, configPath, transaction =>
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes("[*.cs]\nindent_size = 2\n");
                transaction.WriteBytes(bytes);
                return true;
            });
            Assert.AreEqual(StaleReasons.ExternalEdit, watcher.GetStaleReason(workspaceId),
                "An owned write must not erase a prior external-edit finding.");
        }
        finally
        {
            watcher.Unwatch(workspaceId);
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task OwnedEditorConfigWrite_WindowsConcurrentReplacementCannotOverwriteLockedFile()
    {
        // POSIX permits another writer to open the held inode. The Linux pathname
        // replacement invariant is covered by OwnedEditorConfigWrite_PosixRenameReplacementRefusesSuccess.
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Requires Windows.");

        var root = Path.Combine(Path.GetTempPath(), $"roslyn-config-replace-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var solutionPath = Path.Combine(root, "Sample.slnx");
        var configPath = Path.Combine(root, ".editorconfig");
        await File.WriteAllTextAsync(solutionPath, "<Solution />");
        using var watcher = new FileWatcherService(NullLogger<FileWatcherService>.Instance);
        var coordinator = (IEditorConfigWriteCoordinator)watcher;
        var workspaceId = Guid.NewGuid().ToString("N");
        try
        {
            watcher.Watch(workspaceId, solutionPath);
            coordinator.RunOwnedWrite(workspaceId, configPath, transaction =>
            {
                var intended = System.Text.Encoding.UTF8.GetBytes("[*.cs]\nindent_size = 4\n");
                Assert.ThrowsExactly<IOException>(() =>
                {
                    using var competing = new FileStream(configPath, FileMode.Open, FileAccess.Write,
                        FileShare.ReadWrite | FileShare.Delete);
                    competing.Write(System.Text.Encoding.UTF8.GetBytes("[*.cs]\nindent_size = 8\n"));
                });
                transaction.WriteBytes(intended);
                return true;
            });
            Assert.AreEqual(StaleReasons.Apply, watcher.GetStaleReason(workspaceId));
            await File.WriteAllTextAsync(configPath, "[*.cs]\nindent_size = 8\n");
            Assert.IsTrue(SpinWait.SpinUntil(
                () => watcher.GetStaleReason(workspaceId) == StaleReasons.ExternalEdit,
                TimeSpan.FromSeconds(5)));
        }
        finally
        {
            watcher.Unwatch(workspaceId);
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void OwnedEditorConfigWrite_PosixSameInodeEditBeforeWriteIsExternalEdit()
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("Requires Linux.");

        var root = Path.Combine(Path.GetTempPath(), $"roslyn-config-inode-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, ".editorconfig");
        File.WriteAllText(configPath, "[*.cs]\nindent_size = 4\n");
        using var watcher = new FileWatcherService(NullLogger<FileWatcherService>.Instance);
        var workspaceId = Guid.NewGuid().ToString("N");
        try
        {
            watcher.Watch(workspaceId, Path.Combine(root, "Sample.slnx"));
            var coordinator = (IEditorConfigWriteCoordinator)watcher;
            Assert.ThrowsExactly<EditorConfigConcurrentEditException>(() =>
                coordinator.RunOwnedWrite(workspaceId, configPath, transaction =>
                {
                    // Linux permits a noncooperating writer on the held inode.
                    using (var competing = new FileStream(configPath, FileMode.Open, FileAccess.Write,
                        FileShare.ReadWrite | FileShare.Delete))
                    {
                        competing.SetLength(0);
                        competing.Write(System.Text.Encoding.UTF8.GetBytes("[*.cs]\nindent_size = 8\n"));
                    }
                    transaction.WriteBytes(System.Text.Encoding.UTF8.GetBytes("[*.cs]\nindent_size = 2\n"));
                    return true;
                }));
            Assert.AreEqual(StaleReasons.ExternalEdit, watcher.GetStaleReason(workspaceId));
            StringAssert.Contains(File.ReadAllText(configPath), "indent_size = 8");
        }
        finally
        {
            watcher.Unwatch(workspaceId);
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void OwnedEditorConfigWrite_PosixRenameReplacementRefusesSuccess()
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("Requires Linux.");

        var root = Path.Combine(Path.GetTempPath(), $"roslyn-config-rename-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, ".editorconfig");
        var replacementPath = Path.Combine(root, "replacement.editorconfig");
        File.WriteAllText(configPath, "[*.cs]\nindent_size = 4\n");
        File.WriteAllText(replacementPath, "[*.cs]\nindent_size = 8\n");
        using var watcher = new FileWatcherService(NullLogger<FileWatcherService>.Instance);
        var workspaceId = Guid.NewGuid().ToString("N");
        try
        {
            watcher.Watch(workspaceId, Path.Combine(root, "Sample.slnx"));
            var coordinator = (IEditorConfigWriteCoordinator)watcher;
            Assert.ThrowsExactly<EditorConfigConcurrentEditException>(() =>
                coordinator.RunOwnedWrite(workspaceId, configPath, transaction =>
                {
                    // POSIX rename can replace the pathname while the transaction still
                    // owns its old inode. A subsequent write updates only that unlinked inode.
                    File.Move(replacementPath, configPath, overwrite: true);
                    transaction.WriteBytes(System.Text.Encoding.UTF8.GetBytes("[*.cs]\nindent_size = 2\n"));
                    return true;
                }));
            Assert.AreEqual(StaleReasons.ExternalEdit, watcher.GetStaleReason(workspaceId));
            StringAssert.Contains(File.ReadAllText(configPath), "indent_size = 8");
        }
        finally
        {
            watcher.Unwatch(workspaceId);
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// Core validation scenario from the plan: load workspace → write to a tracked
    /// <c>.cs</c> via <see cref="System.IO.File"/> (simulating Claude Code's <c>Edit</c> tool
    /// writing outside the server apply channel) → <c>workspace_status</c> must report
    /// <c>isStale=true, staleReason="external-edit"</c>.
    /// </summary>
    [TestMethod]
    public async Task ExternalCsFileWrite_FlipsIsStale_AndSetsReasonToExternalEdit()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync(CancellationToken.None);

        var initialStatus = WorkspaceManager.GetStatus(workspace.WorkspaceId);
        Assert.IsFalse(initialStatus.IsStale, "Precondition: a freshly loaded workspace is not stale.");
        Assert.IsNull(initialStatus.StaleReason, "Precondition: staleReason is null on a fresh load.");

        var trackedFile = workspace.GetPath("SampleLib", "Dog.cs");
        Assert.IsTrue(File.Exists(trackedFile), "Precondition: sample fixture must include SampleLib/Dog.cs.");

        // Simulate an external tool (e.g. Claude Code's Edit tool) overwriting the file via
        // direct disk IO — no MSBuildWorkspace.TryApplyChanges, no server EditService path.
        var original = await File.ReadAllTextAsync(trackedFile, CancellationToken.None);
        var mutated = original + $"\n// external-edit probe {Guid.NewGuid():N}\n";
        await File.WriteAllTextAsync(trackedFile, mutated, CancellationToken.None);

        try
        {
            await WaitForStaleAsync(workspace.WorkspaceId, trackedFile, CancellationToken.None);

            var status = WorkspaceManager.GetStatus(workspace.WorkspaceId);
            Assert.IsTrue(status.IsStale,
                "FileSystemWatcher must flip isStale=true after an external .cs write.");
            Assert.AreEqual(StaleReasons.ExternalEdit, status.StaleReason,
                "Watcher-driven marks must attribute to 'external-edit' — the reason a write-preview tool will refuse on.");
        }
        finally
        {
            // Restore so IsolatedWorkspaceScope's directory cleanup doesn't have to reason
            // about the mutation (the copy is disposable anyway, but explicit is kinder).
            await File.WriteAllTextAsync(trackedFile, original, CancellationToken.None);
        }
    }

    /// <summary>
    /// After <c>workspace_reload</c> clears the stale flag, the reason must reset to
    /// <see langword="null"/>. This is the "caller accepted the external edit and reloaded"
    /// recovery path.
    /// </summary>
    [TestMethod]
    public async Task WorkspaceReload_ClearsStaleReason()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync(CancellationToken.None);

        var trackedFile = workspace.GetPath("SampleLib", "Dog.cs");
        var original = await File.ReadAllTextAsync(trackedFile, CancellationToken.None);
        var mutated = original + $"\n// external-edit probe {Guid.NewGuid():N}\n";
        await File.WriteAllTextAsync(trackedFile, mutated, CancellationToken.None);

        try
        {
            await WaitForStaleAsync(workspace.WorkspaceId, trackedFile, CancellationToken.None);
            Assert.AreEqual(StaleReasons.ExternalEdit,
                WorkspaceManager.GetStaleReason(workspace.WorkspaceId));

            await WorkspaceManager.ReloadAsync(workspace.WorkspaceId, CancellationToken.None);

            var status = WorkspaceManager.GetStatus(workspace.WorkspaceId);
            Assert.IsFalse(status.IsStale, "Reload must clear the stale flag.");
            Assert.IsNull(status.StaleReason, "Reload must clear the reason alongside the flag.");
        }
        finally
        {
            await File.WriteAllTextAsync(trackedFile, original, CancellationToken.None);
        }
    }

    /// <summary>
    /// <c>workspace_status</c>'s staleReason field must be omitted on the wire (via
    /// <c>WhenWritingNull</c>) when not stale. This keeps the shape backwards compatible for
    /// clients that parsed the pre-bundle DTO.
    /// </summary>
    [TestMethod]
    public async Task WorkspaceStatus_SerializesWithoutStaleReason_WhenNotStale()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync(CancellationToken.None);

        var status = WorkspaceManager.GetStatus(workspace.WorkspaceId);
        Assert.IsFalse(status.IsStale);
        Assert.IsNull(status.StaleReason);

        var json = System.Text.Json.JsonSerializer.Serialize(status);
        Assert.IsFalse(
            json.Contains("staleReason", StringComparison.Ordinal),
            "staleReason must be omitted from the wire shape when null — keep the field backwards compatible.");
    }

    [TestMethod]
    [DataRow(".roslynmcp-fork-authored")]
    [DataRow(".roslynmcp-fork-20000101T000000000Z")]
    [DataRow(".roslynmcp-fork-20000101T000000000X-authored")]
    [DataRow(".ordinary-hidden")]
    public async Task AuthoredHiddenStorageLookalike_RemainsAnExternalEdit(string directory)
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync(CancellationToken.None);
        var path = workspace.GetPath(directory, "Authored.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "// authored external source", CancellationToken.None);
        await WaitForStaleAsync(workspace.WorkspaceId, path, CancellationToken.None);
        Assert.AreEqual(StaleReasons.ExternalEdit, WorkspaceManager.GetStaleReason(workspace.WorkspaceId));
    }

    /// <summary>
    /// Writes to a <c>.cs</c> file inside a simulated worktree subdirectory
    /// (<c>.worktrees/agent-xxx/</c>) must NOT flip the primary workspace's
    /// <c>IsStale</c> flag. This guards the cross-workspace contamination scenario where
    /// workspace A monitors <c>C:\Repo\</c> recursively and worktree workspace B lives under
    /// <c>C:\Repo\.worktrees\agent-xxx\</c> — every <c>apply_*</c> write to B previously
    /// triggered a spurious stale-reload on A.
    /// </summary>
    [TestMethod]
    public async Task WorktreeSubdirectoryWrite_DoesNotFlipIsStale_OnPrimaryWorkspace()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync(CancellationToken.None);

        var initialStatus = WorkspaceManager.GetStatus(workspace.WorkspaceId);
        Assert.IsFalse(initialStatus.IsStale, "Precondition: a freshly loaded workspace is not stale.");

        // Create a simulated worktree subdirectory under the workspace root — this mirrors
        // the layout where a parallel worktree workspace lives at
        // <solutionRoot>/.worktrees/agent-xxx/Solution.slnx
        var worktreePath = workspace.GetPath(".worktrees", "agent-xxx");
        Directory.CreateDirectory(worktreePath);

        try
        {
            // Write a .cs file inside .worktrees/agent-xxx/ — must NOT flip isStale on workspace A.
            var worktreeFile = Path.Combine(worktreePath, $"WorktreeProbe{Guid.NewGuid():N}.cs");
            await File.WriteAllTextAsync(worktreeFile, "// worktree workspace probe\nnamespace Probe;\n", CancellationToken.None);

            // Wait up to WatcherFlushTimeoutMs for any spurious watcher event that would flip the flag.
            await Task.Delay(WatcherFlushTimeoutMs, CancellationToken.None).ConfigureAwait(false);

            var status = WorkspaceManager.GetStatus(workspace.WorkspaceId);
            Assert.IsFalse(status.IsStale,
                "Writes under .worktrees/ must not contaminate the primary workspace's isStale flag. " +
                "Ensure ShouldIgnorePath excludes paths containing a .worktrees directory segment.");
        }
        finally
        {
            if (Directory.Exists(worktreePath))
                Directory.Delete(worktreePath, recursive: true);
        }
    }

    /// <summary>
    /// Awaits the watcher's actual staleness signal via
    /// <see cref="IFileWatcherService.WaitForStaleAsync"/> rather than polling a wall-clock
    /// window, so a slow-but-delivered OS event passes deterministically. To survive the
    /// genuinely-dropped-event case (<see cref="System.IO.FileSystemWatcher"/> can drop a single
    /// event under buffer pressure), it re-touches <paramref name="trackedFile"/> and re-awaits
    /// up to <see cref="WatcherWriteAttempts"/> times before failing — so only a watcher that
    /// never fires across multiple writes (a real regression) fails the test.
    /// </summary>
    /// <param name="workspaceId">Workspace whose staleness flag to await.</param>
    /// <param name="trackedFile">
    /// The tracked file already mutated by the caller. Re-touched on a dropped event to re-arm
    /// the watcher; its content is preserved (the caller's <c>finally</c> restores the original).
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    private static async Task WaitForStaleAsync(string workspaceId, string trackedFile, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= WatcherWriteAttempts; attempt++)
        {
            try
            {
                using var timeout = new CancellationTokenSource(WatcherFlushTimeoutMs);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
                await FileWatcher.WaitForStaleAsync(workspaceId, linked.Token).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // This attempt's bound elapsed without the watcher firing — likely a dropped OS
                // event. Re-touch the file (appending file-type-neutral trailing whitespace) to
                // re-arm the watcher, then re-await. A watcher that never fires across all attempts
                // is a real regression.
                if (attempt == WatcherWriteAttempts)
                {
                    break;
                }

                var current = await File.ReadAllTextAsync(trackedFile, ct).ConfigureAwait(false);
                await File.WriteAllTextAsync(
                    trackedFile,
                    current + new string(' ', attempt) + "\n",
                    ct).ConfigureAwait(false);
            }
        }

        Assert.Fail(
            $"FileSystemWatcher did not flip isStale across {WatcherWriteAttempts} writes " +
            $"(each awaited up to {WatcherFlushTimeoutMs} ms). The watcher likely isn't registered " +
            "against the path — a dropped single event would have been recovered by the re-touch.");
    }
}

/// <summary>
/// Direct (no real OS file events) unit coverage of the
/// <see cref="IFileWatcherService.WaitForStaleAsync"/> ↔ <see cref="FileWatcherService.ClearStale"/>
/// concurrency seam in <see cref="FileWatcherService"/>. A caller parks on
/// <c>WaitForStaleAsync</c> waiting for a not-yet-stale workspace to flip; a concurrent
/// <c>ClearStale</c> (e.g. a reload settling) re-arms the internal signal. The parked awaiter
/// MUST be released deterministically — the re-arm cancels the pending stale-wait — rather than
/// being stranded on the now-orphaned <see cref="System.Threading.Tasks.TaskCompletionSource"/>
/// until the caller's own <see cref="System.Threading.CancellationToken"/> deadline elapses.
/// </summary>
[TestClass]
public sealed class FileWatcherClearStaleAwaiterTests
{
    [TestMethod]
    public async Task WorkspaceRootInsideWorktrees_TrackedEditStillMarksStale()
    {
        var tempParent = Path.Combine(Path.GetTempPath(), $"rmcp-fw-root-{Guid.NewGuid():N}");
        var worktreeRoot = Path.Combine(tempParent, ".worktrees", "agent-1");
        Directory.CreateDirectory(worktreeRoot);
        var workspacePath = Path.Combine(worktreeRoot, "Sentinel.slnx");
        await File.WriteAllTextAsync(workspacePath, "<Solution />", CancellationToken.None);

        try
        {
            using var watcher = new FileWatcherService(NullLogger<FileWatcherService>.Instance);
            const string workspaceId = "ws-inside-worktree";
            watcher.Watch(workspaceId, workspacePath);

            var trackedPath = Path.Combine(worktreeRoot, "Tracked.cs");
            await File.WriteAllTextAsync(
                trackedPath,
                "namespace WorktreeProbe; internal sealed class Tracked { }",
                CancellationToken.None);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await watcher.WaitForStaleAsync(workspaceId, timeout.Token).ConfigureAwait(false);
            Assert.IsTrue(watcher.IsStale(workspaceId),
                "The worktree root's ancestry must not suppress events for files inside that workspace.");
            Assert.AreEqual(StaleReasons.ExternalEdit, watcher.GetStaleReason(workspaceId));
        }
        finally
        {
            Directory.Delete(tempParent, recursive: true);
        }
    }

    /// <summary>
    /// Regression for <c>filewatcher-waitforstale-clearstale-stranded-awaiter</c>: an awaiter parked
    /// on <see cref="FileWatcherService.WaitForStaleAsync"/> for a non-stale entry must be released
    /// when <see cref="FileWatcherService.ClearStale"/> re-arms the signal, instead of hanging on
    /// the replaced <see cref="System.Threading.Tasks.TaskCompletionSource"/> until its own
    /// cancellation deadline.
    ///
    /// Pre-fix this fails: <c>ClearStale</c> swapped in a fresh TCS without completing the outgoing
    /// one, so the parked task stayed pending forever. Post-fix the re-arm cancels the outgoing TCS
    /// — the contractually-documented outcome for an abandoned stale-wait.
    ///
    /// The assertion is deliberately timer-free. <c>ClearStale</c> calls
    /// <c>TaskCompletionSource.TrySetCanceled()</c> on the calling thread under the entry's reason
    /// lock, and a TCS's task state transitions synchronously with that call — the
    /// <c>RunContinuationsAsynchronously</c> flag defers only the scheduling of registered
    /// continuations, never the <c>IsCompleted</c>/<c>IsCanceled</c> property reads. So this test
    /// reads that state directly the instant <c>ClearStale</c> returns instead of awaiting a
    /// wall-clock bound; the old bounded await was a thread-pool-scheduling dependency and the
    /// cause of the registered flake (see <c>ai_docs/known-flakes.md</c> history), not a defect in
    /// <see cref="FileWatcherService"/>.
    ///
    /// <see cref="CancellationToken.None"/> at the park site is load-bearing for that: with a
    /// cancelable token <c>WaitForStaleAsync</c> hands back a <c>Task.WaitAsync</c> wrapper that
    /// resolves via a thread-pool continuation, whose state genuinely lags the underlying signal.
    /// </summary>
    [TestMethod]
    public async Task ClearStale_ReleasesAwaiterParkedOnPriorSignal_RatherThanStrandingIt()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"rmcp-fw-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        // FileWatcherService.Watch derives the watched directory from the parent of the supplied
        // path, so point it at a sentinel file inside the temp dir. The file need not exist — only
        // its parent directory must, which Watch verifies before registering the entry.
        var workspacePath = Path.Combine(tempDir, "Sentinel.slnx");

        var watcher = new FileWatcherService(NullLogger<FileWatcherService>.Instance);
        await FixtureCleanupScope.RunAsync(async () =>
        {
            const string workspaceId = "ws-clearstale-awaiter";
            watcher.Watch(workspaceId, workspacePath);

            Assert.IsFalse(
                watcher.IsStale(workspaceId),
                "Precondition: a freshly-watched entry is not stale, so WaitForStaleAsync parks.");

            // Park on the current signal. CancellationToken.None is deliberate: it makes
            // WaitForStaleAsync return the raw signal task rather than a Task.WaitAsync wrapper, so
            // the task's state flips synchronously inside ClearStale and is assertable without any
            // timer. Passing a cancelable token here would reintroduce the scheduling race.
            var parked = watcher.WaitForStaleAsync(workspaceId, CancellationToken.None);
            Assert.IsFalse(
                parked.IsCompleted,
                "Precondition: the awaiter is genuinely parked (entry is not stale yet).");

            // ClearStale re-arms the signal. The outgoing TCS the awaiter holds must be
            // completed/canceled by this call, synchronously, before it returns.
            watcher.ClearStale(workspaceId);

            // Pass/fail is decided here, by a synchronous state read with no scheduling dependency.
            Assert.IsTrue(
                parked.IsCompleted,
                "ClearStale must resolve the awaiter parked on the prior signal synchronously, " +
                "before it returns; the task was still pending, so the outgoing " +
                "TaskCompletionSource was replaced without being completed/canceled (the " +
                "stranded-awaiter regression).");
            Assert.IsTrue(
                parked.IsCanceled,
                "A re-arm (ClearStale) abandons the pending stale-wait, so the awaiter should be " +
                "canceled — not completed-as-stale, which would be a spurious wakeup since the " +
                "entry is now clean (IsStale=false, StaleReason=null).");

            // Non-gating hang-guard. The assertions above already decided the outcome, so on a
            // passing run this completes instantly; it stays to observe the task (an unexpected
            // fault surfaces here instead of going unobserved) and, being bounded, can only ever
            // fail the run rather than hang it.
            try
            {
                await parked.WaitAsync(TimeSpan.FromSeconds(30));
            }
            catch (OperationCanceledException)
            {
                // Expected path: the re-arm canceled the abandoned stale-wait.
            }
        }, () => CleanupWatchedRootAsync(watcher.Dispose,
            () => TestFixtureFileSystem.DeleteDirectoryIfExists(tempDir)));
    }

    private static ValueTask CleanupWatchedRootAsync(Action disposeWatcher, Action deleteRoot) =>
        CleanupFailureCollector.RunAsync(
            "Failed to dispose a fixture watcher or delete its owned root.",
            CleanupFailureCollector.FromAction(disposeWatcher),
            CleanupFailureCollector.FromAction(deleteRoot));

    [TestMethod]
    public async Task WatchedRootCleanup_DisposesWatcherBeforeDeletingRoot()
    {
        var order = new List<string>();
        await CleanupWatchedRootAsync(
            () => order.Add("dispose"),
            () =>
            {
                CollectionAssert.AreEqual(new[] { "dispose" }, order);
                order.Add("delete");
            });
        CollectionAssert.AreEqual(new[] { "dispose", "delete" }, order);
    }

    [TestMethod]
    public async Task WatchedRootCleanup_AttemptsDeletionAfterWatcherDisposalFails()
    {
        var deleted = false;
        var failure = await Assert.ThrowsExactlyAsync<AggregateException>(async () =>
            await CleanupWatchedRootAsync(
                () => throw new IOException("watcher disposal failed"),
                () => deleted = true));

        Assert.IsTrue(deleted);
        Assert.IsInstanceOfType<IOException>(failure.InnerExceptions.Single());
    }

    [TestMethod]
    public async Task WatchedRootCleanup_FailureSurvivesFixtureScope()
    {
        var deleted = false;
        var failure = await Assert.ThrowsExactlyAsync<AggregateException>(() =>
            FixtureCleanupScope.RunAsync(
                () => Task.CompletedTask,
                () => CleanupWatchedRootAsync(
                    () => throw new IOException("watcher disposal failed"),
                    () => deleted = true)));

        Assert.IsTrue(deleted);
        Assert.IsInstanceOfType<AggregateException>(failure.InnerExceptions.Single());
    }
}

/// <summary>
/// Direct (no real OS file events) unit coverage of
/// <see cref="IFileWatcherService.ClearStaleIfLoadInputsUnchanged"/>
/// (<c>reload-clearstale-swallows-midreload-watcher-event</c>): a reload must not wipe an
/// ExternalEdit on a file that no longer matches what it recorded before loading, but must clear one
/// that does. File events are replayed through <c>RecordFileChange</c>.
/// </summary>
[TestClass]
public sealed class FileWatcherExternalEditSinceTests
{
    private const string WorkspaceId = "ws-inputs";

    // The probe lives in the watched root, but the OS watchers listen to an unrelated directory, so
    // only the recorded events reach the service.
    private static void WithWatchedWorkspace(Action<FileWatcherService, string> body)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"rmcp-fw-inputs-{Guid.NewGuid():N}");
        var quiet = tempDir + "-quiet";
        Directory.CreateDirectory(tempDir);
        Directory.CreateDirectory(quiet);
        try
        {
            using var watcher = new FileWatcherService(
                NullLogger<FileWatcherService>.Instance, _ => new FileSystemWatcher(quiet));
            watcher.Watch(WorkspaceId, Path.Combine(tempDir, "Sentinel.slnx"));
            var probe = Path.Combine(tempDir, "Probe.cs");
            File.WriteAllText(probe, "// probe");
            body(watcher, probe);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
            Directory.Delete(quiet, recursive: true);
        }
    }

    private static long Capture(FileWatcherService watcher) =>
        watcher.CaptureBaseline(WorkspaceId, CancellationToken.None);

    [TestMethod]
    public void UnchangedSinceCapture_Clears()
    {
        WithWatchedWorkspace((watcher, probe) =>
        {
            var generation = Capture(watcher);
            watcher.RecordFileChange(WorkspaceId, probe);

            Assert.IsTrue(watcher.ClearStaleIfLoadInputsUnchanged(WorkspaceId, generation));
            Assert.IsFalse(watcher.IsStale(WorkspaceId));
            Assert.IsNull(watcher.GetStaleReason(WorkspaceId));
        });
    }

    [TestMethod]
    [DataRow("content")]
    [DataRow("write-time")]
    public void ChangedAfterCapture_KeepsFlagReasonAndSignal(string change)
    {
        WithWatchedWorkspace((watcher, probe) =>
        {
            var generation = Capture(watcher);
            if (change == "content")
                File.WriteAllText(probe, "// changed");
            else
                File.SetLastWriteTimeUtc(probe, DateTime.UtcNow.AddHours(-1));
            watcher.RecordFileChange(WorkspaceId, probe);

            Assert.IsFalse(watcher.ClearStaleIfLoadInputsUnchanged(WorkspaceId, generation));

            Assert.IsTrue(watcher.IsStale(WorkspaceId));
            Assert.AreEqual(StaleReasons.ExternalEdit, watcher.GetStaleReason(WorkspaceId));
            // A skipped clear must not cancel (or strand) the stale signal: still completed successfully.
            Assert.IsTrue(watcher.WaitForStaleAsync(WorkspaceId, CancellationToken.None).IsCompletedSuccessfully);
        });
    }

    [TestMethod]
    public void SkippedClearThenSettledClear_RearmsSignalForNewWaiters()
    {
        WithWatchedWorkspace((watcher, probe) =>
        {
            var generation = Capture(watcher);
            watcher.MarkStale(WorkspaceId, StaleReasons.ExternalEdit);
            Assert.IsFalse(watcher.ClearStaleIfLoadInputsUnchanged(WorkspaceId, generation));

            Assert.IsTrue(watcher.ClearStaleIfLoadInputsUnchanged(WorkspaceId, Capture(watcher)));
            Assert.IsFalse(watcher.IsStale(WorkspaceId));

            var parked = watcher.WaitForStaleAsync(WorkspaceId, CancellationToken.None);
            Assert.IsFalse(parked.IsCompleted, "A cleared entry must park new waiters on a fresh signal.");
            watcher.MarkStale(WorkspaceId, StaleReasons.ExternalEdit);
            Assert.IsTrue(parked.IsCompletedSuccessfully, "The fresh signal must fire on the next stale mark.");
        });
    }

    [TestMethod]
    public void ClearResetsMarks_SoTheyDoNotLeakIntoTheNextWindow()
    {
        WithWatchedWorkspace((watcher, probe) =>
        {
            var generation = Capture(watcher);
            watcher.RecordFileChange(WorkspaceId, probe);
            Assert.IsTrue(watcher.ClearStaleIfLoadInputsUnchanged(WorkspaceId, generation));

            File.WriteAllText(probe, "// changed");
            watcher.MarkStale(WorkspaceId, StaleReasons.Apply);

            Assert.IsTrue(watcher.ClearStaleIfLoadInputsUnchanged(WorkspaceId, generation),
                "An Apply-only window must clear: no external edit remains recorded.");
        });
    }

    /// <summary>Pins the <c>staleReason</c> values the <see cref="StaleReasons"/> contract declares.</summary>
    [TestMethod]
    public void StaleReasons_PublicConstants_AreExactlyExternalEditAndApply()
    {
        var values = typeof(StaleReasons)
            .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(field => field.IsLiteral)
            .Select(field => (string)field.GetRawConstantValue()!)
            .ToArray();

        CollectionAssert.AreEquivalent(new[] { "external-edit", "apply" }, values);
    }

    [TestMethod]
    public void ServerAttributedMark_NeverBlocksTheClear()
    {
        WithWatchedWorkspace((watcher, probe) =>
        {
            var generation = Capture(watcher);
            watcher.MarkStale(WorkspaceId, StaleReasons.Apply);

            Assert.IsTrue(watcher.ClearStaleIfLoadInputsUnchanged(WorkspaceId, generation));
            Assert.IsFalse(watcher.IsStale(WorkspaceId));
            Assert.IsNull(watcher.GetStaleReason(WorkspaceId));
        });
    }

    [TestMethod]
    [DataRow("delete")]
    [DataRow("rename")]
    public void RemovedAfterCapture_KeepsStale(string removal)
    {
        WithWatchedWorkspace((watcher, probe) =>
        {
            var generation = Capture(watcher);
            if (removal == "delete")
                File.Delete(probe);
            else
                File.Move(probe, probe + ".renamed");
            watcher.RecordFileChange(WorkspaceId, probe);

            Assert.IsFalse(watcher.ClearStaleIfLoadInputsUnchanged(WorkspaceId, generation));
        });
    }

    [TestMethod]
    public void RemovedBeforeCapture_LateEventClears()
    {
        WithWatchedWorkspace((watcher, probe) =>
        {
            File.Delete(probe);
            var generation = Capture(watcher);
            watcher.RecordFileChange(WorkspaceId, probe);

            Assert.IsTrue(watcher.ClearStaleIfLoadInputsUnchanged(WorkspaceId, generation));
        });
    }

    [TestMethod]
    public void MarkedFileWithoutCapture_KeepsStale()
    {
        WithWatchedWorkspace((watcher, probe) =>
        {
            watcher.RecordFileChange(WorkspaceId, probe);

            Assert.IsFalse(watcher.ClearStaleIfLoadInputsUnchanged(WorkspaceId, 0));
        });
    }

    [TestMethod]
    public void ClearWithSupersededCapture_KeepsStale()
    {
        WithWatchedWorkspace((watcher, probe) =>
        {
            var superseded = Capture(watcher);
            var latest = Capture(watcher);
            watcher.RecordFileChange(WorkspaceId, probe);

            Assert.IsFalse(watcher.ClearStaleIfLoadInputsUnchanged(WorkspaceId, superseded));
            Assert.IsTrue(watcher.ClearStaleIfLoadInputsUnchanged(WorkspaceId, latest));
        });
    }

    [TestMethod]
    public void UnknownWorkspace_ConditionalClearReportsNotCleared()
    {
        using var watcher = new FileWatcherService(NullLogger<FileWatcherService>.Instance);

        Assert.IsFalse(watcher.ClearStaleIfLoadInputsUnchanged(
            "missing", watcher.CaptureBaseline("missing", CancellationToken.None)));
    }
}
