namespace RoslynMcp.Core.Services;

/// <summary>
/// Watches the file system for changes in loaded workspace directories
/// and tracks which workspaces have become stale.
/// </summary>
public interface IFileWatcherService : IDisposable
{
    /// <summary>
    /// Raised when the directory containing a watched workspace disappears. Implementations
    /// that do not support root lifecycle signals may retain the default no-op accessors.
    /// </summary>
    event Action<string>? WorkspaceRootMissing
    {
        add { }
        remove { }
    }

    /// <summary>
    /// Start watching for changes in the directory containing the loaded workspace. Calling it again
    /// for a watched workspace and the same path keeps the stale state and restores any watcher
    /// coverage that was lost; a restore that fails leaves the workspace stale.
    /// </summary>
    void Watch(string workspaceId, string workspacePath);

    /// <summary>
    /// Records the state of the watched files of a watched workspace for the load that follows. Call it
    /// after <see cref="Watch"/> and before reading disk for a load. Changes marked before this call
    /// are covered by that load; <see cref="ClearStaleIfLoadInputsUnchanged"/> compares later marks
    /// with this record. After a watcher buffer overflow only content that differs from the record
    /// marks the workspace stale. The first record applies at once; a later one replaces it when the
    /// clear succeeds.
    /// </summary>
    /// <returns>The generation of this record, to pass to the clear; 0 for an unknown workspace.</returns>
    long CaptureBaseline(string workspaceId, CancellationToken ct);

    /// <summary>Stop watching a workspace.</summary>
    void Unwatch(string workspaceId);

    /// <summary>Check if a workspace has pending file changes since last load/reload.</summary>
    bool IsStale(string workspaceId);

    /// <summary>
    /// Returns a task that completes as soon as the workspace is (or becomes) stale. If the
    /// workspace is already stale the returned task is already completed; otherwise it completes
    /// the next time the staleness flag flips (watcher event or an explicit
    /// <see cref="MarkStale"/>). Lets callers await the actual staleness signal instead of
    /// polling, removing the wall-clock race against the OS-level file-system event dispatcher.
    /// </summary>
    /// <remarks>
    /// The task is canceled (faulted with <see cref="OperationCanceledException"/>) if
    /// <paramref name="ct"/> fires. An unknown workspace returns an already-completed task — a
    /// caller that has not yet started watching cannot wait for a signal that will never arrive.
    /// </remarks>
    Task WaitForStaleAsync(string workspaceId, CancellationToken ct);

    /// <summary>
    /// Returns the reason the workspace is stale, or <see langword="null"/> when it is not
    /// stale (or the workspace is unknown). Possible values:
    /// <list type="bullet">
    ///   <item><description><see cref="StaleReasons.ExternalEdit"/> — a tracked file changed
    ///     on disk outside the server's apply channel (e.g. an editor overwrote a <c>.cs</c>
    ///     file). Write-preview tools should refuse and direct the caller to
    ///     <c>workspace_reload</c>.</description></item>
    ///   <item><description><see cref="StaleReasons.Apply"/> — the staleness was recorded by the
    ///     server's own <c>TryApplyChanges</c>/edit path. Auto-reload is safe.</description></item>
    ///   <item><description><see cref="StaleReasons.Restore"/> — an undo / revert path touched
    ///     on-disk files and re-seeded the watcher state. Auto-reload is safe.</description></item>
    /// </list>
    /// </summary>
    string? GetStaleReason(string workspaceId);

    /// <summary>
    /// Programmatically marks the workspace as stale with the given reason. Used by the server
    /// to distinguish its own apply/restore writes from genuinely external edits. Semantics
    /// are <em>last-writer-wins</em> within a single stale window: each call overwrites the
    /// prior reason until <see cref="ClearStaleIfLoadInputsUnchanged"/> resets the slate.
    /// </summary>
    void MarkStale(string workspaceId, string reason);

    /// <summary>
    /// Clears the stale flag when the load that started at <paramref name="generation"/> read
    /// everything marked since: watcher coverage is intact, no newer record was taken, and every file
    /// named by an <see cref="StaleReasons.ExternalEdit"/> mark since the record still matches it
    /// (content and file-system stamps; a path that was absent is still absent with its directory
    /// unchanged). A duplicate or delayed event for a write the load already read therefore clears.
    /// </summary>
    /// <remarks>
    /// No time is compared with a clock. An <see cref="StaleReasons.ExternalEdit"/> mark that names no
    /// file (<see cref="MarkStale"/>) keeps the workspace stale until the next record.
    /// <see cref="StaleReasons.Apply"/> and <see cref="StaleReasons.Restore"/> marks never keep the
    /// workspace stale here: the server's own writes are on disk before a reload starts. Returns
    /// <see langword="true"/> when the flag was cleared; <see langword="false"/> when it was kept
    /// (nothing changes: flag, reason and pending <see cref="WaitForStaleAsync"/> waiters are left
    /// exactly as they were) or the workspace is unknown.
    /// </remarks>
    bool ClearStaleIfLoadInputsUnchanged(string workspaceId, long generation);
}

/// <summary>
/// Canonical string constants for the <c>staleReason</c> field on
/// <see cref="Models.WorkspaceStatusDto"/> and <see cref="IFileWatcherService.GetStaleReason"/>.
/// Kept alongside the interface so host / test code can reference the constants without
/// depending on Roslyn services.
/// </summary>
public static class StaleReasons
{
    /// <summary>
    /// A tracked <c>.cs</c>/<c>.csproj</c>/<c>.props</c>/<c>.targets</c>/<c>.sln</c>/<c>.slnx</c>
    /// file changed on disk outside the server's apply channel. Set by watcher-driven events
    /// (the default for any file-system change the server did not pre-attribute). This is the
    /// condition write-preview tools (change_signature_preview, move_type_to_file_preview, etc.)
    /// must refuse on — auto-reload would silently swallow the external drift.
    /// </summary>
    public const string ExternalEdit = "external-edit";

    /// <summary>
    /// The workspace became stale because the server itself just applied an edit
    /// (<c>apply_text_edit</c>, <c>apply_multi_file_edit</c>, <c>TryApplyChanges</c>, …).
    /// Auto-reload is safe; write-preview tools do not need to refuse.
    /// </summary>
    public const string Apply = "apply";

    /// <summary>
    /// The workspace became stale because an undo / revert path rewrote files to their
    /// pre-apply contents. Auto-reload is safe.
    /// </summary>
    public const string Restore = "restore";
}
