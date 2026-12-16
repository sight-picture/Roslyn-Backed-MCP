using System.Diagnostics;
using Microsoft.Extensions.Logging;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Roslyn.Services;

/// <summary>
/// Shared infrastructure for executing <c>dotnet</c> CLI commands with global and per-workspace
/// concurrency gates and timeout enforcement. Used by <see cref="BuildService"/>
/// and <see cref="TestRunnerService"/> to eliminate duplicated gating and process logic.
/// </summary>
public sealed class GatedCommandExecutor : IGatedCommandExecutor, IAsyncDisposable
{
    private static readonly Action<ILogger, string, string, int, Exception?> LogCommandExecuted =
        LoggerMessage.Define<string, string, int>(
            LogLevel.Information, new EventId(LogEvents.CommandExecuted, LogEvents.CommandExecutedName),
            "Executed dotnet command for {TargetPath}: {Arguments} (ExitCode={ExitCode})");

    // Gate-level boundary: the runner cannot see queue wait or the timeout-vs-cancel distinction (the
    // total budget includes queue wait and is converted to TimeoutException here), and queue-wait timeouts
    // never reach the runner. The runner owns the separate process-lifetime record.
    private static readonly Action<ILogger, string, string, string, long, long, int?, Exception?> LogCommandGateCompleted =
        LoggerMessage.Define<string, string, string, long, long, int?>(
            LogLevel.Information,
            new EventId(LogEvents.CommandGateCompleted, LogEvents.CommandGateCompletedName),
            "dotnet gate boundary: verb={Verb} targetKind={TargetKind} outcome={Outcome} queueWaitMs={QueueWaitMs} durationMs={DurationMs} exitCode={ExitCode}");

    private readonly SemaphoreSlim _globalCommandGate;
    private readonly object _lifecycleLock = new();
    // Holds a gate only while a caller leases it, so a closed or evicted workspace leaves nothing behind
    // and no lifecycle event can drop a gate that a command is still using.
    private readonly Dictionary<string, WorkspaceCommandGate> _workspaceCommandGates = new(StringComparer.Ordinal);
    private TaskCompletionSource? _shutdown;
    private int _activeExecutions;

    private readonly IWorkspaceManager _workspaceManager;
    private readonly IDotnetCommandRunner _commandRunner;
    private readonly ILogger<GatedCommandExecutor> _logger;

    public GatedCommandExecutor(
        IWorkspaceManager workspaceManager,
        IDotnetCommandRunner commandRunner,
        ILogger<GatedCommandExecutor> logger)
        : this(workspaceManager, commandRunner, logger, Math.Clamp(Environment.ProcessorCount / 4, 1, 4))
    {
    }

    // Test seam: the host-derived limit is 1 below eight processors, which cannot show two callers
    // of one workspace competing on the workspace gate itself.
    internal GatedCommandExecutor(
        IWorkspaceManager workspaceManager,
        IDotnetCommandRunner commandRunner,
        ILogger<GatedCommandExecutor> logger,
        int globalLimit)
    {
        _workspaceManager = workspaceManager;
        _commandRunner = commandRunner;
        _logger = logger;
        _globalCommandGate = new SemaphoreSlim(globalLimit, globalLimit);
    }

    public Task<CommandExecutionDto> ExecuteAsync(
        string workspaceId,
        string targetPath,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken ct)
        => ExecuteAsync(workspaceId, targetPath, arguments, timeout, earlyKillPatterns: null, ct);

    public async Task<CommandExecutionDto> ExecuteAsync(
        string workspaceId,
        string targetPath,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        IReadOnlyList<EarlyKillPattern>? earlyKillPatterns,
        CancellationToken ct)
    {
        var deadline = TimeProvider.System.GetUtcNow() + timeout;
        WorkspaceCommandGate? workspaceGate;
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_shutdown is not null, this);
            if (!_workspaceCommandGates.TryGetValue(workspaceId, out workspaceGate))
            {
                workspaceGate = new WorkspaceCommandGate();
                _workspaceCommandGates.Add(workspaceId, workspaceGate);
            }

            workspaceGate.Leases++;
            _activeExecutions++;
        }

        try
        {
            return await RunAdmittedAsync(workspaceGate.Semaphore, targetPath, arguments, timeout, deadline, earlyKillPatterns, ct)
                .ConfigureAwait(false);
        }
        finally
        {
            lock (_lifecycleLock)
            {
                if (--workspaceGate.Leases == 0)
                {
                    _workspaceCommandGates.Remove(workspaceId);
                    workspaceGate.Semaphore.Dispose();
                }

                _activeExecutions--;
                CompleteShutdownIfDrained();
            }
        }
    }

    private async Task<CommandExecutionDto> RunAdmittedAsync(
        SemaphoreSlim workspaceGate,
        string targetPath,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        DateTimeOffset deadline,
        IReadOnlyList<EarlyKillPattern>? earlyKillPatterns,
        CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        var globalGateAcquired = false;
        var workspaceGateAcquired = false;
        var gateTimer = Stopwatch.StartNew();
        long? queueWaitMs = null;
        var outcome = "failed";
        int? exitCode = null;

        try
        {
            await _globalCommandGate.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            globalGateAcquired = true;
            await workspaceGate.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            workspaceGateAcquired = true;
            queueWaitMs = gateTimer.ElapsedMilliseconds;

            var workingDirectory = GetWorkingDirectory(targetPath);
            var config = ForkAdmissionMaterial.Find(targetPath);
            var admissionExecution = config is null ? null : await ForkAdmissionExecution.CreateAsync(config, deadline, TimeProvider.System, _logger, timeoutCts.Token).ConfigureAwait(false);
            CommandExecutionDto execution;
            var completedCommand = false;
            try
            {
                execution = await _commandRunner
                    .RunAsync(workingDirectory, targetPath, admissionExecution?.Arguments(arguments) ?? arguments, earlyKillPatterns, timeoutCts.Token)
                    .ConfigureAwait(false);
                admissionExecution?.Complete();
                admissionExecution?.ThrowIfRefused();
                completedCommand = true;
            }
            finally
            {
                admissionExecution?.Dispose();
                if (admissionExecution?.CleanupWarning is { } warning)
                {
                    _logger.LogWarning("{Warning}", warning);
                    if (completedCommand) throw new PublicInvalidOperationException(
                        "The native fork invocation could not clean up its admission material. Recreate the fork before retrying.",
                        InvalidOperationErrors.Internal(warning));
                }
            }

            LogCommandExecuted(_logger, targetPath, string.Join(" ", arguments), execution.ExitCode, null);

            outcome = "completed";
            exitCode = execution.ExitCode;
            return execution;
        }
        catch (OperationCanceledException oce) when (!ct.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            outcome = "timeout";
            // The caught OCE is carried as InnerException so cancellation provenance (which token
            // fired, original stack trace) survives the reclassification for logs/diagnostics.
            throw new TimeoutException(
                $"The command 'dotnet {string.Join(" ", arguments)}' did not complete within the total timeout budget of {timeout.TotalMinutes:F1} minute(s), including queue wait.",
                oce);
        }
        catch (OperationCanceledException)
        {
            outcome = "cancelled";
            throw;
        }
        finally
        {
            if (workspaceGateAcquired)
            {
                workspaceGate.Release();
            }

            if (globalGateAcquired)
            {
                _globalCommandGate.Release();
            }

            gateTimer.Stop();
            LogCommandGateCompleted(
                _logger,
                CommandBoundaryTelemetry.Verb(arguments),
                CommandBoundaryTelemetry.TargetKind(targetPath),
                outcome,
                queueWaitMs ?? gateTimer.ElapsedMilliseconds,
                gateTimer.ElapsedMilliseconds,
                exitCode,
                null);
        }
    }

    public ProjectStatusDto ResolveProject(string workspaceId, string projectName) =>
        WorkspaceProjectResolver.Resolve(_workspaceManager, workspaceId, projectName);

    internal static string GetWorkingDirectory(string targetPath)
    {
        if (Directory.Exists(targetPath))
        {
            return targetPath;
        }

        var directory = Path.GetDirectoryName(targetPath);
        return string.IsNullOrWhiteSpace(directory) ? Environment.CurrentDirectory : directory;
    }

    // An admitted command can use synchronous Dispose without waiting on itself.
    public void Dispose() => RequestShutdown();

    public ValueTask DisposeAsync() => new(RequestShutdown());

    private Task RequestShutdown()
    {
        lock (_lifecycleLock)
        {
            if (_shutdown is null)
            {
                _shutdown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                CompleteShutdownIfDrained();
            }

            return _shutdown.Task;
        }
    }

    // The lifecycle lock protects the count, shutdown completion, and gate registry.
    private void CompleteShutdownIfDrained()
    {
        if (_shutdown is null || _shutdown.Task.IsCompleted || _activeExecutions != 0)
        {
            return;
        }

        // Every lease is returned once no execution is active, so no workspace gate remains here.
        _globalCommandGate.Dispose();
        _shutdown.SetResult();
    }

    private sealed class WorkspaceCommandGate
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        /// <summary>Admitted callers holding or awaiting the gate. Guarded by the lifecycle lock.</summary>
        public int Leases { get; set; }
    }
}
