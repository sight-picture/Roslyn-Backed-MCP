using System.Collections;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn;
using RoslynMcp.Roslyn.Contracts;
using RoslynMcp.Roslyn.Services;

namespace RoslynMcp.Tests.Services;

/// <summary>
/// Direct unit tests for <see cref="GatedCommandExecutor"/>'s per-workspace gate lifecycle. The executor
/// is an <c>AddSingleton</c>, so its <c>_workspaceCommandGates</c> dictionary must hold a gate only while
/// a caller holds a lease on it: one gate serializes every overlapping caller, and the last release
/// removes it. That keeps the dictionary bounded and leaves nothing behind for a closed workspace.
/// </summary>
[TestClass]
public sealed class GatedCommandExecutorTests
{
    [TestMethod]
    public async Task ExecuteAsync_AfterTheWorkspaceClosed_LeavesNoGate()
    {
        var ws = new FakeWorkspaceManager();
        using var executor = new GatedCommandExecutor(ws, new StubCommandRunner(), NullLogger<GatedCommandExecutor>.Instance);

        // A caller that validated its plan before the close can still arrive here afterwards.
        ws.RaiseWorkspaceClosed("late");
        await executor.ExecuteAsync(
            "late", Path.Combine(Path.GetTempPath(), "Sample.sln"), new[] { "build" }, TimeSpan.FromMinutes(1), default);

        Assert.AreEqual(0, GetGateCount(executor));
    }

    [TestMethod]
    public async Task ExecuteAsync_OverlappingCallers_ShareOneGateUntilTheLastRelease()
    {
        var runner = new SteppedCommandRunner();
        using var executor = new GatedCommandExecutor(
            new FakeWorkspaceManager(), runner, NullLogger<GatedCommandExecutor>.Instance, globalLimit: 2);
        var target = Path.Combine(TestFixtureFileSystem.FindRepositoryRoot(), "RoslynMcp.slnx");
        var budget = TimeSpan.FromSeconds(30);
        Task<CommandExecutionDto> Run() => executor.ExecuteAsync("workspace", target, ["build"], budget, CancellationToken.None);

        var first = Run();
        await runner.NextEntryAsync();
        var second = Run();
        runner.Release(0);
        await first;
        await runner.NextEntryAsync();

        // The first caller's lease is gone; the second still runs, so the third must queue behind it.
        var third = Run();
        Assert.AreEqual(2, runner.Started, "The third caller must not start while the second is running.");
        Assert.AreEqual(1, GetGateCount(executor));

        runner.Release(1);
        await second;
        await runner.NextEntryAsync();
        runner.Release(2);
        await third;
        Assert.AreEqual(0, GetGateCount(executor));
    }

    [TestMethod]
    public async Task ExecuteAsync_CloseDuringCommand_KeepsALaterCallerSerialized()
    {
        var ws = new FakeWorkspaceManager();
        var runner = new SteppedCommandRunner();
        using var executor = new GatedCommandExecutor(
            ws, runner, NullLogger<GatedCommandExecutor>.Instance, globalLimit: 2);
        var target = Path.Combine(TestFixtureFileSystem.FindRepositoryRoot(), "RoslynMcp.slnx");
        var budget = TimeSpan.FromSeconds(30);
        Task<CommandExecutionDto> Run() => executor.ExecuteAsync("workspace", target, ["build"], budget, CancellationToken.None);

        var running = Run();
        await runner.NextEntryAsync();
        ws.RaiseWorkspaceClosed("workspace");
        var later = Run();
        Assert.AreEqual(1, runner.Started, "A close must not drop a gate that is still leased.");

        runner.Release(0);
        await running;
        await runner.NextEntryAsync();
        runner.Release(1);
        await later;
        Assert.AreEqual(0, GetGateCount(executor));
    }

    [TestMethod]
    public async Task Dispose_WithRunningCommand_PreservesItsResult()
    {
        var ws = new FakeWorkspaceManager();
        var runner = new ControlledCommandRunner();
        using var executor = new GatedCommandExecutor(ws, runner, NullLogger<GatedCommandExecutor>.Instance);
        var target = Path.Combine(TestFixtureFileSystem.FindRepositoryRoot(), "RoslynMcp.slnx");

        var running = executor.ExecuteAsync("workspace", target, ["build"], TimeSpan.FromSeconds(30), CancellationToken.None);
        try
        {
            await runner.Entered.WaitAsync(TimeSpan.FromSeconds(10));
            executor.Dispose();
        }
        finally
        {
            runner.Release();
        }

        Assert.IsTrue((await running).Succeeded);
    }

    [TestMethod]
    public async Task DisposeAsync_WithActiveAndQueuedCommands_DrainsAdmittedCalls()
    {
        var runner = new ControlledCommandRunner();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddRoslynServices();
        services.AddSingleton<IDotnetCommandRunner>(runner);
        await using var provider = services.BuildServiceProvider();
        var executor = (GatedCommandExecutor)provider.GetRequiredService<IGatedCommandExecutor>();
        var target = Path.Combine(TestFixtureFileSystem.FindRepositoryRoot(), "RoslynMcp.slnx");
        var budget = TimeSpan.FromSeconds(30);
        using var cancellation = new CancellationTokenSource();
        var running = executor.ExecuteAsync("workspace", target, ["build"], budget, CancellationToken.None);
        Task<CommandExecutionDto>? queued = null;
        Task<CommandExecutionDto>? cancelled = null;
        Task? providerShutdown = null;
        try
        {
            await runner.Entered.WaitAsync(TimeSpan.FromSeconds(10));
            queued = executor.ExecuteAsync("workspace", target, ["build"], budget, CancellationToken.None);
            cancelled = executor.ExecuteAsync("workspace", target, ["build"], budget, cancellation.Token);

            providerShutdown = provider.DisposeAsync().AsTask();
            Assert.IsFalse(providerShutdown.IsCompleted);
            await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() =>
                executor.ExecuteAsync("other-workspace", target, ["build"], budget, CancellationToken.None));
            var executorShutdown = executor.DisposeAsync().AsTask();
            Assert.IsFalse(executorShutdown.IsCompleted);

            cancellation.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await cancelled.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.IsFalse(queued.IsCompleted);
            Assert.IsFalse(executorShutdown.IsCompleted);
            runner.Release();
            await Task.WhenAll(providerShutdown, executorShutdown).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsTrue((await running).Succeeded);
            Assert.IsTrue((await queued).Succeeded);
        }
        finally
        {
            runner.Release();
            cancellation.Cancel();
            if (providerShutdown is not null)
            {
                await providerShutdown.WaitAsync(TimeSpan.FromSeconds(10));
            }

            if (cancelled is not null)
            {
                try { await cancelled; }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            }

            if (queued is not null)
            {
                await Task.WhenAll(running, queued);
            }
            else
            {
                await running;
            }
        }
    }

    [TestMethod]
    public async Task ExecuteAsync_GlobalGateSaturated_CountsQueueWaitAgainstTimeout()
    {
        var ws = new FakeWorkspaceManager();
        var runner = new StubCommandRunner();
        using var executor = new GatedCommandExecutor(ws, runner, NullLogger<GatedCommandExecutor>.Instance);
        var globalGate = GetGlobalGate(executor);
        var acquiredPermits = globalGate.CurrentCount;

        for (var i = 0; i < acquiredPermits; i++)
        {
            await globalGate.WaitAsync();
        }

        try
        {
            var exception = await Assert.ThrowsExactlyAsync<TimeoutException>(() =>
                executor.ExecuteAsync(
                    "ws-queued",
                    Path.Combine(Path.GetTempPath(), "Queued.sln"),
                    new[] { "build" },
                    TimeSpan.FromMilliseconds(100),
                    CancellationToken.None));

            StringAssert.Contains(exception.Message, "including queue wait");
            Assert.AreEqual(0, GetGateCount(executor), "A caller that times out still returns its lease.");

            // gate-timeout-exception-drops-inner-oce: the reclassification must carry the original
            // OperationCanceledException so cancellation provenance (which token fired, original
            // stack trace) survives into logs instead of being discarded.
            Assert.IsInstanceOfType<OperationCanceledException>(exception.InnerException,
                "The reclassified TimeoutException should preserve the caught OCE as InnerException.");
        }
        finally
        {
            globalGate.Release(acquiredPermits);
        }
    }

    [TestMethod]
    public async Task ExecuteAsync_WithoutPatterns_ForwardsNull()
    {
        var runner = new StubCommandRunner();
        using IGatedCommandExecutor executor = new GatedCommandExecutor(
            new FakeWorkspaceManager(), runner, NullLogger<GatedCommandExecutor>.Instance);
        var target = Path.Combine(TestFixtureFileSystem.FindRepositoryRoot(), "RoslynMcp.slnx");

        await executor.ExecuteAsync("workspace", target, ["build"], TimeSpan.FromSeconds(10), CancellationToken.None);

        Assert.HasCount(1, runner.PatternCalls);
        Assert.IsNull(runner.PatternCalls[0]);
    }

    [TestMethod]
    [TestCategory("Process")]
    [Timeout(30_000)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ExecuteAsync_ForwardsPatternsToStreamingProcess(bool stderr)
    {
        using IGatedCommandExecutor executor = new GatedCommandExecutor(
            new FakeWorkspaceManager(), new PowerShellRunner(), NullLogger<GatedCommandExecutor>.Instance);
        var target = Path.Combine(TestFixtureFileSystem.FindRepositoryRoot(), "RoslynMcp.slnx");
        const string sentinel = "gated-executor-early-kill";
        const string reason = "test process emitted the sentinel";
        var stream = stderr ? "Error" : "Out";
        string[] arguments =
        [
            "-NoProfile", "-NonInteractive", "-Command",
            $"[Console]::{stream}.WriteLine('{sentinel}'); [Threading.Thread]::Sleep(25000)"
        ];
        EarlyKillPattern[] patterns = [new(new Regex(sentinel), reason)];

        var execution = await executor.ExecuteAsync(
            "workspace", target, arguments, TimeSpan.FromSeconds(20), patterns, CancellationToken.None);

        Assert.IsFalse(execution.Succeeded);
        Assert.AreEqual(reason, execution.EarlyKillReason);
        StringAssert.Contains(stderr ? execution.StdErr : execution.StdOut, sentinel);
        CollectionAssert.AreEqual(arguments, execution.Arguments.ToArray());
    }

    private static int GetGateCount(GatedCommandExecutor executor)
        => ((ICollection)GetGateDictionary(executor)).Count;

    private static object GetGateDictionary(GatedCommandExecutor executor)
    {
        // _workspaceCommandGates is private (InternalsVisibleTo does not reach it), so read it via
        // reflection rather than widening the field's accessibility just for the test.
        var field = typeof(GatedCommandExecutor).GetField(
            "_workspaceCommandGates", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.IsNotNull(field, "Expected private field _workspaceCommandGates to exist.");
        return field!.GetValue(executor)!;
    }

    private static SemaphoreSlim GetGlobalGate(GatedCommandExecutor executor)
    {
        var field = typeof(GatedCommandExecutor).GetField(
            "_globalCommandGate",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.IsNotNull(field, "Expected private field _globalCommandGate to exist.");
        return (SemaphoreSlim)field.GetValue(executor)!;
    }

    /// <summary>
    /// Stub runner — <see cref="GatedCommandExecutor.ExecuteAsync(string, string, IReadOnlyList{string}, TimeSpan, CancellationToken)"/>
    /// calls it once per invocation; returns a trivial success result without spawning a process.
    /// </summary>
    private sealed class StubCommandRunner : IDotnetCommandRunner
    {
        public List<IReadOnlyList<EarlyKillPattern>?> PatternCalls { get; } = [];

        public Task<CommandExecutionDto> RunAsync(
            string workingDirectory, string targetPath, IReadOnlyList<string> arguments,
            IReadOnlyList<EarlyKillPattern>? earlyKillPatterns, CancellationToken ct)
        {
            PatternCalls.Add(earlyKillPatterns);
            return Task.FromResult(new CommandExecutionDto(
                "dotnet", arguments, workingDirectory, targetPath, 0, true, 1, string.Empty, string.Empty));
        }
    }

    private sealed class ControlledCommandRunner : IDotnetCommandRunner
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;

        public void Release() => _release.TrySetResult();

        public async Task<CommandExecutionDto> RunAsync(
            string workingDirectory, string targetPath, IReadOnlyList<string> arguments,
            IReadOnlyList<EarlyKillPattern>? earlyKillPatterns, CancellationToken ct)
        {
            _entered.TrySetResult();
            await _release.Task.WaitAsync(ct);
            return new CommandExecutionDto(
                "dotnet", arguments, workingDirectory, targetPath, 0, true, 1, string.Empty, string.Empty);
        }
    }

    /// <summary>Holds every invocation until the test releases it by its start order.</summary>
    private sealed class SteppedCommandRunner : IDotnetCommandRunner
    {
        private readonly List<TaskCompletionSource> _releases = [];
        private readonly SemaphoreSlim _entries = new(0);

        public int Started
        {
            get { lock (_releases) return _releases.Count; }
        }

        public async Task NextEntryAsync() =>
            Assert.IsTrue(await _entries.WaitAsync(TimeSpan.FromSeconds(10)), "No command started.");

        public void Release(int index)
        {
            lock (_releases) _releases[index].SetResult();
        }

        public async Task<CommandExecutionDto> RunAsync(
            string workingDirectory, string targetPath, IReadOnlyList<string> arguments,
            IReadOnlyList<EarlyKillPattern>? earlyKillPatterns, CancellationToken ct)
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_releases) _releases.Add(release);
            _entries.Release();
            await release.Task.WaitAsync(ct);
            return new CommandExecutionDto(
                "dotnet", arguments, workingDirectory, targetPath, 0, true, 1, string.Empty, string.Empty);
        }
    }

    private sealed class PowerShellRunner : IDotnetCommandRunner
    {
        private readonly IDotnetCommandRunner _runner = new DotnetCommandRunner();

        public Task<CommandExecutionDto> RunAsync(
            string workingDirectory, string targetPath, IReadOnlyList<string> arguments,
            IReadOnlyList<EarlyKillPattern>? earlyKillPatterns, CancellationToken ct) =>
            _runner.RunAsync(workingDirectory, targetPath, arguments, earlyKillPatterns,
                OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh", ct);
    }

    /// <summary>
    /// Minimal <see cref="IWorkspaceManager"/> stand-in exposing <see cref="RaiseWorkspaceClosed"/>
    /// so the test can drive the close/eviction signal. Unused members throw to surface accidental
    /// coupling immediately.
    /// </summary>
    private sealed class FakeWorkspaceManager : IWorkspaceManager
    {
        public event Action<string>? WorkspaceClosed;
        public event Action<string>? WorkspaceReloaded;

        public void RaiseWorkspaceClosed(string workspaceId) => WorkspaceClosed?.Invoke(workspaceId);
        public void RaiseWorkspaceReloaded(string workspaceId) => WorkspaceReloaded?.Invoke(workspaceId);

        // ----- Unused by GatedCommandExecutor's gate lifecycle; throw to surface coupling -----
        public Task<WorkspaceStatusDto> LoadAsync(string path, EvictPolicy evictPolicy, CancellationToken ct) => throw new NotSupportedException();
        public Task<WorkspaceStatusDto> ReloadAsync(string workspaceId, CancellationToken ct) => throw new NotSupportedException();
        public bool ContainsWorkspace(string workspaceId) => throw new NotSupportedException();
        public bool IsStale(string workspaceId) => throw new NotSupportedException();
        public bool Close(string workspaceId) => throw new NotSupportedException();
        public IReadOnlyList<WorkspaceStatusDto> ListWorkspaces() => throw new NotSupportedException();
        public WorkspaceStatusDto GetStatus(string workspaceId) => throw new NotSupportedException();
        public Task<WorkspaceStatusDto> GetStatusAsync(string workspaceId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ProjectGraphDto GetProjectGraph(string workspaceId) => throw new NotSupportedException();
        public Task<IReadOnlyList<GeneratedDocumentDto>> GetSourceGeneratedDocumentsAsync(string workspaceId, string? projectName, CancellationToken ct) => throw new NotSupportedException();
        public Task<string?> GetSourceTextAsync(string workspaceId, string filePath, CancellationToken ct) => throw new NotSupportedException();
        public int GetCurrentVersion(string workspaceId) => throw new NotSupportedException();
        public long GetCurrentRevision(string workspaceId) => throw new NotSupportedException();
        public Solution GetCurrentSolution(string workspaceId) => throw new NotSupportedException();
        public bool TryApplyChanges(string workspaceId, Solution newSolution) => throw new NotSupportedException();
        public void RestoreVersion(string workspaceId, int version) => throw new NotSupportedException();
        public Project? GetProject(string workspaceId, string projectNameOrPath) => throw new NotSupportedException();
    }
}
