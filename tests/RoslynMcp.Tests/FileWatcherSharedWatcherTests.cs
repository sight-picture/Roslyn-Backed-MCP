using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// Covers the inotify footprint of <see cref="FileWatcherService"/>. On Linux every
/// <see cref="FileSystemWatcher"/> owns one inotify instance and the default per-user cap is 128, so a
/// workspace must cost one tree watcher plus shared ancestor watchers rather than a dozen private ones.
/// The behavior tests run on every platform because the watcher topology is platform independent.
/// The inotify footprint test measures descriptors inside a dedicated child process.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class FileWatcherSharedWatcherTests
{
    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(30);

    [TestMethod]
    public async Task Watch_ManyWorkspacesUnderOneParent_UsesSharedAncestorInstances()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Counts Linux inotify descriptors.");
        }

        var root = Path.Combine(TestTempRoot.Current, $"inotify-footprint-{Guid.NewGuid():N}");
        var probe = Path.Combine(AppContext.BaseDirectory, "InotifyWatcherProbe.dll");
        try
        {
            var result = await PwshScriptRunner.RunExecutableAsync(
                "dotnet", [probe, root], environment: null,
                timeout: SignalTimeout + TimeSpan.FromSeconds(15),
                description: "Linux inotify watcher footprint probe");
            Console.WriteLine(result.AllOutput);
            Assert.AreEqual(0, result.ExitCode, result.AllOutput);
            StringAssert.Contains(result.StdOut, "marginal=10 final=1", result.AllOutput);
            StringAssert.Contains(result.StdOut, "remainingOwned=0 emptyBaselineRetained=true", result.AllOutput);
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(root);
        }
    }

    [TestMethod]
    public async Task SharedAncestorEditorConfig_MarksEveryWorkspaceBeneathItStale()
    {
        var parent = NewTempRoot();
        using var watcher = new FileWatcherService(NullLogger<FileWatcherService>.Instance);
        var first = Guid.NewGuid().ToString("N");
        var second = Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(Path.Combine(parent, "a"));
            Directory.CreateDirectory(Path.Combine(parent, "b"));
            watcher.Watch(first, Path.Combine(parent, "a", "Sample.slnx"));
            watcher.Watch(second, Path.Combine(parent, "b", "Sample.slnx"));

            File.WriteAllText(Path.Combine(parent, ".editorconfig"), "root = true\n");

            using var cts = new CancellationTokenSource(SignalTimeout);
            await Task.WhenAll(watcher.WaitForStaleAsync(first, cts.Token), watcher.WaitForStaleAsync(second, cts.Token));
            Assert.IsTrue(watcher.IsStale(first));
            Assert.IsTrue(watcher.IsStale(second));
        }
        finally
        {
            watcher.Unwatch(first);
            watcher.Unwatch(second);
            Directory.Delete(parent, recursive: true);
        }
    }

    [TestMethod]
    public async Task DeletingOneRoot_RetiresOnlyThatWorkspaceAndKeepsSiblingWatched()
    {
        var parent = NewTempRoot();
        using var watcher = new FileWatcherService(NullLogger<FileWatcherService>.Instance);
        var gone = Guid.NewGuid().ToString("N");
        var kept = Guid.NewGuid().ToString("N");
        var missing = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var raised = new List<string>();
        watcher.WorkspaceRootMissing += id =>
        {
            lock (raised) raised.Add(id);
            missing.TrySetResult(id);
        };
        try
        {
            var goneRoot = Path.Combine(parent, "gone");
            var keptRoot = Path.Combine(parent, "kept");
            Directory.CreateDirectory(goneRoot);
            Directory.CreateDirectory(keptRoot);
            watcher.Watch(gone, Path.Combine(goneRoot, "Sample.slnx"));
            watcher.Watch(kept, Path.Combine(keptRoot, "Sample.slnx"));

            Directory.Delete(goneRoot, recursive: true);

            var signalled = await missing.Task.WaitAsync(SignalTimeout);
            Assert.AreEqual(gone, signalled);
            lock (raised) CollectionAssert.DoesNotContain(raised, kept);

            // The sibling's ancestor subscription survived the other workspace's removal.
            watcher.Unwatch(gone);
            File.WriteAllText(Path.Combine(parent, ".editorconfig"), "root = true\n");
            using var cts = new CancellationTokenSource(SignalTimeout);
            await watcher.WaitForStaleAsync(kept, cts.Token);
            Assert.IsTrue(watcher.IsStale(kept));
        }
        finally
        {
            watcher.Unwatch(gone);
            watcher.Unwatch(kept);
            Directory.Delete(parent, recursive: true);
        }
    }

    [TestMethod]
    public async Task DeletingTheWorkspaceFile_RaisesRootMissing()
    {
        var root = NewTempRoot();
        using var watcher = new FileWatcherService(NullLogger<FileWatcherService>.Instance);
        var id = Guid.NewGuid().ToString("N");
        var missing = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.WorkspaceRootMissing += workspaceId => missing.TrySetResult(workspaceId);
        var solution = Path.Combine(root, "Sample.slnx");
        try
        {
            File.WriteAllText(solution, "<Solution />");
            watcher.Watch(id, solution);

            File.Delete(solution);

            Assert.AreEqual(id, await missing.Task.WaitAsync(SignalTimeout));
        }
        finally
        {
            watcher.Unwatch(id);
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task RenamingAnotherFileOverTheWorkspaceFile_DoesNotRaiseRootMissing()
    {
        var root = NewTempRoot();
        var factory = new RaisableWatcherFactory();
        using var watcher = new FileWatcherService(NullLogger<FileWatcherService>.Instance, factory.Create);
        var id = Guid.NewGuid().ToString("N");
        var raised = 0;
        watcher.WorkspaceRootMissing += _ => Interlocked.Increment(ref raised);
        var solution = Path.Combine(root, "Sample.slnx");
        try
        {
            File.WriteAllText(solution, "<Solution />");
            watcher.Watch(id, solution);
            // The stale flag cannot fence this: the overwrite marks the workspace stale itself. A watcher
            // dispatches events serially, so the marker's Created callback (run after the service's own
            // handlers) can only fire once the overwrite's Deleted/Renamed callbacks have finished.
            var markerSeen = factory.Tree(root).ArmCreatedFence("Marker.txt", SignalTimeout);

            // An atomic save (write a temp file, rename it over the solution) leaves the file in place.
            var temp = Path.Combine(root, "Sample.slnx.tmp");
            File.WriteAllText(temp, "<Solution />");
            File.Move(temp, solution, overwrite: true);
            File.WriteAllText(Path.Combine(root, "Marker.txt"), "marker");
            await markerSeen();

            Assert.AreEqual(0, Volatile.Read(ref raised));
        }
        finally
        {
            watcher.Unwatch(id);
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void TreeCallbacks_WorkspaceFileStillPresent_DoNotRaiseRootMissing()
    {
        var root = NewTempRoot();
        var factory = new RaisableWatcherFactory();
        using var watcher = new FileWatcherService(NullLogger<FileWatcherService>.Instance, factory.Create);
        var id = Guid.NewGuid().ToString("N");
        var raised = 0;
        watcher.WorkspaceRootMissing += _ => Interlocked.Increment(ref raised);
        try
        {
            File.WriteAllText(Path.Combine(root, "Sample.slnx"), "<Solution />");
            watcher.Watch(id, Path.Combine(root, "Sample.slnx"));
            var tree = factory.Tree(root);

            // Windows reports the file an overwriting rename replaced as Deleted while it still exists.
            tree.RaiseDeleted("Sample.slnx");
            tree.RaiseRenamed("Other.slnx", "Sample.slnx");
            tree.RaiseRenamed("Sample.slnx.tmp", "Sample.slnx");

            Assert.AreEqual(0, Volatile.Read(ref raised));
        }
        finally
        {
            watcher.Unwatch(id);
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void TreeCallbacks_WorkspaceFileGoneOrRenamedAway_RaiseRootMissing()
    {
        var root = NewTempRoot();
        var factory = new RaisableWatcherFactory();
        using var watcher = new FileWatcherService(NullLogger<FileWatcherService>.Instance, factory.Create);
        var id = Guid.NewGuid().ToString("N");
        var raised = new List<string>();
        watcher.WorkspaceRootMissing += workspaceId => { lock (raised) raised.Add(workspaceId); };
        try
        {
            // The file never existed on disk, so a Deleted event for it is a real removal.
            watcher.Watch(id, Path.Combine(root, "Sample.slnx"));
            var tree = factory.Tree(root);

            tree.RaiseDeleted("Sample.slnx");
            lock (raised) CollectionAssert.AreEqual(new[] { id }, raised);

            tree.RaiseRenamed("Sample.slnx", "Renamed.slnx");
            lock (raised) CollectionAssert.AreEqual(new[] { id, id }, raised);
        }
        finally
        {
            watcher.Unwatch(id);
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void Watch_InotifyLimitOnSecondAncestor_LeavesNoEntryNoSharedWatcherAndDisposesEach()
    {
        var parent = NewTempRoot();
        var root = Path.Combine(parent, "ws");
        Directory.CreateDirectory(root);
        // Creation 1 is the tree watcher, 2 the first ancestor's shared watcher, 3 the failing ancestor.
        var injected = new IOException("The configured user limit (128) on the number of instances has been reached.");
        var factory = new RaisableWatcherFactory((ordinal, _) => ordinal == 3 ? injected : null);
        using var watcher = new FileWatcherService(NullLogger<FileWatcherService>.Instance, factory.Create);
        var id = Guid.NewGuid().ToString("N");
        try
        {
            var failure = Assert.ThrowsExactly<IOException>(() => watcher.Watch(id, Path.Combine(root, "Sample.slnx")));

            if (OperatingSystem.IsLinux())
            {
                // Linux wraps the limit failure with the settings that raise it.
                StringAssert.Contains(failure.Message, "fs.inotify.max_user_instances");
                Assert.AreSame(injected, failure.InnerException);
            }
            else
            {
                Assert.AreSame(injected, failure);
            }

            Assert.IsFalse(watcher.IsWatchedForTesting(id));
            Assert.AreEqual(0, watcher.SharedWatcherCountForTesting);
            Assert.AreEqual(2, factory.Created.Count);
            foreach (var created in factory.Created)
                Assert.AreEqual(1, created.DisposeCalls, $"{created.Path} must be disposed exactly once.");
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    [TestMethod]
    public void DescribeStartFailure_NamesInotifyLimitOnlyForIoFailuresOnLinux()
    {
        var io = new IOException("limit reached");

        var described = FileWatcherService.DescribeStartFailure(io, "ws1", isLinux: true);

        Assert.IsNotNull(described);
        StringAssert.Contains(described.Message, "fs.inotify.max_user_instances");
        StringAssert.Contains(described.Message, "ws1");
        StringAssert.Contains(described.Message, "limit reached");
        Assert.AreSame(io, described.InnerException);
        Assert.IsNull(FileWatcherService.DescribeStartFailure(io, "ws1", isLinux: false));
        Assert.IsNull(FileWatcherService.DescribeStartFailure(new UnauthorizedAccessException(), "ws1", isLinux: true));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void NestedWorkspace_ChildDirectoryRemoved_RetiresOnlyTheChild(bool rename)
    {
        var parent = NewTempRoot();
        var outerRoot = Path.Combine(parent, "outer");
        var innerRoot = Path.Combine(outerRoot, "inner");
        var siblingRoot = Path.Combine(outerRoot, "sibling");
        Directory.CreateDirectory(innerRoot);
        Directory.CreateDirectory(siblingRoot);
        var factory = new RaisableWatcherFactory();
        using var watcher = new FileWatcherService(NullLogger<FileWatcherService>.Instance, factory.Create);
        var outer = Guid.NewGuid().ToString("N");
        var inner = Guid.NewGuid().ToString("N");
        var sibling = Guid.NewGuid().ToString("N");
        var raised = new List<string>();
        watcher.WorkspaceRootMissing += id => { lock (raised) raised.Add(id); };
        try
        {
            watcher.Watch(outer, Path.Combine(outerRoot, "Sample.slnx"));
            watcher.Watch(inner, Path.Combine(innerRoot, "Sample.slnx"));
            watcher.Watch(sibling, Path.Combine(siblingRoot, "Sample.slnx"));

            // The outer root is both a workspace root and the shared ancestor directory of the inner and
            // sibling workspaces, so one watcher carries two subscribers and must pick only the removed one.
            var outerAsAncestor = factory.Shared(outerRoot);
            if (rename)
                outerAsAncestor.RaiseRenamed("inner", "inner-moved");
            else
                outerAsAncestor.RaiseDeleted("inner");

            lock (raised) CollectionAssert.AreEqual(new[] { inner }, raised);
        }
        finally
        {
            watcher.Unwatch(inner);
            watcher.Unwatch(sibling);
            watcher.Unwatch(outer);
            Directory.Delete(parent, recursive: true);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void AncestorDirectoryRemovedOrRenamed_RetiresEveryWorkspaceBeneathItAndNoOther(bool rename)
    {
        var parent = NewTempRoot();
        var rootA = Path.Combine(parent, "a", "b", "rootA");
        var rootB = Path.Combine(parent, "a", "rootB");
        var rootC = Path.Combine(parent, "ab", "rootC");
        var rootD = Path.Combine(parent, "rootD");
        foreach (var directory in new[] { rootA, rootB, rootC, rootD })
            Directory.CreateDirectory(directory);
        var factory = new RaisableWatcherFactory();
        using var watcher = new FileWatcherService(NullLogger<FileWatcherService>.Instance, factory.Create);
        var ids = new[] { "A", "B", "C", "D" }.Select(_ => Guid.NewGuid().ToString("N")).ToArray();
        var roots = new[] { rootA, rootB, rootC, rootD };
        var raised = new List<string>();
        watcher.WorkspaceRootMissing += id => { lock (raised) raised.Add(id); };
        try
        {
            for (var i = 0; i < ids.Length; i++)
                watcher.Watch(ids[i], Path.Combine(roots[i], "Sample.slnx"));

            // Only the watcher on `parent` can see its child `a` move or vanish; every workspace
            // beneath `a` is a subscriber of it, the decoy `ab` and the sibling `rootD` are not beneath `a`.
            var parentWatcher = factory.Shared(parent);
            if (rename)
                parentWatcher.RaiseRenamed("a", "a-moved");
            else
                parentWatcher.RaiseDeleted("a");

            lock (raised) CollectionAssert.AreEquivalent(new[] { ids[0], ids[1] }, raised);
            Assert.IsTrue(watcher.IsWatchedForTesting(ids[2]));
            Assert.IsTrue(watcher.IsWatchedForTesting(ids[3]));

            // The unrelated subscription on the same shared watcher still works.
            parentWatcher.RaiseDeleted("rootD");
            lock (raised) CollectionAssert.AreEquivalent(new[] { ids[0], ids[1], ids[3] }, raised);
        }
        finally
        {
            foreach (var id in ids)
                watcher.Unwatch(id);
            Directory.Delete(parent, recursive: true);
        }
    }

    [TestMethod]
    public void Dispose_DisposesEveryWatcherAndLeavesNoSharedWatcherRegistered()
    {
        var parent = NewTempRoot();
        var factory = new RaisableWatcherFactory();
        var watcher = new FileWatcherService(NullLogger<FileWatcherService>.Instance, factory.Create);
        try
        {
            for (var i = 0; i < 3; i++)
            {
                var root = Path.Combine(parent, $"ws{i}");
                Directory.CreateDirectory(root);
                watcher.Watch(Guid.NewGuid().ToString("N"), Path.Combine(root, "Sample.slnx"));
            }

            Assert.IsTrue(watcher.SharedWatcherCountForTesting > 0);
            Assert.IsTrue(factory.Created.Count > 3);

            watcher.Dispose();

            Assert.AreEqual(0, watcher.SharedWatcherCountForTesting);
            foreach (var created in factory.Created)
                Assert.AreEqual(1, created.DisposeCalls, $"{created.Path} must be disposed exactly once.");
        }
        finally
        {
            watcher.Dispose();
            Directory.Delete(parent, recursive: true);
        }
    }

    [TestMethod]
    public async Task ConcurrentWatchAndUnwatch_UnderOneParent_NeverLeaksOrDoubleDisposes()
    {
        const int workers = 6;
        const int iterations = 15;
        var parent = NewTempRoot();
        var factory = new RaisableWatcherFactory();
        using var watcher = new FileWatcherService(NullLogger<FileWatcherService>.Instance, factory.Create);
        try
        {
            using var start = new Barrier(workers);
            var tasks = Enumerable.Range(0, workers).Select(worker =>
            {
                var root = Path.Combine(parent, $"ws{worker}");
                Directory.CreateDirectory(root);
                var solution = Path.Combine(root, "Sample.slnx");
                var id = Guid.NewGuid().ToString("N");
                return Task.Factory.StartNew(() =>
                {
                    start.SignalAndWait();
                    for (var i = 0; i < iterations; i++)
                    {
                        // Every worker subscribes to and releases the same ancestor directories.
                        watcher.Watch(id, solution);
                        watcher.Unwatch(id);
                    }
                }, TaskCreationOptions.LongRunning);
            }).ToArray();

            await Task.WhenAll(tasks).WaitAsync(SignalTimeout);

            Assert.AreEqual(0, watcher.SharedWatcherCountForTesting);
            Assert.IsTrue(factory.Created.Count >= workers * iterations);
            foreach (var created in factory.Created)
                Assert.AreEqual(1, created.DisposeCalls, $"{created.Path} must be disposed exactly once.");
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    [TestMethod]
    public void TreeWatcher_EventsUnderObjBinAndGit_DoNotMarkStale()
    {
        var root = NewTempRoot();
        var factory = new RaisableWatcherFactory();
        using var watcher = new FileWatcherService(NullLogger<FileWatcherService>.Instance, factory.Create);
        var id = Guid.NewGuid().ToString("N");
        try
        {
            watcher.Watch(id, Path.Combine(root, "Sample.slnx"));
            var tree = factory.Tree(root);

            foreach (var excluded in new[] { "obj", "bin", ".git", Path.Combine("src", "obj"), Path.Combine("src", "bin") })
            {
                tree.RaiseCreated(Path.Combine(excluded, "Generated.cs"));
                tree.RaiseChanged(Path.Combine(excluded, "Generated.cs"));
                tree.RaiseDeleted(Path.Combine(excluded, "Generated.cs"));
                tree.RaiseRenamed(Path.Combine(excluded, "Old.cs"), Path.Combine(excluded, "Generated.cs"));
                Assert.IsFalse(watcher.IsStale(id), $"An event under '{excluded}' must not mark the workspace stale.");
            }

            tree.RaiseCreated(Path.Combine("src", "Real.cs"));

            Assert.IsTrue(watcher.IsStale(id));
            Assert.AreEqual(StaleReasons.ExternalEdit, watcher.GetStaleReason(id));
        }
        finally
        {
            watcher.Unwatch(id);
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void WatcherError_MarksEverySubscriberStaleAndBlocksTheClear(bool sharedWatcher)
    {
        var factory = new RaisableWatcherFactory();
        WithTwoWorkspaces(factory, (watcher, parent, a, b) =>
        {
            (sharedWatcher ? factory.Shared(parent) : factory.Tree(a.Root)).RaiseError();

            Assert.AreEqual(StaleReasons.ExternalEdit, watcher.GetStaleReason(a.Id));
            Assert.AreEqual(sharedWatcher, watcher.IsStale(b.Id), "Only subscribers of the faulted watcher lose coverage.");
            Assert.IsFalse(CaptureAndClear(watcher, a.Id));
            Assert.IsTrue(watcher.IsStale(a.Id));
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void WatchAgainAfterError_RearmsAndKeepsOwnershipExact(bool sharedWatcher)
    {
        var factory = new RaisableWatcherFactory();
        WithTwoWorkspaces(factory, (watcher, parent, a, b) =>
        {
            var faulted = sharedWatcher ? factory.Shared(parent) : factory.Tree(a.Root);
            faulted.RaiseError();

            watcher.Watch(a.Id, a.Solution);

            var replacement = sharedWatcher ? factory.LatestShared(parent) : factory.LatestTree(a.Root);
            Assert.AreNotSame(faulted, replacement);
            // The other workspace still holds a faulted shared watcher; a faulted tree has one owner.
            Assert.AreEqual(sharedWatcher ? 0 : 1, faulted.DisposeCalls);
            Assert.IsTrue(watcher.IsStale(a.Id), "Rearming restores coverage; only a reload clears the flag.");
            Assert.IsTrue(CaptureAndClear(watcher, a.Id));

            if (!sharedWatcher)
            {
                faulted.RaiseError();
                Assert.IsFalse(watcher.IsStale(a.Id), "A retired watcher must not fault the new registration.");
            }

            replacement.RaiseChanged(sharedWatcher ? ".editorconfig" : "Real.cs");
            Assert.IsTrue(watcher.IsStale(a.Id));

            if (sharedWatcher)
            {
                Assert.IsFalse(CaptureAndClear(watcher, b.Id));
                watcher.Watch(b.Id, b.Solution);
                Assert.IsTrue(CaptureAndClear(watcher, b.Id));
                Assert.AreSame(replacement, factory.LatestShared(parent), "Both workspaces share the replacement.");
                Assert.AreEqual(1, faulted.DisposeCalls);
            }
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void RearmFailure_KeepsTheWorkspaceStaleUntilALaterRearm(bool sharedWatcher)
    {
        string? failingDirectory = null;
        var factory = new RaisableWatcherFactory((_, directory) =>
            directory == failingDirectory ? new IOException("watch limit reached") : null);
        WithTwoWorkspaces(factory, (watcher, parent, a, _) =>
        {
            (sharedWatcher ? factory.Shared(parent) : factory.Tree(a.Root)).RaiseError();
            failingDirectory = sharedWatcher ? parent : a.Root;
            var createdBefore = factory.Created.Count;

            watcher.Watch(a.Id, a.Solution);

            Assert.IsFalse(CaptureAndClear(watcher, a.Id));
            Assert.IsTrue(watcher.IsStale(a.Id));
            foreach (var partial in factory.Created.Skip(createdBefore))
                Assert.AreEqual(1, partial.DisposeCalls, $"{partial.Path} belongs to the failed attempt.");

            failingDirectory = null;
            watcher.Watch(a.Id, a.Solution);
            Assert.IsTrue(CaptureAndClear(watcher, a.Id));
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ErrorWhileRearming_KeepsCoverageLost(bool sharedWatcher)
    {
        RaisableWatcherFactory factory = null!;
        string? raiseWhenCreating = null;
        factory = new RaisableWatcherFactory((_, directory) =>
        {
            if (directory == raiseWhenCreating)
            {
                raiseWhenCreating = null;
                // The watcher built just before this one is already subscribed and enabled.
                factory.Created[^1].RaiseError();
            }

            return null;
        });
        WithTwoWorkspaces(factory, (watcher, parent, a, _) =>
        {
            var grandparent = Path.GetDirectoryName(parent)!;
            factory.Shared(parent).RaiseError();
            if (sharedWatcher)
                factory.Shared(grandparent).RaiseError();
            // Rearm order is tree, parent, grandparent.
            raiseWhenCreating = sharedWatcher ? grandparent : parent;

            watcher.Watch(a.Id, a.Solution);

            Assert.IsNull(raiseWhenCreating, "The error must have been raised during the rearm.");
            Assert.IsFalse(CaptureAndClear(watcher, a.Id));
            watcher.Watch(a.Id, a.Solution);
            Assert.IsTrue(CaptureAndClear(watcher, a.Id));
        });
    }

    /// <summary>
    /// A buffer overflow with no tracked content change (excluded-directory churn, a timestamp
    /// touch) restores the watchers and leaves the workspaces fresh.
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void OverflowWithoutWatchedChange_StaysFresh(bool sharedWatcher)
    {
        var factory = new RaisableWatcherFactory();
        WithTwoWorkspaces(factory, (watcher, parent, a, b) =>
        {
            var source = Path.Combine(a.Root, "Real.cs");
            Quiet(factory);
            File.WriteAllText(a.Solution, "<Solution />");
            File.WriteAllText(b.Solution, "<Solution />");
            File.WriteAllText(source, "class Real { }");
            var linkTarget = Directory.CreateDirectory(Path.Combine(parent, "linked-target")).FullName;
            var link = Path.Combine(a.Root, "linked");
            WorkspaceForkGraphReplayTests.CreateLink(link, linkTarget);
            watcher.CaptureBaseline(a.Id, CancellationToken.None);
            watcher.CaptureBaseline(b.Id, CancellationToken.None);
            var overflowed = sharedWatcher ? factory.Shared(parent) : factory.Tree(a.Root);
            foreach (var excluded in new[] { "obj", ForkStorageDirectoryName.Create(DateTimeOffset.UtcNow, "copy") })
            {
                var directory = Directory.CreateDirectory(Path.Combine(a.Root, excluded)).FullName;
                File.WriteAllText(Path.Combine(directory, "Churn.cs"), "class Churn { }");
            }
            File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddHours(-1));
            File.WriteAllText(Path.Combine(linkTarget, "Linked.cs"), "class Linked { }");

            overflowed.RaiseOverflow();
            Directory.Delete(link);

            Assert.IsFalse(watcher.IsStale(a.Id));
            Assert.IsFalse(watcher.IsStale(b.Id));
            var replacement = sharedWatcher ? factory.LatestShared(parent) : factory.LatestTree(a.Root);
            Assert.AreNotSame(overflowed, replacement);
            Assert.AreEqual(1, overflowed.DisposeCalls, "Every subscriber must have left the overflowed watcher.");
            replacement.RaiseChanged(sharedWatcher ? ".editorconfig" : "Real.cs");
            // The raised .editorconfig does not exist, so it too reads as an external edit.
            Assert.IsTrue(watcher.IsStale(a.Id), "The replacement watcher must still report changes.");
        });
    }

    /// <summary>A tracked change whose event was dropped is found by the comparison after the overflow.</summary>
    [TestMethod]
    [DataRow("rewrite-preserving-write-time")]
    [DataRow("rewrite-hidden-file")]
    [DataRow("new-file")]
    [DataRow("deleted-props")]
    [DataRow("ancestor-editorconfig")]
    [DataRow("deleted-solution")]
    [DataRow("unreadable-file")]
    public void OverflowAfterDroppedChange_IsStale(string change)
    {
        var factory = new RaisableWatcherFactory();
        WithTwoWorkspaces(factory, (watcher, parent, a, b) =>
        {
            var source = Path.Combine(a.Root, "Real.cs");
            Quiet(factory);
            File.WriteAllText(b.Solution, "<Solution />");
            var props = Path.Combine(a.Root, "Directory.Build.props");
            var config = Path.Combine(parent, ".editorconfig");
            File.WriteAllText(a.Solution, "<Solution />");
            File.WriteAllText(source, "class Real1 { }");
            if (change == "rewrite-hidden-file" && OperatingSystem.IsWindows())
                File.SetAttributes(source, FileAttributes.Hidden);
            File.WriteAllText(props, "<Project />");
            File.WriteAllText(config, "root = true");
            var written = File.GetLastWriteTimeUtc(source);
            var removed = new List<string>();
            watcher.WorkspaceRootMissing += removed.Add;
            var generation = watcher.CaptureBaseline(a.Id, CancellationToken.None);
            var overflowed = change == "ancestor-editorconfig" ? factory.Shared(parent) : factory.Tree(a.Root);
            FileStream? held = null;
            switch (change)
            {
                case "rewrite-preserving-write-time":
                case "rewrite-hidden-file":
                    // Same length, same write time: only the content differs. Hidden files cannot be
                    // recreated, so the bytes are written in place.
                    using (var stream = new FileStream(source, FileMode.Open, FileAccess.Write))
                        stream.Write("class Real2 { }"u8);
                    File.SetLastWriteTimeUtc(source, written);
                    break;
                case "new-file": File.WriteAllText(Path.Combine(a.Root, "Added.cs"), "class Added { }"); break;
                case "deleted-props": File.Delete(props); break;
                case "ancestor-editorconfig": File.WriteAllText(config, "root = false"); break;
                case "deleted-solution": File.Delete(a.Solution); break;
                case "unreadable-file": held = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.None); break;
            }

            overflowed.RaiseOverflow();

            Assert.AreEqual(StaleReasons.ExternalEdit, watcher.GetStaleReason(a.Id));
            Assert.IsFalse(watcher.ClearStaleIfLoadInputsUnchanged(a.Id, generation));
            // Released after the clear: a readable file would equal the capture again.
            held?.Dispose();
            CollectionAssert.AreEqual(
                change == "deleted-solution" ? new[] { a.Id } : Array.Empty<string>(), removed);
        });
    }

    /// <summary>
    /// A failed reload leaves its capture pending. A change made before that capture, whose event was
    /// dropped, still differs from what the loaded workspace was read from.
    /// </summary>
    [TestMethod]
    public void OverflowAfterFailedReload_ChangeBeforePendingCapture_StaysStale()
    {
        var factory = new RaisableWatcherFactory();
        WithTwoWorkspaces(factory, (watcher, _, a, _) =>
        {
            var source = Path.Combine(a.Root, "Real.cs");
            Quiet(factory);
            File.WriteAllText(a.Solution, "<Solution />");
            File.WriteAllText(source, "class Real1 { }");
            watcher.CaptureBaseline(a.Id, CancellationToken.None);
            File.WriteAllText(source, "class Real2 { }");
            watcher.CaptureBaseline(a.Id, CancellationToken.None);

            factory.Tree(a.Root).RaiseOverflow();

            Assert.AreEqual(StaleReasons.ExternalEdit, watcher.GetStaleReason(a.Id));
        });
    }

    /// <summary>
    /// A directory removed while a capture walks the tree is a removal the comparison sees, not a
    /// directory it could not read.
    /// </summary>
    [TestMethod]
    public void Capture_DirectoryRemovedDuringWalk_IsSkipped()
    {
        var root = NewTempRoot();
        try
        {
            var directory = Directory.CreateDirectory(Path.Combine(root, "sub")).FullName;
            var source = Path.Combine(directory, "Gone.cs");
            File.WriteAllText(source, "class Gone { }");
            var baseline = WatchedTreeSnapshot.Capture(root, CancellationToken.None);
            // Old enough that the removal moves it whatever the time resolution.
            Directory.SetLastWriteTimeUtc(root, DateTime.UtcNow.AddHours(-1));

            var current = WatchedTreeSnapshot.Capture(root, CancellationToken.None, entering =>
            {
                if (entering == directory)
                    Directory.Delete(directory, recursive: true);
            });

            Assert.IsFalse(current.HasUnreadableDirectory);
            CollectionAssert.AreEqual(new[] { source }, current.ChangedPathsSince(baseline).ToArray());
            Assert.IsFalse(current.Matches(source), "The directory was still there when its parent was stamped.");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>Without a comparison the overflow counts as lost coverage, which only a rearm lifts.</summary>
    [TestMethod]
    [DataRow("no-baseline")]
    [DataRow("baseline-unreadable")]
    [DataRow("rearm-fails")]
    public void OverflowThatCannotBeVerified_CountsAsLostCoverage(string cause)
    {
        string? failingDirectory = null;
        var factory = new RaisableWatcherFactory((_, directory) =>
            directory == failingDirectory ? new IOException("watch limit reached") : null);
        WithTwoWorkspaces(factory, (watcher, _, a, _) =>
        {
            Quiet(factory);
            if (cause == "baseline-unreadable")
            {
                Directory.Delete(a.Root);
                watcher.CaptureBaseline(a.Id, CancellationToken.None);
                Directory.CreateDirectory(a.Root);
            }

            File.WriteAllText(a.Solution, "<Solution />");
            if (cause == "rearm-fails")
            {
                watcher.CaptureBaseline(a.Id, CancellationToken.None);
                failingDirectory = a.Root;
            }

            factory.Tree(a.Root).RaiseOverflow();

            Assert.AreEqual(StaleReasons.ExternalEdit, watcher.GetStaleReason(a.Id));
            Assert.IsFalse(CaptureAndClear(watcher, a.Id));
        });
    }

    /// <summary>The server's own .editorconfig write found by a comparison stays attributed to the apply.</summary>
    [TestMethod]
    public void OverflowAfterOwnedEditorConfigWrite_KeepsTheApplyReason()
    {
        var factory = new RaisableWatcherFactory();
        WithTwoWorkspaces(factory, (watcher, _, a, _) =>
        {
            var config = Path.Combine(a.Root, ".editorconfig");
            Quiet(factory);
            File.WriteAllText(a.Solution, "<Solution />");
            File.WriteAllText(config, "root = true");
            watcher.CaptureBaseline(a.Id, CancellationToken.None);
            var tree = factory.Tree(a.Root);
            ((IEditorConfigWriteCoordinator)watcher).RunOwnedWrite(a.Id, config, transaction =>
            {
                transaction.WriteBytes("root = false"u8.ToArray());
                return true;
            });

            tree.RaiseOverflow();

            Assert.AreEqual(StaleReasons.Apply, watcher.GetStaleReason(a.Id));
        });
    }

    // What a reload does around its load, with nothing changing in between.
    private static bool CaptureAndClear(FileWatcherService watcher, string workspaceId) =>
        watcher.ClearStaleIfLoadInputsUnchanged(
            workspaceId, watcher.CaptureBaseline(workspaceId, CancellationToken.None));

    // Only explicitly raised events count, so the change under test is one the watcher dropped.
    private static void Quiet(RaisableWatcherFactory factory)
    {
        foreach (var created in factory.Created)
            created.EnableRaisingEvents = false;
    }

    private sealed record WatchedRoot(string Id, string Root)
    {
        public string Solution => Path.Combine(Root, "Sample.slnx");
    }

    /// <summary>Two workspaces side by side under one parent; asserts every watcher is released once.</summary>
    private static void WithTwoWorkspaces(
        RaisableWatcherFactory factory, Action<FileWatcherService, string, WatchedRoot, WatchedRoot> body)
    {
        var parent = NewTempRoot();
        var a = new WatchedRoot(Guid.NewGuid().ToString("N"), Path.Combine(parent, "a"));
        var b = new WatchedRoot(Guid.NewGuid().ToString("N"), Path.Combine(parent, "b"));
        Directory.CreateDirectory(a.Root);
        Directory.CreateDirectory(b.Root);
        using var watcher = new FileWatcherService(NullLogger<FileWatcherService>.Instance, factory.Create);
        try
        {
            watcher.Watch(a.Id, a.Solution);
            watcher.Watch(b.Id, b.Solution);
            body(watcher, parent, a, b);
            watcher.Unwatch(a.Id);
            watcher.Unwatch(b.Id);
            Assert.AreEqual(0, watcher.SharedWatcherCountForTesting);
            foreach (var created in factory.Created)
                Assert.AreEqual(1, created.DisposeCalls, $"{created.Path} must be disposed exactly once.");
        }
        finally
        {
            watcher.Dispose();
            Directory.Delete(parent, recursive: true);
        }
    }

    private static string NewTempRoot()
    {
        var path = Path.Combine(Path.GetTempPath(), $"roslyn-shared-watch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }
}
