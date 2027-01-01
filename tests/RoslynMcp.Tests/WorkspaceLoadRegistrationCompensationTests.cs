using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Contracts;
using RoslynMcp.Roslyn.Helpers;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// Regression guard for <c>workspace-load-registration-compensation</c>: when
/// <see cref="WorkspaceManager.LoadAsync(string, CancellationToken)"/> fails after the session was added to the
/// registry (file-watcher registration or status construction throws), the exact session must be removed
/// through the normal close path so the capacity slot returns, the watcher is unwatched and the
/// primary failure is preserved.
/// </summary>
// Same isolation rationale as WorkspaceSessionLoaderFailureTests: each test builds a private WorkspaceManager with
// its own PreviewStore and watcher double, touches no TestBase state and no static; the only shared resource is the
// checked-in samples/SampleSolution obj/ artifacts written by the load's design-time build.
[TestClass]
public sealed class WorkspaceLoadRegistrationCompensationTests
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

    private static WorkspaceManager CreateManager(
        IFileWatcherService watcher,
        int cap,
        ILogger<WorkspaceManager>? logger = null,
        WorkspaceSessionLoader? loader = null) =>
        new(
            logger ?? NullLogger<WorkspaceManager>.Instance,
            new PreviewStore(),
            watcher,
            new WorkspaceManagerOptions { MaxConcurrentWorkspaces = cap },
            cacheStore: null,
            sessionLoader: loader,
            ownsFileWatcher: false);

    [TestMethod]
    public async Task LoadAsync_ShutdownWaitsForUncooperativeLoad_WithoutPublishingSession()
    {
        using var watcher = new ScriptedWatcher();
        var loader = new CompletedLoadGate();
        var manager = CreateManager(watcher, cap: 1, loader: loader);
        await FixtureCleanupScope.RunAsync(
            () => RunShutdownScenarioAsync(manager, watcher, loader, (task, budget) => task.WaitAsync(budget)),
            manager.DisposeAsync);
    }

    [TestMethod]
    public async Task RegistrationShutdownSetupTimeout_SettlesStartedLoad()
    {
        using var watcher = new ScriptedWatcher();
        var loader = new CompletedLoadGate(signalEntry: false);
        var manager = CreateManager(watcher, cap: 1, loader: loader);
        Task? owner = null;
        await FixtureCleanupScope.RunAsync(
            async () =>
            {
                await Assert.ThrowsExactlyAsync<TimeoutException>(() => RunShutdownScenarioAsync(
                    manager, watcher, loader,
                    (task, budget) => ExpireAfterEntryAsync(task, loader.LoadReached.Task, budget),
                    task => owner = task));
                Assert.IsTrue(owner!.IsCompleted, "The omitted shutdown setup witness left a load alive.");
            },
            CleanupFailureCollector.FromAction(() => loader.Release.TrySetResult()),
            () => JoinRegistrationTaskAsync(owner, allowCancellation: true),
            manager.DisposeAsync);
    }

    private static async Task RunShutdownScenarioAsync(
        WorkspaceManager manager, ScriptedWatcher watcher, CompletedLoadGate loader,
        Func<Task, TimeSpan, Task> wait, Action<Task>? onStart = null)
    {
        await RunOwnedRegistrationAsync(
            async (owner, own) =>
            {
                var load = manager.LoadAsync(_sampleSolutionPath, owner);
                own(load);
                onStart?.Invoke(load);
                await wait(loader.Entered.Task, TimeSpan.FromSeconds(120));

                var shutdown = manager.DisposeAsync().AsTask();
                own(shutdown);
                Assert.IsFalse(shutdown.IsCompleted, "Shutdown must drain the admitted load before disposing its slot and watcher.");
                loader.Release.SetResult();
                await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => load.WaitAsync(TimeSpan.FromSeconds(120)));
                await shutdown.WaitAsync(TimeSpan.FromSeconds(120));
                Assert.HasCount(1, watcher.WatchedIds);
                CollectionAssert.AreEqual(watcher.WatchedIds, watcher.UnwatchedIds, "The unpublished load must release its watcher.");
                Assert.AreEqual(0, manager.ListWorkspaces().Count);
            },
            () => loader.Release.TrySetResult());
    }

    [TestMethod]
    public async Task LoadAsync_TeardownWaitsForWatcherRegistration()
    {
        using var watcher = new ScriptedWatcher { PauseWatch = true };
        var manager = CreateManager(watcher, cap: 1);
        await FixtureCleanupScope.RunAsync(
            () => RunWatcherScenarioAsync(manager, watcher, (task, budget) => task.WaitAsync(budget)),
            manager.DisposeAsync);
    }

    [TestMethod]
    public async Task RegistrationWatcherSetupTimeout_SettlesStartedLoad()
    {
        using var watcher = new ScriptedWatcher { PauseWatch = true, SignalWatchEntry = false };
        var manager = CreateManager(watcher, cap: 1);
        Task? owner = null;
        await FixtureCleanupScope.RunAsync(
            async () =>
            {
                await Assert.ThrowsExactlyAsync<TimeoutException>(() => RunWatcherScenarioAsync(
                    manager, watcher, (task, budget) => ExpireAfterEntryAsync(task, watcher.WatchReached.Task, budget),
                    task => owner = task));
                Assert.IsTrue(owner!.IsCompleted, "The watcher setup timeout left a load alive.");
            },
            CleanupFailureCollector.FromAction(() => watcher.ReleaseWatch.TrySetResult()),
            () => JoinRegistrationTaskAsync(owner, allowCancellation: true),
            manager.DisposeAsync);
    }

    [TestMethod]
    public async Task RegistrationWatcherCloseFailure_SettlesLoadAndClose()
    {
        using var watcher = new ScriptedWatcher { PauseWatch = true, PauseUnwatch = true };
        var manager = CreateManager(watcher, cap: 1);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var owners = new List<Task>();
        var failure = new InvalidOperationException("Witness failed after close was started.");
        var waits = 0;
        await FixtureCleanupScope.RunAsync(
            async () =>
            {
                var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => RunWatcherScenarioAsync(
                    manager, watcher,
                    async (task, budget) =>
                    {
                        await task.WaitAsync(budget);
                        if (++waits < 2) return;
                        Assert.IsFalse(owners[1].IsCompleted);
                        throw failure;
                    }, owners.Add));
                Assert.AreSame(failure, thrown);
                Assert.HasCount(2, owners);
                await watcher.UnwatchReached.Task.WaitAsync(guard.Token);
                Assert.IsTrue(owners.All(task => task.IsCompleted), "The watcher failure left close or load alive.");
            },
            CleanupFailureCollector.FromAction(() => watcher.ReleaseWatch.TrySetResult()),
            CleanupFailureCollector.FromAction(() => watcher.ReleaseUnwatch.TrySetResult()),
            () => JoinRegistrationTasksAsync(owners, allowCancellation: true),
            manager.DisposeAsync);
    }

    private static async Task RunWatcherScenarioAsync(
        WorkspaceManager manager, ScriptedWatcher watcher,
        Func<Task, TimeSpan, Task> wait, Action<Task>? onStart = null)
    {
        await RunOwnedRegistrationAsync(
            async (owner, own) =>
            {
                // Watch runs on the calling thread before the load first suspends, so a paused Watch
                // would block this thread if the load were started here.
                var load = Task.Run(() => manager.LoadAsync(_sampleSolutionPath, owner));
                own(load);
                onStart?.Invoke(load);
                await wait(watcher.WatchEntered.Task, TimeSpan.FromSeconds(120));

                var workspaceId = watcher.WatchedIds.Single();
                var close = Task.Run(() => manager.Close(workspaceId));
                own(close);
                Assert.IsFalse(await close.WaitAsync(TimeSpan.FromSeconds(30)), "An unpublished workspace cannot be closed.");
                var shutdown = manager.DisposeAsync().AsTask();
                own(shutdown);
                onStart?.Invoke(shutdown);
                await wait(Task.Delay(100), TimeSpan.FromSeconds(30));
                Assert.IsFalse(shutdown.IsCompleted, "Teardown must wait for the load that is registering its watcher.");
                watcher.ReleaseWatch.SetResult();
                await Assert.ThrowsAsync<OperationCanceledException>(() => load.WaitAsync(TimeSpan.FromSeconds(120)));
                await shutdown.WaitAsync(TimeSpan.FromSeconds(30));
                CollectionAssert.AreEqual(new[] { workspaceId }, watcher.UnwatchedIds);
                Assert.AreEqual(0, manager.ListWorkspaces().Count);
            },
            () =>
            {
                watcher.ReleaseWatch.TrySetResult();
                watcher.ReleaseUnwatch.TrySetResult();
            });
    }

    [TestMethod]
    public async Task LoadAsync_TwoLoadsReadyToPublish_ReturnOneSession()
    {
        using var watcher = new ScriptedWatcher();
        var manager = CreateManager(watcher, cap: 2);
        using var ready = new Barrier(2);
        await FixtureCleanupScope.RunAsync(
            () => RunPublicationScenarioAsync(manager, watcher, ready, (task, budget) => task.WaitAsync(budget)),
            manager.DisposeAsync);
    }

    [TestMethod]
    public async Task RegistrationPublicationTimeout_SettlesBothLoads()
    {
        using var watcher = new ScriptedWatcher();
        using var safety = new CancellationTokenSource();
        using var ready = new Barrier(2);
        var firstPublication = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new GatedLoader(async (call, entering, ct) =>
        {
            if (call == 1 && entering)
            {
                secondReached.SetResult();
                await releaseSecond.Task.WaitAsync(ct);
            }
        });
        foreach (var release in loader.Release) release.SetResult();
        var manager = CreateManager(watcher, cap: 2, loader: loader);
        var owners = new List<Task>();
        await FixtureCleanupScope.RunAsync(
            async () =>
            {
                await Assert.ThrowsExactlyAsync<TimeoutException>(() => RunPublicationScenarioAsync(
                    manager, watcher, ready,
                    (task, budget) => ExpireAfterEntryAsync(
                        task, Task.WhenAll(firstPublication.Task, secondReached.Task), budget),
                    owners.Add, () => firstPublication.TrySetResult(), safety.Token));
                Assert.HasCount(2, owners);
                Assert.IsTrue(owners.All(task => task.IsCompleted), "A load survived the publication watchdog.");
            },
            async () => await safety.CancelAsync(),
            CleanupFailureCollector.FromAction(() => releaseSecond.TrySetResult()),
            () => JoinRegistrationTasksAsync(owners, allowCancellation: true),
            manager.DisposeAsync);
    }

    private static async Task RunPublicationScenarioAsync(
        WorkspaceManager manager, ScriptedWatcher watcher, Barrier ready,
        Func<Task, TimeSpan, Task> wait, Action<Task>? onStart = null,
        Action? onPublication = null, CancellationToken safety = default)
    {
        await RunOwnedRegistrationAsync(
            async (owner, own) =>
            {
                manager.BeforeLoadPublicationForTesting = () =>
                {
                    onPublication?.Invoke();
                    Assert.IsTrue(ready.SignalAndWait(TimeSpan.FromSeconds(120), owner));
                };
                var first = manager.LoadAsync(_sampleSolutionPath, owner);
                own(first);
                onStart?.Invoke(first);
                var second = manager.LoadAsync(_sampleSolutionPath, owner);
                own(second);
                onStart?.Invoke(second);

                await wait(first, TimeSpan.FromSeconds(120));
                await wait(second, TimeSpan.FromSeconds(120));
                Assert.AreEqual((await first).WorkspaceId, (await second).WorkspaceId);
                Assert.AreEqual(1, manager.ListWorkspaces().Count);
                Assert.HasCount(2, watcher.WatchedIds);
                Assert.HasCount(1, watcher.UnwatchedIds, "The losing load must release its watcher.");
                Assert.AreNotEqual((await first).WorkspaceId, watcher.UnwatchedIds[0]);
            },
            static () => { },
            cancellationToken: safety);
    }

    private static async Task ExpireAfterEntryAsync(Task task, Task reached, TimeSpan timeout)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var clock = new FakeTimeProvider();
        var wait = task.WaitAsync(timeout, clock);
        await reached.WaitAsync(guard.Token);
        Assert.IsFalse(wait.IsCompleted);
        clock.Advance(timeout);
        await wait;
    }

    private sealed class CompletedLoadGate(bool signalEntry = true) : WorkspaceSessionLoader
    {
        public TaskCompletionSource LoadReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<(MSBuildWorkspace Workspace, AnalyzerReferenceIsolation.AnalyzerShadowLoaderLease Lease)> CreateAndOpenAsync(
            string workspaceId, string path, IDictionary<string, string>? globalProperties,
            WorkspaceDiagnosticsSink diagnostics, ILogger logger, CancellationToken ct)
        {
            var loaded = await base.CreateAndOpenAsync(workspaceId, path, globalProperties, diagnostics, logger, ct).ConfigureAwait(false);
            LoadReached.SetResult();
            if (signalEntry) Entered.SetResult();
            await Release.Task.ConfigureAwait(false);
            return loaded;
        }
    }

    [TestMethod]
    public async Task LoadAsync_WatchThrows_RemovesExactSession_ReturnsSlot_AndNextLoadSucceeds()
    {
        using var watcher = new ScriptedWatcher();
        using var manager = CreateManager(watcher, cap: 1);
        var closed = new List<string>();
        manager.WorkspaceClosed += closed.Add;
        watcher.ThrowOnWatchCalls = 1;

        var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => manager.LoadAsync(_sampleSolutionPath, CancellationToken.None));
        StringAssert.Contains(thrown.Message, ScriptedWatcher.WatchFailureMessage);

        var failedId = watcher.WatchedIds.Single();
        Assert.AreEqual(0, manager.ListWorkspaces().Count, "The failed session must not remain registered.");
        Assert.IsFalse(manager.ContainsWorkspace(failedId));
        CollectionAssert.AreEqual(new[] { failedId }, watcher.UnwatchedIds, "The failed id must be unwatched exactly once.");
        Assert.IsEmpty(closed, "A workspace that was never published raises no WorkspaceClosed.");

        // Cap is 1: succeeds only if the failed load returned its slot and left no zombie to dedup against.
        var status = await manager.LoadAsync(_sampleSolutionPath, CancellationToken.None);
        Assert.IsTrue(status.IsLoaded);
        Assert.AreNotEqual(failedId, status.WorkspaceId);
        Assert.AreEqual(1, manager.ListWorkspaces().Count);
    }

    [TestMethod]
    public async Task LoadAsync_StatusConstructionThrows_RemovesExactSession_AndReturnsSlot()
    {
        using var watcher = new ScriptedWatcher { ThrowOnIsStaleCalls = 1 };
        using var manager = CreateManager(watcher, cap: 1);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => manager.LoadAsync(_sampleSolutionPath, CancellationToken.None));

        Assert.AreEqual(0, manager.ListWorkspaces().Count);
        var status = await manager.LoadAsync(_sampleSolutionPath, CancellationToken.None);
        Assert.IsTrue(status.IsLoaded);
    }

    [TestMethod]
    public async Task LoadAsync_WatchThrows_LeavesUnrelatedSessionUntouched()
    {
        using var watcher = new ScriptedWatcher();
        using var manager = CreateManager(watcher, cap: 2);

        var healthy = await manager.LoadAsync(_sampleSolutionPath, CancellationToken.None);
        watcher.ThrowOnWatchCalls = 1;
        // Global properties bypass path dedup so the second load really creates a new session.
        var globals = new Dictionary<string, string> { ["Configuration"] = "Release" };

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => manager.LoadAsync(_sampleSolutionPath, globals, CancellationToken.None));

        Assert.IsTrue(manager.ContainsWorkspace(healthy.WorkspaceId));
        Assert.IsNotNull(manager.GetCurrentSolution(healthy.WorkspaceId));
        CollectionAssert.DoesNotContain(watcher.UnwatchedIds, healthy.WorkspaceId);
        Assert.AreEqual(1, manager.ListWorkspaces().Count);

        // Cap 2: the failed load returned its slot, so another session still fits next to the healthy one.
        var third = await manager.LoadAsync(_sampleSolutionPath, globals, CancellationToken.None);
        Assert.IsTrue(third.IsLoaded);
        Assert.AreEqual(2, manager.ListWorkspaces().Count);
    }

    [TestMethod]
    public async Task LoadAsync_WatchAndUnwatchBothThrow_PreservesPrimaryFailure_AndReturnsSlot()
    {
        using var watcher = new ScriptedWatcher { ThrowOnUnwatch = true };
        var logger = new ListLogger<WorkspaceManager>();
        using var manager = CreateManager(watcher, cap: 1, logger);
        watcher.ThrowOnWatchCalls = 1;

        var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => manager.LoadAsync(_sampleSolutionPath, CancellationToken.None));
        StringAssert.Contains(thrown.Message, ScriptedWatcher.WatchFailureMessage);

        Assert.AreEqual(0, manager.ListWorkspaces().Count);
        var cleanupLog = logger.Entries.Single(e => e.Level == LogLevel.Error && e.Exception is AggregateException);
        StringAssert.Contains(cleanupLog.Message, "Cleanup after failed workspace load");
        StringAssert.Contains(cleanupLog.Exception!.ToString(), "Simulated unwatch failure");
        watcher.ThrowOnUnwatch = false;
        var status = await manager.LoadAsync(_sampleSolutionPath, CancellationToken.None);
        Assert.IsTrue(status.IsLoaded, "Slot must be returned even when the cleanup itself fails.");
    }

    [TestMethod]
    public async Task LoadAsync_RaceLoserDisposeThrows_StillReturnsWinnerStatus_AndLogsFailure()
    {
        using var watcher = new ScriptedWatcher();
        var logger = new ListLogger<WorkspaceManager>();
        var loader = new GatedLoader();
        var manager = CreateManager(watcher, cap: 2, logger, loader);

        await FixtureCleanupScope.RunAsync(
            async () =>
            {
                var (statusA, statusB) = await RunRegistrationRaceAsync(
                    loader,
                    ct => manager.LoadAsync(_sampleSolutionPath, ct),
                    (task, timeout) => task.WaitAsync(timeout));

                Assert.AreEqual(statusA.WorkspaceId, statusB.WorkspaceId, "The loser must return the winner's status.");
                Assert.AreEqual(1, manager.ListWorkspaces().Count);
                var log = logger.Entries.Single(e => e.Level == LogLevel.Error && e.Exception is AggregateException);
                StringAssert.Contains(log.Message, "race-losing workspace");
                Assert.IsInstanceOfType<NullReferenceException>(((AggregateException)log.Exception!).InnerExceptions.Single());
                Assert.HasCount(1, watcher.UnwatchedIds, "The loser must release its watcher.");
                Assert.AreNotEqual(statusA.WorkspaceId, watcher.UnwatchedIds[0]);

                // Loser's slot was returned: cap 2 still admits another (distinct) session.
                var third = await manager.LoadAsync(
                    _sampleSolutionPath,
                    new Dictionary<string, string> { ["Configuration"] = "Release" },
                    CancellationToken.None);
                Assert.IsTrue(third.IsLoaded);
                Assert.AreEqual(2, manager.ListWorkspaces().Count);
            },
            manager.DisposeAsync);
    }

    [TestMethod]
    [DataRow(0, true)]
    [DataRow(1, true)]
    [DataRow(0, false)]
    [DataRow(1, false)]
    public async Task RegistrationWaitTimeout_SettlesOwnedLoads(int blockedCall, bool beforeEntry)
    {
        using var watcher = new ScriptedWatcher();
        using var guard = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var clock = new FakeTimeProvider();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unblock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loads = new List<Task<WorkspaceStatusDto>>();
        var loader = new GatedLoader(async (call, entering, ct) =>
        {
            if (call != blockedCall || entering != beforeEntry) return;

            held.SetResult();
            await unblock.Task.WaitAsync(ct);
        });
        var manager = CreateManager(watcher, cap: 2, loader: loader);
        var watchedIndex = (beforeEntry ? 0 : 2) + blockedCall;
        var waitIndex = 0;
        var expired = false;
        await FixtureCleanupScope.RunAsync(
            async () =>
            {
                await Assert.ThrowsExactlyAsync<TimeoutException>(() => RunRegistrationRaceAsync(
                    loader,
                    ct =>
                    {
                        var load = manager.LoadAsync(_sampleSolutionPath, ct);
                        loads.Add(load);
                        return load;
                    },
                    async (task, timeout) =>
                    {
                        if (waitIndex++ != watchedIndex)
                        {
                            await task.WaitAsync(timeout);
                            return;
                        }

                        var wait = task.WaitAsync(timeout, clock);
                        await held.Task.WaitAsync(guard.Token);
                        Assert.IsFalse(wait.IsCompleted, "The selected load must still be held when its observer expires.");
                        clock.Advance(timeout);
                        expired = true;
                        await wait;
                    }));

                Assert.IsTrue(expired, "The selected observer must be the source of the timeout.");
                Assert.HasCount(beforeEntry && blockedCall == 0 ? 1 : 2, loads);
                Assert.IsTrue(loads.All(load => load.IsCompleted), "An owned load survived the test timeout.");
            },
            CleanupFailureCollector.FromAction(() => unblock.TrySetResult()),
            CleanupFailureCollector.FromAction(() =>
            {
                foreach (var release in loader.Release) release.TrySetResult();
            }),
            () => JoinRegistrationTasksAsync(loads, allowCancellation: true),
            manager.DisposeAsync);
    }

    private static async Task<(WorkspaceStatusDto First, WorkspaceStatusDto Second)> RunRegistrationRaceAsync(
        GatedLoader loader,
        Func<CancellationToken, Task<WorkspaceStatusDto>> start,
        Func<Task, TimeSpan, Task> wait)
    {
        (WorkspaceStatusDto First, WorkspaceStatusDto Second) result = default;
        await RunOwnedRegistrationAsync(
            async (owner, own) =>
            {
                // Both loads pass the pre-load dedup check; A registers first so B loses the race.
                var loadA = start(owner);
                own(loadA);
                await wait(loader.Entered[0].Task, TimeSpan.FromSeconds(60));
                var loadB = start(owner);
                own(loadB);
                await wait(loader.Entered[1].Task, TimeSpan.FromSeconds(60));

                loader.Release[0].SetResult();
                await wait(loadA, TimeSpan.FromSeconds(120));
                loader.Release[1].SetResult();
                await wait(loadB, TimeSpan.FromSeconds(120));
                result = (await loadA, await loadB);
            },
            () =>
            {
                foreach (var release in loader.Release) release.TrySetResult();
            });
        return result;
    }

    private static async Task RunOwnedRegistrationAsync(
        Func<CancellationToken, Action<Task>, Task> body,
        Action release,
        CancellationToken cancellationToken = default)
    {
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var tasks = new List<Task>();
        Exception? primaryFailure = null;
        await FixtureCleanupScope.RunAsync(
            async () =>
            {
                try { await body(owner.Token, tasks.Add); }
                catch (Exception failure)
                {
                    primaryFailure = failure;
                    throw;
                }
            },
            async () => await owner.CancelAsync(),
            CleanupFailureCollector.FromAction(release),
            () => JoinRegistrationTasksAsync(tasks, owner.IsCancellationRequested, primaryFailure));
    }

    private static ValueTask JoinRegistrationTasksAsync(
        IEnumerable<Task> tasks, bool allowCancellation, Exception? alreadyObserved = null)
    {
        var joins = tasks.Select<Task, Func<ValueTask>>(task =>
            () => JoinRegistrationTaskAsync(task, allowCancellation, alreadyObserved)).ToArray();
        return CleanupFailureCollector.RunAsync("Failed to join test-owned registration operations.", joins);
    }

    private static async ValueTask JoinRegistrationTaskAsync(
        Task? task, bool allowCancellation, Exception? alreadyObserved = null)
    {
        if (task is null) return;
        try { await task; }
        catch (OperationCanceledException) when (allowCancellation && task.IsCanceled) { }
        catch (Exception failure) when (ReferenceEquals(failure, alreadyObserved)) { }
    }

    [TestMethod]
    public async Task ReloadAsync_PreviewInvalidationThrows_DisposesRetiredNotLiveWorkspace()
    {
        using var watcher = new ScriptedWatcher();
        var previews = new ThrowingInvalidationPreviewStore(new PreviewStore());
        using var manager = new WorkspaceManager(
            NullLogger<WorkspaceManager>.Instance,
            previews,
            watcher,
            new WorkspaceManagerOptions { MaxConcurrentWorkspaces = 1 },
            cacheStore: null,
            sessionLoader: null,
            ownsFileWatcher: false);
        var reloaded = new List<string>();
        manager.WorkspaceReloaded += reloaded.Add;

        var status = await manager.LoadAsync(_sampleSolutionPath, CancellationToken.None);
        var id = status.WorkspaceId;
        var oldWorkspace = manager.GetCurrentSolution(id).Workspace;
        Assert.IsTrue(oldWorkspace.CurrentSolution.Projects.Any(), "Precondition: the loaded workspace is populated.");
        // The reload must clear staleness only on success; mark stale so the assertion below can see it survive.
        watcher.MarkStale(id, StaleReasons.ExternalEdit);

        previews.ThrowOnInvalidate = true;
        var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => manager.ReloadAsync(id, CancellationToken.None));
        StringAssert.Contains(thrown.Message, ThrowingInvalidationPreviewStore.FailureMessage);

        // The swap committed: the session serves the NEW workspace and it is not disposed.
        var live = manager.GetCurrentSolution(id);
        Assert.AreNotSame(oldWorkspace, live.Workspace, "Session must point at the new workspace.");
        Assert.IsTrue(live.Projects.Any(), "The live workspace must not have been disposed by the failure path.");
        // The retired workspace was disposed (a disposed MSBuildWorkspace drops its solution).
        Assert.IsFalse(oldWorkspace.CurrentSolution.Projects.Any(), "The retired workspace must be disposed.");
        // Pinned decision: the committed swap still announces the reload so event-driven caches drop the old solution.
        CollectionAssert.AreEqual(new[] { id }, reloaded);
        // Pinned decision: the clear is skipped on failure, so the workspace stays stale and the next gated call reloads.
        Assert.IsTrue(watcher.IsStale(id), "A failed reload must not clear the stale flag.");

        previews.ThrowOnInvalidate = false;
        var recovered = await manager.ReloadAsync(id, CancellationToken.None);
        Assert.IsTrue(recovered.IsLoaded);
        Assert.IsFalse(watcher.IsStale(id));
        Assert.IsTrue(manager.GetCurrentSolution(id).Projects.Any());
        CollectionAssert.AreEqual(new[] { id, id }, reloaded);
    }

    [TestMethod]
    public async Task ReloadAsync_ApplyThenPreSwapFailure_RaisesNoReloadEvent()
    {
        const string failureMessage = "Simulated pre-swap load failure";
        // TryApplyChanges writes to disk, so this test never touches the checked-in sample.
        var solutionPath = TestFixtureFileSystem.CreateSampleSolutionCopy(
            TestFixtureFileSystem.FindRepositoryRoot(), _sampleSolutionPath);
        try
        {
            using var watcher = new ScriptedWatcher();
            var loader = new MidLoadHookLoader();
            using var manager = CreateManager(watcher, cap: 1, loader: loader);
            var reloaded = new List<string>();
            manager.WorkspaceReloaded += reloaded.Add;
            var id = (await manager.LoadAsync(solutionPath, CancellationToken.None)).WorkspaceId;
            var before = manager.GetCurrentSolution(id);
            var document = before.Projects.SelectMany(project => project.Documents).First(candidate => candidate.Name == "Dog.cs");
            var text = await document.GetTextAsync(CancellationToken.None);
            var changed = before.WithDocumentText(document.Id, SourceText.From(text + "// applied mid-reload\n", text.Encoding));
            var versionBefore = manager.GetCurrentVersion(id);
            var applied = false;
            var versionAfterApply = versionBefore;
            loader.OnLoaded = () =>
            {
                applied = manager.TryApplyChanges(id, changed);
                versionAfterApply = manager.GetCurrentVersion(id);
                throw new InvalidOperationException(failureMessage);
            };

            var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => manager.ReloadAsync(id, CancellationToken.None));

            Assert.AreEqual(failureMessage, thrown.Message);
            Assert.IsTrue(applied, "Precondition: the apply must commit while the reload is inside the loader.");
            Assert.IsTrue(versionAfterApply > versionBefore, "Precondition: the apply must bump the version.");
            Assert.IsEmpty(reloaded, "A reload that never swapped must not announce a reload.");
            Assert.AreSame(before.Workspace, manager.GetCurrentSolution(id).Workspace, "The prior workspace must stay live.");
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(Path.GetDirectoryName(solutionPath)!);
        }
    }

    [TestMethod]
    public async Task ReloadAsync_VersionRestoredDuringLoad_PostSwapThrow_StillRaisesReloadEvent()
    {
        using var watcher = new ScriptedWatcher();
        var previews = new ThrowingInvalidationPreviewStore(new PreviewStore());
        var loader = new MidLoadHookLoader();
        using var manager = new WorkspaceManager(
            NullLogger<WorkspaceManager>.Instance,
            previews,
            watcher,
            new WorkspaceManagerOptions { MaxConcurrentWorkspaces = 1 },
            cacheStore: null,
            sessionLoader: loader,
            ownsFileWatcher: false);
        var reloaded = new List<string>();
        manager.WorkspaceReloaded += reloaded.Add;
        var id = (await manager.LoadAsync(_sampleSolutionPath, CancellationToken.None)).WorkspaceId;
        await manager.ReloadAsync(id, CancellationToken.None);
        Assert.AreEqual(2, manager.GetCurrentVersion(id), "Precondition: one successful reload.");
        reloaded.Clear();
        var oldWorkspace = manager.GetCurrentSolution(id).Workspace;
        loader.OnLoaded = () =>
        {
            manager.RestoreVersion(id, 1);
            previews.ThrowOnInvalidate = true;
        };

        var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => manager.ReloadAsync(id, CancellationToken.None));

        StringAssert.Contains(thrown.Message, ThrowingInvalidationPreviewStore.FailureMessage);
        Assert.AreNotSame(oldWorkspace, manager.GetCurrentSolution(id).Workspace, "The swap must have committed.");
        // One event from RestoreVersion, one from the committed swap.
        CollectionAssert.AreEqual(new[] { id, id }, reloaded);
    }

    /// <summary>
    /// reload-clearstale-swallows-midreload-watcher-event: the watcher flips ExternalEdit while the
    /// reload's load is reading disk. The load may have read the file before the edit, so the
    /// post-load clear must NOT wipe the mark.
    /// </summary>
    [TestMethod]
    public async Task ReloadAsync_ExternalEditDuringLoad_StaysStaleUntilNextReload()
    {
        using var watcher = new ScriptedWatcher();
        var loader = new MidLoadHookLoader();
        using var manager = CreateManager(watcher, cap: 1, loader: loader);
        var id = (await manager.LoadAsync(_sampleSolutionPath, CancellationToken.None)).WorkspaceId;

        loader.OnLoaded = () => watcher.MarkStale(id, StaleReasons.ExternalEdit);
        var status = await manager.ReloadAsync(id, CancellationToken.None);

        Assert.AreEqual(1, loader.HookRuns, "The mid-load mark must have fired inside the reload's load.");
        Assert.IsTrue(watcher.IsStale(id), "An ExternalEdit observed during the load must survive the post-load clear.");
        Assert.AreEqual(StaleReasons.ExternalEdit, watcher.GetStaleReason(id));
        Assert.IsTrue(status.IsStale, "workspace_status must report the surviving staleness.");
        Assert.AreEqual(StaleReasons.ExternalEdit, status.StaleReason);

        // Convergence: nothing re-marks, so the very next reload settles the workspace (no loop).
        loader.OnLoaded = null;
        var settled = await manager.ReloadAsync(id, CancellationToken.None);
        Assert.IsFalse(watcher.IsStale(id));
        Assert.IsFalse(settled.IsStale);
        Assert.IsNull(watcher.GetStaleReason(id));
    }

    /// <summary>
    /// The write the reload was invoked to absorb finished BEFORE the reload started, but the OS
    /// delivers a second event for it (truncate + write, or the echo of the server's own apply) while
    /// the load runs. The file still matches the reload's capture, so the workspace ends fresh (the
    /// documented workspace_reload recovery path).
    /// </summary>
    [TestMethod]
    public async Task ReloadAsync_DuplicateEventForPreLoadWriteDuringLoad_IsCleared()
    {
        await RunWithInertWatcherAsync(async (manager, watcher, loader, project, source) =>
        {
            var id = (await manager.LoadAsync(project, CancellationToken.None)).WorkspaceId;
            File.WriteAllText(source, "public class Entry { public const int Value = 2; }");
            watcher.RecordFileChange(id, source);
            Assert.IsTrue(watcher.IsStale(id), "Precondition: the first event made the workspace stale.");

            loader.OnLoaded = () => watcher.RecordFileChange(id, source);
            var status = await manager.ReloadAsync(id, CancellationToken.None);

            Assert.AreEqual(1, loader.HookRuns);
            Assert.IsFalse(watcher.IsStale(id), "A duplicate event for a write that preceded the load must not keep the workspace stale.");
            Assert.IsFalse(status.IsStale);
            Assert.IsNull(watcher.GetStaleReason(id));
        });
    }

    /// <summary>A write made after the reload's capture survives, even one that only moves the write time.</summary>
    [TestMethod]
    public async Task ReloadAsync_FileWrittenDuringLoad_StaysStale()
    {
        await RunWithInertWatcherAsync(async (manager, watcher, loader, project, source) =>
        {
            File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddSeconds(-30));
            var id = (await manager.LoadAsync(project, CancellationToken.None)).WorkspaceId;
            loader.OnLoaded = () =>
            {
                File.SetLastWriteTimeUtc(source, DateTime.UtcNow);
                watcher.RecordFileChange(id, source);
            };

            var status = await manager.ReloadAsync(id, CancellationToken.None);

            Assert.IsTrue(watcher.IsStale(id), "A write made while the load was reading disk must survive the clear.");
            Assert.IsTrue(status.IsStale);
            Assert.AreEqual(StaleReasons.ExternalEdit, status.StaleReason);
        });
    }

    /// <summary>
    /// loadasync-watch-registered-after-initial-load: a change made while the initial load reads disk
    /// leaves the new workspace stale. The preserved-write-time row goes red if a write-time based
    /// clear is applied after the initial load.
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LoadAsync_SourceChangedDuringInitialLoad_ReportsStale(bool preserveWriteTime)
    {
        var root = Path.Combine(TestTempRoot.Current, "load-watch-" + Guid.NewGuid().ToString("N"));
        var project = Path.Combine(root, "Entry.csproj");
        var source = Path.Combine(root, "Entry.cs");
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(project, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>");
            File.WriteAllText(source, "public class Entry { public const int Value = 1; }");
            var originalWriteTime = DateTime.UtcNow.AddHours(-1);
            File.SetLastWriteTimeUtc(source, originalWriteTime);
            var factory = new RaisableWatcherFactory();
            using var watcher = new FileWatcherService(NullLogger<FileWatcherService>.Instance, factory.Create);
            var loader = new MidLoadHookLoader
            {
                OnLoaded = () =>
                {
                    var tree = factory.Created.SingleOrDefault(created => created.IncludeSubdirectories);
                    // Only the raised event counts: it is delivered after the write and its time settle.
                    if (tree is not null) tree.EnableRaisingEvents = false;
                    File.WriteAllText(source, "public class Entry { public const int Value = 2; }");
                    if (preserveWriteTime) File.SetLastWriteTimeUtc(source, originalWriteTime);
                    tree?.RaiseChanged("Entry.cs");
                },
            };
            using var manager = CreateManager(watcher, cap: 1, loader: loader);

            var status = await manager.LoadAsync(project, CancellationToken.None);

            Assert.AreEqual(1, loader.HookRuns);
            Assert.IsTrue(status.IsStale, "A change made during the initial load must be reported.");
            Assert.AreEqual(StaleReasons.ExternalEdit, status.StaleReason);
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(root);
        }
    }

    [TestMethod]
    public async Task LoadAsync_LoaderThrows_ReleasesTheWatchersItStarted()
    {
        var factory = new RaisableWatcherFactory();
        using var watcher = new FileWatcherService(NullLogger<FileWatcherService>.Instance, factory.Create);
        var loader = new MidLoadHookLoader { OnLoaded = () => throw new InvalidOperationException("Simulated load failure") };
        using var manager = CreateManager(watcher, cap: 1, loader: loader);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => manager.LoadAsync(_sampleSolutionPath, CancellationToken.None));

        Assert.IsNotEmpty(factory.Created, "The load must have been watched.");
        foreach (var created in factory.Created)
            Assert.AreEqual(1, created.DisposeCalls, $"{created.Path} must be disposed exactly once.");
        Assert.AreEqual(0, watcher.SharedWatcherCountForTesting);
    }

    /// <summary>
    /// file-watcher-error-event-unhandled: a reload restores lost watcher coverage before it reads
    /// disk, so it ends fresh and later changes are still seen.
    /// </summary>
    [TestMethod]
    public async Task ReloadAsync_AfterWatcherError_RearmsBeforeReadingAndEndsFresh()
    {
        var factory = new RaisableWatcherFactory();
        using var watcher = new FileWatcherService(NullLogger<FileWatcherService>.Instance, factory.Create);
        var loader = new MidLoadHookLoader();
        using var manager = CreateManager(watcher, cap: 1, loader: loader);
        var id = (await manager.LoadAsync(_sampleSolutionPath, CancellationToken.None)).WorkspaceId;
        var sampleRoot = Path.GetDirectoryName(_sampleSolutionPath)!;
        factory.Tree(sampleRoot).RaiseError();
        Assert.IsTrue(manager.GetStatus(id).IsStale, "Precondition: the error made the workspace stale.");
        var treesDuringLoad = 0;
        loader.OnLoaded = () => treesDuringLoad = factory.Created.Count(created => created.IncludeSubdirectories);

        var status = await manager.ReloadAsync(id, CancellationToken.None);

        Assert.AreEqual(2, treesDuringLoad, "The replacement watcher must be in place while the reload reads disk.");
        Assert.IsFalse(status.IsStale);
        factory.LatestTree(sampleRoot).RaiseChanged("Added.cs");
        Assert.IsTrue(manager.GetStatus(id).IsStale);
    }

    /// <summary>
    /// A mid-load mark attributed to the server's own write (Apply / Restore) is covered by the load
    /// (the bytes were on disk before it started), so the post-load clear still wipes it.
    /// </summary>
    [TestMethod]
    [DataRow(StaleReasons.Apply)]
    [DataRow(StaleReasons.Restore)]
    public async Task ReloadAsync_ServerAttributedMarkDuringLoad_IsCleared(string reason)
    {
        using var watcher = new ScriptedWatcher();
        var loader = new MidLoadHookLoader();
        using var manager = CreateManager(watcher, cap: 1, loader: loader);
        var id = (await manager.LoadAsync(_sampleSolutionPath, CancellationToken.None)).WorkspaceId;

        loader.OnLoaded = () => watcher.MarkStale(id, reason);
        var status = await manager.ReloadAsync(id, CancellationToken.None);

        Assert.AreEqual(1, loader.HookRuns);
        Assert.IsFalse(watcher.IsStale(id), "A server-attributed mark must not outlive the reload that covers it.");
        Assert.IsFalse(status.IsStale);
        Assert.IsNull(watcher.GetStaleReason(id));
    }

    /// <summary>
    /// The capture is taken BEFORE the load: an ExternalEdit that was already pending when
    /// the reload began is covered by that reload and is cleared (otherwise every explicit reload of an
    /// externally-edited workspace would stay stale forever).
    /// </summary>
    [TestMethod]
    public async Task ReloadAsync_ExternalEditBeforeReload_IsClearedByTheReload()
    {
        using var watcher = new ScriptedWatcher();
        var loader = new MidLoadHookLoader();
        using var manager = CreateManager(watcher, cap: 1, loader: loader);
        var id = (await manager.LoadAsync(_sampleSolutionPath, CancellationToken.None)).WorkspaceId;
        watcher.MarkStale(id, StaleReasons.ExternalEdit);
        Assert.IsTrue(watcher.IsStale(id), "Precondition: stale before the reload starts.");

        var status = await manager.ReloadAsync(id, CancellationToken.None);

        Assert.IsFalse(watcher.IsStale(id));
        Assert.IsFalse(status.IsStale);
        Assert.IsNull(watcher.GetStaleReason(id));
    }

    /// <summary>
    /// A change whose events were dropped during a load leaves the workspace stale once the overflow
    /// is reported, on the initial load and on a reload.
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Load_ChangeDroppedDuringLoadThenOverflow_ReportsStale(bool duringReload)
    {
        await RunWithSmallProjectAsync(async (manager, factory, loader, project, source) =>
        {
            Action dropChangeAndOverflow = () =>
            {
                var tree = factory.Created.Last(created => created.IncludeSubdirectories);
                tree.EnableRaisingEvents = false;
                File.WriteAllText(source, "public class Entry { public const int Value = 2; }");
                tree.RaiseOverflow();
            };
            if (!duringReload) loader.OnLoaded = dropChangeAndOverflow;
            var status = await manager.LoadAsync(project, CancellationToken.None);
            if (duringReload)
            {
                loader.OnLoaded = dropChangeAndOverflow;
                status = await manager.ReloadAsync(status.WorkspaceId, CancellationToken.None);
            }

            Assert.AreEqual(1, loader.HookRuns);
            Assert.IsTrue(status.IsStale);
            Assert.AreEqual(StaleReasons.ExternalEdit, status.StaleReason);
        });
    }

    /// <summary>
    /// An overflow while a reload reads an edit must not refuse that reload's clear, and the reload's
    /// content must become the baseline; either failure repeats reloads for as long as churn lasts.
    /// </summary>
    [TestMethod]
    public async Task ReloadAsync_OverflowWhileAbsorbingAnEdit_EndsFreshAndStaysFresh()
    {
        await RunWithSmallProjectAsync(async (manager, factory, loader, project, source) =>
        {
            var id = (await manager.LoadAsync(project, CancellationToken.None)).WorkspaceId;
            var tree = factory.Created.Single(created => created.IncludeSubdirectories);
            tree.EnableRaisingEvents = false;
            File.WriteAllText(source, "public class Entry { public const int Value = 2; }");
            tree.RaiseChanged("Entry.cs");
            loader.OnLoaded = () => factory.Created.Last(created => created.IncludeSubdirectories).RaiseOverflow();

            var status = await manager.ReloadAsync(id, CancellationToken.None);

            Assert.AreEqual(1, loader.HookRuns);
            Assert.IsFalse(status.IsStale, "The reload read the edit.");
            factory.Created.Last(created => created.IncludeSubdirectories).RaiseOverflow();
            Assert.IsFalse(manager.GetStatus(id).IsStale, "Nothing changed since the reload.");
        });
    }

    /// <summary>
    /// A mark that names no file cannot be compared with the capture, so one recorded after it keeps
    /// the workspace stale even when the load has not read anything yet.
    /// </summary>
    [TestMethod]
    public async Task ReloadAsync_PathlessMarkAfterCapture_StaysStale()
    {
        using var watcher = new ScriptedWatcher();
        using var manager = CreateManager(watcher, cap: 1);
        var id = (await manager.LoadAsync(_sampleSolutionPath, CancellationToken.None)).WorkspaceId;
        watcher.AfterCaptureBaseline = _ => watcher.MarkStale(id, StaleReasons.ExternalEdit);

        var status = await manager.ReloadAsync(id, CancellationToken.None);

        Assert.IsTrue(status.IsStale);
    }

    [TestMethod]
    public async Task ReloadAsync_ContentChangedWithPreservedWriteTimeDuringLoad_StaysStale()
    {
        await RunWithInertWatcherAsync(async (manager, watcher, loader, project, source) =>
        {
            var written = DateTime.UtcNow.AddHours(-1);
            File.SetLastWriteTimeUtc(source, written);
            var id = (await manager.LoadAsync(project, CancellationToken.None)).WorkspaceId;
            loader.OnLoaded = () =>
            {
                File.WriteAllText(source, "public class Entry { public const int Value = 2; }");
                File.SetLastWriteTimeUtc(source, written);
                watcher.RecordFileChange(id, source);
            };

            var status = await manager.ReloadAsync(id, CancellationToken.None);

            Assert.AreEqual(1, loader.HookRuns);
            Assert.IsTrue(status.IsStale, "The load may have read the old content.");
            Assert.AreEqual(StaleReasons.ExternalEdit, status.StaleReason);
        });
    }

    /// <summary>
    /// The content and the write time end as they were before the load, so only the change time
    /// shows that the load may have read the transient content.
    /// </summary>
    [TestMethod]
    public async Task ReloadAsync_ProjectFileRoundTripWithRestoredWriteTimeDuringLoad_StaysStale()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
            Assert.Inconclusive("The change time of this platform is not verified.");

        await RunWithInertWatcherAsync(async (manager, watcher, loader, project, _) =>
        {
            var written = DateTime.UtcNow.AddHours(-1);
            File.SetLastWriteTimeUtc(project, written);
            var id = (await manager.LoadAsync(project, CancellationToken.None)).WorkspaceId;
            var original = File.ReadAllBytes(project);
            loader.OnLoaded = () =>
            {
                File.AppendAllText(project, "<!-- transient -->");
                File.WriteAllBytes(project, original);
                File.SetLastWriteTimeUtc(project, written);
                watcher.RecordFileChange(id, project);
            };

            var status = await manager.ReloadAsync(id, CancellationToken.None);

            Assert.AreEqual(1, loader.HookRuns);
            Assert.IsTrue(status.IsStale);
            Assert.AreEqual(StaleReasons.ExternalEdit, status.StaleReason);
        });
    }

    [TestMethod]
    public async Task ReloadAsync_FileCreatedAndDeletedDuringLoad_StaysStale()
    {
        await RunWithInertWatcherAsync(async (manager, watcher, loader, project, source) =>
        {
            var id = (await manager.LoadAsync(project, CancellationToken.None)).WorkspaceId;
            var transient = Path.Combine(Path.GetDirectoryName(source)!, "Transient.cs");
            loader.OnLoaded = () =>
            {
                File.WriteAllText(transient, "public class Transient { }");
                File.Delete(transient);
                watcher.RecordFileChange(id, transient);
            };

            var status = await manager.ReloadAsync(id, CancellationToken.None);

            Assert.AreEqual(1, loader.HookRuns);
            Assert.IsTrue(status.IsStale);
        });
    }

    /// <summary>
    /// A small project in its own root whose OS watchers listen to an unrelated empty directory, so
    /// only the events a test records reach the service.
    /// </summary>
    private static async Task RunWithInertWatcherAsync(
        Func<WorkspaceManager, FileWatcherService, MidLoadHookLoader, string, string, Task> body)
    {
        var root = Path.Combine(TestTempRoot.Current, "load-inert-" + Guid.NewGuid().ToString("N"));
        var quiet = root + "-quiet";
        var project = Path.Combine(root, "Entry.csproj");
        var source = Path.Combine(root, "Entry.cs");
        try
        {
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(quiet);
            File.WriteAllText(project, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>");
            File.WriteAllText(source, "public class Entry { public const int Value = 1; }");
            using var watcher = new FileWatcherService(
                NullLogger<FileWatcherService>.Instance, _ => new FileSystemWatcher(quiet));
            var loader = new MidLoadHookLoader();
            using var manager = CreateManager(watcher, cap: 1, loader: loader);
            await body(manager, watcher, loader, project, source);
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(root);
            TestFixtureFileSystem.DeleteDirectoryIfExists(quiet);
        }
    }

    private static async Task RunWithSmallProjectAsync(
        Func<WorkspaceManager, RaisableWatcherFactory, MidLoadHookLoader, string, string, Task> body)
    {
        var root = Path.Combine(TestTempRoot.Current, "load-overflow-" + Guid.NewGuid().ToString("N"));
        var project = Path.Combine(root, "Entry.csproj");
        var source = Path.Combine(root, "Entry.cs");
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(project, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>");
            File.WriteAllText(source, "public class Entry { public const int Value = 1; }");
            var factory = new RaisableWatcherFactory();
            using var watcher = new FileWatcherService(NullLogger<FileWatcherService>.Instance, factory.Create);
            var loader = new MidLoadHookLoader();
            using var manager = CreateManager(watcher, cap: 1, loader: loader);
            await body(manager, factory, loader, project, source);
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(root);
        }
    }

    /// <summary>Real load, then runs a test-supplied hook while the reload is still inside the loader.</summary>
    private sealed class MidLoadHookLoader : WorkspaceSessionLoader
    {
        private int _hookRuns;

        public Action? OnLoaded { get; set; }
        public int HookRuns => Volatile.Read(ref _hookRuns);

        public override async Task<(MSBuildWorkspace Workspace, AnalyzerReferenceIsolation.AnalyzerShadowLoaderLease Lease)> CreateAndOpenAsync(
            string workspaceId, string path, IDictionary<string, string>? globalProperties,
            WorkspaceDiagnosticsSink diagnostics, ILogger logger, CancellationToken ct)
        {
            var loaded = await base.CreateAndOpenAsync(workspaceId, path, globalProperties, diagnostics, logger, ct).ConfigureAwait(false);
            var hook = OnLoaded;
            if (hook is not null)
            {
                Interlocked.Increment(ref _hookRuns);
                try
                {
                    hook();
                }
                catch
                {
                    // The manager never receives a pair whose hook threw, so dispose it here.
                    using var lease = loaded.Lease;
                    loaded.Workspace.Dispose();
                    throw;
                }
            }

            return loaded;
        }
    }

    /// <summary>Delegates to a real store; throws from InvalidateOnVersionBump on demand.</summary>
    private sealed class ThrowingInvalidationPreviewStore(IPreviewStore inner) : IPreviewStore
    {
        public const string FailureMessage = "Simulated preview invalidation failure";

        public bool ThrowOnInvalidate { get; set; }

        public void RevokeAll(string workspaceId) => inner.RevokeAll(workspaceId);

        public void InvalidateOnVersionBump(string workspaceId, int newWorkspaceVersion)
        {
            if (ThrowOnInvalidate) throw new InvalidOperationException(FailureMessage);
            inner.InvalidateOnVersionBump(workspaceId, newWorkspaceVersion);
        }

        public string Store(string workspaceId, Solution modifiedSolution, int workspaceVersion, string description) =>
            inner.Store(workspaceId, modifiedSolution, workspaceVersion, description);

        public string Store(string workspaceId, Solution modifiedSolution, int workspaceVersion, string description, bool diffTruncated) =>
            inner.Store(workspaceId, modifiedSolution, workspaceVersion, description, diffTruncated);

        public string Store(string workspaceId, Solution modifiedSolution, int workspaceVersion, string description, bool diffTruncated, PreviewKind kind) =>
            inner.Store(workspaceId, modifiedSolution, workspaceVersion, description, diffTruncated, kind);

        public string Store(string workspaceId, Solution modifiedSolution, int workspaceVersion, string description, IReadOnlyList<FileChangeDto> changes) =>
            inner.Store(workspaceId, modifiedSolution, workspaceVersion, description, changes);

        public string Store(string workspaceId, Solution modifiedSolution, int workspaceVersion, string description, IReadOnlyList<FileChangeDto> changes, PreviewKind kind) =>
            inner.Store(workspaceId, modifiedSolution, workspaceVersion, description, changes, kind);

        public (string WorkspaceId, Solution OriginalSolution, Solution ModifiedSolution, int WorkspaceVersion, string Description, bool DiffTruncated)? Retrieve(string token) => inner.Retrieve(token);
        public void Invalidate(string token) => inner.Invalidate(token);
        public void InvalidateAll(string? workspaceId = null) => inner.InvalidateAll(workspaceId);
        public string StoreRename(string workspaceId, Solution modifiedSolution, int workspaceVersion, string description, IReadOnlyList<FileChangeDto> changes, PostApplyRenameHint renameHint) =>
            inner.StoreRename(workspaceId, modifiedSolution, workspaceVersion, description, changes, renameHint);

        public PostApplyRenameHint? PeekRenameHint(string token) => inner.PeekRenameHint(token);
        public string? PeekWorkspaceId(string token) => inner.PeekWorkspaceId(token);
        public IReadOnlyList<string>? PeekChangedPaths(string token) => inner.PeekChangedPaths(token);
        public PreviewKind PeekKind(string token) => inner.PeekKind(token);
    }

    /// <summary>
    /// Real loads gated per call so two concurrent loads can be ordered. The second call's lease throws
    /// on Dispose (null loader element: NullReferenceException is deterministic; the real loader type is sealed).
    /// </summary>
    private sealed class GatedLoader(Func<int, bool, CancellationToken, Task>? hold = null) : WorkspaceSessionLoader
    {
        private int _calls = -1;

        public TaskCompletionSource[] Entered { get; } = [NewGate(), NewGate()];
        public TaskCompletionSource[] Release { get; } = [NewGate(), NewGate()];

        private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<(MSBuildWorkspace Workspace, AnalyzerReferenceIsolation.AnalyzerShadowLoaderLease Lease)> CreateAndOpenAsync(
            string workspaceId,
            string path,
            IDictionary<string, string>? globalProperties,
            WorkspaceDiagnosticsSink diagnostics,
            ILogger logger,
            CancellationToken ct)
        {
            var call = Interlocked.Increment(ref _calls);
            if (call > 1)
                return await base.CreateAndOpenAsync(workspaceId, path, globalProperties, diagnostics, logger, ct).ConfigureAwait(false);

            if (hold is not null) await hold(call, true, ct).ConfigureAwait(false);
            Entered[call].SetResult();
            await Release[call].Task.WaitAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (hold is not null) await hold(call, false, ct).ConfigureAwait(false);
            var (workspace, lease) = await base.CreateAndOpenAsync(
                workspaceId, path, globalProperties, diagnostics, logger, ct).ConfigureAwait(false);
            if (call == 0) return (workspace, lease);

            lease.Dispose();
            return (workspace, new AnalyzerReferenceIsolation.AnalyzerShadowLoaderLease(
                null, null, new AnalyzerReferenceIsolation.ShadowCopyAnalyzerAssemblyLoader[] { null! }, 0, null));
        }
    }

    /// <summary>Delegates to a real watcher; throws on demand from Watch / IsStale / Unwatch.</summary>
    private sealed class ScriptedWatcher : DelegatingFileWatcher
    {
        public const string WatchFailureMessage = "Simulated watcher registration failure";

        private readonly FileWatcherService _inner;

        public ScriptedWatcher()
            : this(new FileWatcherService(NullLogger<FileWatcherService>.Instance))
        {
        }

        private ScriptedWatcher(FileWatcherService inner)
            : base(inner) => _inner = inner;

        // The real watcher's root-loss signal stays unsubscribed: these tests script registration only.
        public override event Action<string>? WorkspaceRootMissing
        {
            add { }
            remove { }
        }

        public int ThrowOnWatchCalls { get; set; }
        public int ThrowOnIsStaleCalls { get; set; }
        public bool ThrowOnUnwatch { get; set; }
        public bool PauseWatch { get; set; }
        public bool PauseUnwatch { get; set; }
        public bool SignalWatchEntry { get; init; } = true;
        public TaskCompletionSource WatchReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource UnwatchReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseUnwatch { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource WatchEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseWatch { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> WatchedIds { get; } = [];
        public List<string> UnwatchedIds { get; } = [];
        public Action<string>? AfterCaptureBaseline { get; set; }

        protected override void OnBaselineCaptured(string workspaceId) => AfterCaptureBaseline?.Invoke(workspaceId);

        public override void Watch(string workspaceId, string workspacePath)
        {
            WatchedIds.Add(workspaceId);
            if (PauseWatch)
            {
                PauseWatch = false;
                WatchReached.SetResult();
                if (SignalWatchEntry) WatchEntered.SetResult();
                ReleaseWatch.Task.GetAwaiter().GetResult();
            }
            if (ThrowOnWatchCalls > 0)
            {
                ThrowOnWatchCalls--;
                throw new InvalidOperationException(WatchFailureMessage);
            }
            base.Watch(workspaceId, workspacePath);
        }

        public override void Unwatch(string workspaceId)
        {
            UnwatchedIds.Add(workspaceId);
            if (PauseUnwatch)
            {
                PauseUnwatch = false;
                UnwatchReached.SetResult();
                ReleaseUnwatch.Task.GetAwaiter().GetResult();
            }
            if (ThrowOnUnwatch) throw new InvalidOperationException("Simulated unwatch failure");
            base.Unwatch(workspaceId);
        }

        public override bool IsStale(string workspaceId)
        {
            if (ThrowOnIsStaleCalls > 0)
            {
                ThrowOnIsStaleCalls--;
                throw new InvalidOperationException("Simulated IsStale failure");
            }
            return base.IsStale(workspaceId);
        }

        public void RecordFileChange(string workspaceId, string path) =>
            _inner.RecordFileChange(workspaceId, path);
    }
}
