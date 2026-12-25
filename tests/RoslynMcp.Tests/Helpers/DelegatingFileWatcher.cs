using RoslynMcp.Core.Services;

namespace RoslynMcp.Tests.Helpers;

/// <summary>
/// Pass-through <see cref="IFileWatcherService"/>; with no <paramref name="inner"/> watcher every call
/// does nothing and no workspace is ever stale. Derive and override the virtual members a test needs to
/// observe or intercept. Only this type declares the capture and clear members: observe them through
/// <see cref="OnBaselineCaptured"/> and <see cref="OnStaleCleared"/>.
/// </summary>
internal abstract class DelegatingFileWatcher(IFileWatcherService? inner = null) : IFileWatcherService
{
    public virtual event Action<string>? WorkspaceRootMissing
    {
        add
        {
            if (inner is not null) inner.WorkspaceRootMissing += value;
        }
        remove
        {
            if (inner is not null) inner.WorkspaceRootMissing -= value;
        }
    }

    public virtual void Watch(string workspaceId, string workspacePath) => inner?.Watch(workspaceId, workspacePath);

    public long CaptureBaseline(string workspaceId, CancellationToken ct)
    {
        var generation = inner?.CaptureBaseline(workspaceId, ct) ?? 0;
        OnBaselineCaptured(workspaceId);
        return generation;
    }

    public virtual void Unwatch(string workspaceId) => inner?.Unwatch(workspaceId);

    public virtual bool IsStale(string workspaceId) => inner?.IsStale(workspaceId) ?? false;

    public Task WaitForStaleAsync(string workspaceId, CancellationToken ct) =>
        inner?.WaitForStaleAsync(workspaceId, ct) ?? Task.CompletedTask;

    public string? GetStaleReason(string workspaceId) => inner?.GetStaleReason(workspaceId);

    public void MarkStale(string workspaceId, string reason) => inner?.MarkStale(workspaceId, reason);

    public bool ClearStaleIfLoadInputsUnchanged(string workspaceId, long generation)
    {
        var cleared = inner?.ClearStaleIfLoadInputsUnchanged(workspaceId, generation) ?? false;
        OnStaleCleared(workspaceId, cleared);
        return cleared;
    }

    public virtual void Dispose() => inner?.Dispose();

    /// <summary>Runs after the inner watcher recorded the baseline of a load.</summary>
    protected virtual void OnBaselineCaptured(string workspaceId)
    {
    }

    /// <summary>Runs after a clear attempt; <paramref name="cleared"/> is its result.</summary>
    protected virtual void OnStaleCleared(string workspaceId, bool cleared)
    {
    }
}
