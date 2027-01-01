using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Roslyn.Services;

/// <summary>Runs an <c>.editorconfig</c> write for a watched workspace so the watcher can attribute it to the server.</summary>
internal interface IEditorConfigWriteCoordinator
{
    T RunOwnedWrite<T>(string workspaceId, string path, Func<EditorConfigFileTransaction, T> write);
}

/// <summary>Captures a load's baseline and hands the capture to the load that asked for it.</summary>
internal interface ILoadBaselineSource
{
    /// <summary>
    /// As <see cref="IFileWatcherService.CaptureBaseline"/>. <paramref name="snapshot"/> is this call's
    /// capture, or <see langword="null"/> when the workspace is not watched or could not be read.
    /// </summary>
    long CaptureForLoad(string workspaceId, CancellationToken ct, out WatchedTreeSnapshot? snapshot);
}

/// <summary>Holds the config file against competing writes while its snapshot is parsed and changed.</summary>
internal sealed class EditorConfigFileTransaction : IDisposable
{
    private readonly FileStream _stream;

    internal EditorConfigFileTransaction(string path, byte[]? expectedBytes)
    {
        CreatedNewFile = expectedBytes is null;
        _stream = new FileStream(path,
            CreatedNewFile ? FileMode.CreateNew : FileMode.Open,
            FileAccess.ReadWrite, FileShare.Read);
        try
        {
            if (OperatingSystem.IsLinux())
            {
                // POSIX sharing flags do not exclude another process. Cooperating
                // writers can honor this advisory range lock for the transaction.
                _stream.Lock(0, long.MaxValue);
            }
            OriginalBytes = CreatedNewFile ? null : ReadCurrentBytes();
            if (!EditorConfigBytes.AreEqual(expectedBytes, OriginalBytes))
            {
                throw new EditorConfigConcurrentEditException();
            }
        }
        catch
        {
            _stream.Dispose();
            throw;
        }
    }

    internal bool CreatedNewFile { get; }
    internal byte[]? OriginalBytes { get; }
    internal bool WriteStarted { get; private set; }
    internal byte[]? OwnedBytes { get; private set; }

    internal void WriteBytes(byte[] bytes)
    {
        // On POSIX an uncooperative writer can ignore the advisory lock. Check the
        // held inode again immediately before changing it, and refuse known drift.
        var expectedBytes = WriteStarted ? OwnedBytes : CreatedNewFile ? [] : OriginalBytes;
        if (!EditorConfigBytes.AreEqual(expectedBytes, ReadCurrentBytes()))
        {
            throw new EditorConfigConcurrentEditException();
        }
        WriteStarted = true;
        try
        {
            _stream.Position = 0;
            _stream.SetLength(0);
            _stream.Write(bytes);
            _stream.Flush(flushToDisk: true);
        }
        finally
        {
            // A failed write may leave a partial file. Capture those exact server-owned
            // bytes before releasing the handle so a later external replacement is distinct.
            OwnedBytes = ReadCurrentBytes();
        }
    }

    internal void RestoreOriginalBytes()
    {
        try
        {
            _stream.Position = 0;
            _stream.SetLength(0);
            if (OriginalBytes is not null)
            {
                _stream.Write(OriginalBytes);
            }
            _stream.Flush(flushToDisk: true);
        }
        finally
        {
            // Keep the last bytes actually written even when restoration itself fails.
            OwnedBytes = ReadCurrentBytes();
        }
    }

    private byte[] ReadCurrentBytes()
    {
        _stream.Position = 0;
        using var buffer = new MemoryStream();
        _stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    public void Dispose() => _stream.Dispose();
}

/// <summary>Byte-exact comparison of .editorconfig snapshots shared by the transaction and the watcher.</summary>
internal static class EditorConfigBytes
{
    internal static bool AreEqual(byte[]? left, byte[]? right) =>
        left is null ? right is null : right is not null && left.AsSpan().SequenceEqual(right);
}

internal sealed class EditorConfigConcurrentEditException : IOException
{
    internal EditorConfigConcurrentEditException()
        : base("The .editorconfig changed during the coordinated write.") { }

    internal EditorConfigConcurrentEditException(Exception inner)
        : base("The .editorconfig could not be exclusively opened for the coordinated write.", inner) { }
}

internal sealed class EditorConfigUnrecoveredWriteException : IOException
{
    internal EditorConfigUnrecoveredWriteException(Exception inner)
        : base("The .editorconfig write failed and its changed bytes could not be restored.", inner) { }
}

/// <summary>
/// FileSystemWatcher-backed implementation of <see cref="IFileWatcherService"/>.
/// Flags a workspace as stale when a tracked <c>.cs</c>/<c>.csproj</c>/<c>.props</c>/
/// <c>.targets</c>/<c>.sln</c>/<c>.slnx</c>/<c>.editorconfig</c> file changes, and records a reason so
/// <c>workspace_status</c> can distinguish server-generated writes (<c>apply</c>)
/// from genuinely external edits (<c>external-edit</c>).
/// </summary>
/// <remarks>
/// <para>
/// <strong>Topology</strong>: each workspace owns ONE recursive tree watcher on the directory of its
/// solution or project file. It serves source, project, solution and <c>.editorconfig</c> changes under
/// the root and detects deletion or rename of the loaded solution or project file itself. A config above
/// the root also applies to its documents, and removal or move of the root directory, or of any directory
/// above it, is only visible from the removed directory's parent (which retires every workspace beneath
/// it), so every ancestor directory carries one non-recursive watcher that is shared by all workspaces
/// beneath it and reference counted: each additional workspace under the same parent costs one watcher.
/// A failed <see cref="Watch"/> releases everything it acquired. Every watcher is created through an
/// internal factory so tests can inject faults and raise events.
/// </para>
/// <para>
/// <strong>Attribution rule</strong> (<c>workspace-stale-after-external-edit-feedback</c>):
/// watcher-driven marks record <see cref="StaleReasons.ExternalEdit"/> except delayed events
/// whose .editorconfig bytes match a committed server write. Those preserve Apply. The
/// server's solution apply (<c>TryApplyChanges</c>) calls <see cref="MarkStale"/> explicitly. That method is
/// <em>last-writer-wins</em> inside a single stale window
/// (<see cref="ClearStaleIfLoadInputsUnchanged"/> resets to a clean slate); two independent events do not
/// compose. Callers that need to refuse on genuine external drift
/// (<c>change_signature_preview</c> and friends) query <see cref="GetStaleReason"/>; server
/// apply paths must coordinate their own watcher events when attribution matters.
/// </para>
/// <para>
/// <strong>Directory events</strong>: moving a directory reports no event for the files inside it, so
/// the tracked files it added (read from disk) or removed (read from the captures) are marked one by
/// one. A directory without tracked files marks nothing. When those files cannot be known, the
/// workspace is marked stale.
/// </para>
/// <para>
/// <strong>Lost coverage</strong>: a watcher that raises <see cref="FileSystemWatcher.Error"/> may
/// have dropped events. Every subscribed workspace is marked stale and cannot be cleared until a
/// repeated <see cref="Watch"/> (a reload does this before reading disk) replaces its watchers. An
/// unsuccessful replacement leaves the workspace stale.
/// </para>
/// <para>
/// <strong>Buffer overflow</strong>: an <see cref="InternalBufferOverflowException"/> only says that
/// events were dropped, which churn in excluded directories causes on its own. The watchers are
/// replaced and the tracked files are compared with their state at the last load
/// (<see cref="CaptureBaseline"/>); only an added, removed or changed file marks the workspace
/// stale. Without a baseline, with a directory that could not be read, or when the replacement or
/// the comparison fails, the overflow counts as lost coverage.
/// </para>
/// <para>
/// <strong>Clearing after a reload</strong>: <see cref="ClearStaleIfLoadInputsUnchanged"/> clears only
/// when every path marked since the reload's capture still matches it (content hash, last-write time
/// and change time; for an absent path, the directory holding it). No time is compared with a clock,
/// so a preserved or coarse write time cannot hide a change. On a file system without a change time,
/// content and write time that both end as they started are indistinguishable from no change.
/// </para>
/// <para>
/// <strong>Ancestor registration policy</strong>: if any shared ancestor directory watcher cannot
/// be created, <see cref="Watch"/> fails loudly and does not register a degraded partial watch —
/// silently omitting an ancestor would miss external <c>.editorconfig</c> changes above the
/// solution root.
/// </para>
/// <para>
/// <strong>CPU cost</strong>: no periodic scans. The tracked files are hashed once per load, once per
/// overflow burst (one comparison running and one queued per workspace) and, for the paths marked
/// during a reload, once more by its clear. The dominant event risk
/// is <em>over</em>-firing (e.g. during <c>dotnet restore</c>'s <c>obj/</c> churn). We filter out <c>obj/</c>,
/// <c>bin/</c>, and <c>.git/</c> at ingress so a restore does not churn the flag for every file
/// it touches; the flag is a single <see langword="volatile"/> read on the hot path.
/// </para>
/// </remarks>
public sealed class FileWatcherService(ILogger<FileWatcherService> logger)
    : IFileWatcherService, IEditorConfigWriteCoordinator, ILoadBaselineSource
{
    // A watcher comparison can overlap an undo that deletes a newly created config.
    // File.ReadAllBytes uses FileShare.Read, which makes that delete fail on Windows.
    internal static FileStream OpenConfigReadStream(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private readonly ConcurrentDictionary<string, WatcherEntry> _watchers = new(StringComparer.Ordinal);

    // Test seam: every OS watcher (tree and shared ancestor) is created here so a test can inject a
    // faulting or event-raising FileSystemWatcher. Production always uses the plain constructor.
    private readonly Func<string, FileSystemWatcher> _watcherFactory = static directory => new FileSystemWatcher(directory);

    internal FileWatcherService(ILogger<FileWatcherService> logger, Func<string, FileSystemWatcher> watcherFactory)
        : this(logger)
    {
        _watcherFactory = watcherFactory ?? throw new ArgumentNullException(nameof(watcherFactory));
    }

    public event Action<string>? WorkspaceRootMissing;

    // Each FileSystemWatcher owns one inotify instance on Linux, and the default per-user cap is 128.
    // A workspace therefore costs ONE tree watcher plus one subscription per ancestor directory, and the
    // ancestor watchers are shared across workspaces (reference counted), so the footprint stays small
    // enough for the default MaxConcurrentWorkspaces.
    internal const string EditorConfigName = ".editorconfig";

    private static readonly HashSet<string> WatchedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".csproj", ".props", ".targets", ".sln", ".slnx",
    };

    private readonly object _sharedSync = new();
    private readonly Dictionary<string, SharedDirectoryWatcher> _sharedWatchers = new(FileSystemPath.Comparer);

    // Serializes registration so two Watch calls for one id cannot both pass Unwatch and overwrite
    // (and leak) each other's entry. Event callbacks and Unwatch never take it.
    private readonly object _watchSync = new();

    public void Watch(string workspaceId, string workspacePath)
    {
        lock (_watchSync)
        {
            WatchCore(workspaceId, workspacePath);
        }
    }

    private void WatchCore(string workspaceId, string workspacePath)
    {
        // The same registration again keeps its stale state and only restores lost coverage.
        if (_watchers.TryGetValue(workspaceId, out var existing) &&
            FileSystemPath.Comparer.Equals(existing.WorkspacePath, workspacePath))
        {
            if (existing.CoverageLost)
                Rearm(workspaceId, existing);
            return;
        }

        Unwatch(workspaceId);

        var directory = Path.GetDirectoryName(workspacePath);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return;

        var entry = new WatcherEntry(directory, workspacePath);
        var registration = entry.BeginRegistration();
        _watchers[workspaceId] = entry;

        try
        {
            AttachWatchers(workspaceId, entry, registration, entry.AddWatcher);
        }
        catch (Exception ex)
        {
            // Never leave a half-built entry holding inotify instances behind a failed registration.
            // Release exactly this attempt's entry, never a different registration for the same id.
            if (((ICollection<KeyValuePair<string, WatcherEntry>>)_watchers).Remove(new(workspaceId, entry)))
            {
                logger.LogInformation("Stopped file watcher for workspace {WorkspaceId}", workspaceId);
            }

            entry.Dispose();
            if (DescribeStartFailure(ex, workspaceId, OperatingSystem.IsLinux()) is { } described)
            {
                throw described;
            }

            throw;
        }

        logger.LogInformation("Started file watcher for workspace {WorkspaceId} at {Directory}", workspaceId, directory);
    }

    /// <summary>
    /// Creates the tree watcher and ancestor subscriptions of one registration, handing each to
    /// <paramref name="own"/> before anything else can fail.
    /// </summary>
    private void AttachWatchers(string workspaceId, WatcherEntry entry, int registration, Action<IDisposable> own)
    {
        var directory = entry.RootDirectory;
        var workspacePath = entry.WorkspacePath;

        // One recursive watcher covers source, project, solution and .editorconfig files under the
        // root, plus deletion/rename of the loaded solution/project file itself.
        var workspaceFilePath = Path.Combine(directory, Path.GetFileName(workspacePath));
        var tree = _watcherFactory(directory);
        // Owned before it is configured, so a failure below cannot leak it.
        own(tree);
        tree.IncludeSubdirectories = true;
        tree.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName;
        tree.Changed += (_, args) => MarkTreeChange(entry, args.FullPath);
        tree.Created += (_, args) =>
        {
            MarkTreeChange(entry, args.FullPath);
            MarkDirectoryArrived(entry, args.FullPath);
        };
        tree.Deleted += (_, args) =>
        {
            MarkTreeChange(entry, args.FullPath);
            MarkDirectoryGone(entry, args.FullPath);
            // Windows reports the file an overwriting rename replaced as Deleted; only a file that is
            // still absent means the workspace file is really gone.
            if (FileSystemPath.Comparer.Equals(args.FullPath, workspaceFilePath) && !File.Exists(workspaceFilePath))
                RaiseWorkspaceRootMissing(workspaceId);
        };
        tree.Renamed += (_, args) =>
        {
            MarkTreeChange(entry, args.FullPath);
            MarkTreeChange(entry, args.OldFullPath);
            MarkDirectoryArrived(entry, args.FullPath);
            // A renamed file never was a directory that held tracked files.
            if (!File.Exists(args.FullPath))
                MarkDirectoryGone(entry, args.OldFullPath);
            if (FileSystemPath.Comparer.Equals(args.OldFullPath, workspacePath) ||
                FileSystemPath.Comparer.Equals(args.OldFullPath, workspaceFilePath))
                RaiseWorkspaceRootMissing(workspaceId);
        };
        tree.Error += (_, args) => OnWatcherError(workspaceId, entry, registration, args.GetException());
        tree.EnableRaisingEvents = true;

        // A config above the solution directory also applies to its documents, and the root
        // directory's own deletion or rename is only visible from its parent. Both are served by
        // one non-recursive watcher per ancestor directory, shared by every workspace beneath it.
        for (var ancestor = Path.GetDirectoryName(directory); ancestor is not null;
             ancestor = Path.GetDirectoryName(ancestor))
        {
            if (Directory.Exists(ancestor))
            {
                own(Subscribe(ancestor, workspaceId, entry, registration));
            }
        }
    }

    /// <summary>
    /// Replaces the watchers of a registration that lost coverage or overflowed. The new set is
    /// complete before the old one is released, and a failure leaves the workspace stale instead of
    /// propagating.
    /// </summary>
    /// <returns>The new registration, or <see langword="null"/> when the replacement failed.</returns>
    private int? Rearm(string workspaceId, WatcherEntry entry)
    {
        // Coverage is cleared only here, before the new watchers exist, so an error any of them
        // raises while the set is being built is kept.
        var registration = entry.BeginRegistration();
        var replacements = new List<IDisposable>();
        try
        {
            AttachWatchers(workspaceId, entry, registration, replacements.Add);
        }
        catch (Exception ex)
        {
            foreach (var replacement in replacements)
                replacement.Dispose();
            ReportCoverageLost(workspaceId, entry, registration, ex);
            return null;
        }

        entry.ReplaceWatchers(replacements);
        return registration;
    }

    private void OnWatcherError(string workspaceId, WatcherEntry entry, int registration, Exception failure)
    {
        if (failure is InternalBufferOverflowException)
            VerifyAfterOverflow(workspaceId, entry, registration, failure);
        else
            ReportCoverageLost(workspaceId, entry, registration, failure);
    }

    /// <summary>
    /// Restores the watchers after a buffer overflow and marks the workspace stale only for tracked
    /// content that differs from the baseline. Runs on a watcher callback thread, so nothing escapes.
    /// Lock order: <c>VerifySync</c>, <c>_watchSync</c> (rearm only), <c>_sharedSync</c>, the entry's
    /// state lock.
    /// </summary>
    private void VerifyAfterOverflow(string workspaceId, WatcherEntry entry, int registration, Exception overflow)
    {
        // A queued comparison has not read disk yet, so it also answers for this overflow.
        if (!entry.IsCurrentRegistration(registration) || !entry.TryQueueVerification())
            return;

        lock (entry.VerifySync)
        {
            entry.StartQueuedVerification();
            int? rearmed;
            lock (_watchSync)
            {
                if (!_watchers.TryGetValue(workspaceId, out var current) || !ReferenceEquals(current, entry))
                    return;

                rearmed = Rearm(workspaceId, entry);
            }

            if (rearmed is { } replacement)
                CompareWithBaseline(workspaceId, entry, replacement, overflow);
        }

        // Dropped events may include the removal of the workspace file. Raised outside every watcher
        // lock: the subscriber takes the workspace lifecycle lock, which is held around Watch.
        if (!File.Exists(entry.WorkspacePath))
            RaiseWorkspaceRootMissing(workspaceId);
    }

    private void CompareWithBaseline(
        string workspaceId, WatcherEntry entry, int registration, Exception overflow)
    {
        try
        {
            if (!entry.MarkChangesSinceBaseline(
                    WatchedTreeSnapshot.Capture(entry.RootDirectory, CancellationToken.None)))
            {
                ReportCoverageLost(workspaceId, entry, registration, overflow);
                return;
            }

            logger.LogDebug(
                "Compared watched files of workspace {WorkspaceId} after a file watcher buffer overflow", workspaceId);
        }
        catch (Exception ex)
        {
            ReportCoverageLost(workspaceId, entry, registration, ex);
        }
    }

    public long CaptureBaseline(string workspaceId, CancellationToken ct) =>
        ((ILoadBaselineSource)this).CaptureForLoad(workspaceId, ct, out _);

    long ILoadBaselineSource.CaptureForLoad(string workspaceId, CancellationToken ct, out WatchedTreeSnapshot? snapshot)
    {
        snapshot = null;
        if (!_watchers.TryGetValue(workspaceId, out var entry))
            return 0;

        lock (entry.VerifySync)
        {
            var generation = entry.BeginCapture();
            try
            {
                snapshot = WatchedTreeSnapshot.Capture(entry.RootDirectory, ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Without a baseline an overflow counts as lost coverage and a marked path keeps the
                // workspace stale, so the load can proceed.
                logger.LogWarning(
                    "Could not record watched file content for workspace {WorkspaceId}; exceptionType={ExceptionType}",
                    workspaceId,
                    ex.GetType().FullName);
            }

            entry.RecordBaseline(snapshot);
            return generation;
        }
    }

    private void ReportCoverageLost(string workspaceId, WatcherEntry entry, int registration, Exception failure)
    {
        if (!entry.MarkCoverageLost(registration))
            return;

        logger.LogWarning(
            "File watcher coverage lost for workspace {WorkspaceId}; it stays stale until a reload restores the watchers. exceptionType={ExceptionType}{Remedy}",
            workspaceId,
            failure.GetType().FullName,
            failure is IOException && OperatingSystem.IsLinux() ? " " + InotifyLimitRemedy : string.Empty);
    }

    private const string InotifyLimitRemedy =
        "On Linux raise fs.inotify.max_user_instances (and fs.inotify.max_user_watches), or close unused workspaces.";

    /// <summary>
    /// The exception to throw instead of <paramref name="failure"/> when a watcher start fails, or
    /// <see langword="null"/> to rethrow it unchanged. An <see cref="IOException"/> on Linux is the inotify
    /// limit, so the replacement names the settings that raise it.
    /// </summary>
    internal static IOException? DescribeStartFailure(Exception failure, string workspaceId, bool isLinux) =>
        failure is IOException && isLinux
            ? new IOException(
                $"Could not start file watchers for workspace '{workspaceId}': {failure.Message} " +
                InotifyLimitRemedy, failure)
            : null;

    internal bool IsWatchedForTesting(string workspaceId) => _watchers.ContainsKey(workspaceId);

    internal int SharedWatcherCountForTesting
    {
        get
        {
            lock (_sharedSync)
                return _sharedWatchers.Count;
        }
    }

    internal static bool IsWatchedName(string path)
    {
        var name = Path.GetFileName(path);
        return string.Equals(name, EditorConfigName, StringComparison.OrdinalIgnoreCase) ||
               WatchedExtensions.Contains(Path.GetExtension(name));
    }

    private static void MarkTreeChange(WatcherEntry entry, string fullPath)
    {
        if (IsWatchedName(fullPath))
            MarkStaleIfRelevant(entry, fullPath, checkExcludedPaths: true);
    }

    /// <summary>Marks the tracked files that a directory appearing at <paramref name="path"/> added.</summary>
    private static void MarkDirectoryArrived(WatcherEntry entry, string path)
    {
        try
        {
            // The watcher does not descend into directory links, so their files are not tracked.
            if (!Directory.Exists(path) || ShouldIgnorePath(path, entry.RootDirectory) ||
                new DirectoryInfo(path).LinkTarget is not null)
            {
                return;
            }

            if (!WatchedTreeSnapshot.TryListTrackedFiles(entry.RootDirectory, path, out var files))
            {
                entry.MarkStaleWithReason(StaleReasons.ExternalEdit);
                return;
            }

            foreach (var file in files)
                MarkStaleIfRelevant(entry, file, checkExcludedPaths: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Runs on a watcher callback thread, so nothing may escape.
            entry.MarkStaleWithReason(StaleReasons.ExternalEdit);
        }
    }

    /// <summary>Marks the tracked files that a directory leaving <paramref name="path"/> removed.</summary>
    private static void MarkDirectoryGone(WatcherEntry entry, string path)
    {
        if (!ShouldIgnorePath(path, entry.RootDirectory))
            entry.MarkCapturedFilesUnder(path);
    }

    private Subscription Subscribe(string directory, string workspaceId, WatcherEntry entry, int registration)
    {
        lock (_sharedSync)
        {
            // A faulted watcher stays with its current subscribers; new registrations get a fresh one.
            if (!_sharedWatchers.TryGetValue(directory, out var shared) || shared.Failure is not null)
            {
                shared = new SharedDirectoryWatcher(directory, RaiseWorkspaceRootMissing, FaultShared, _watcherFactory);
                _sharedWatchers[directory] = shared;
            }

            var subscription = new Subscription(this, shared, directory, workspaceId, entry, registration);
            shared.Add(subscription);
            // Enabling the watcher can raise Error before this subscriber was added.
            if (shared.Failure is { } failure)
                ReportCoverageLost(workspaceId, entry, registration, failure);
            return subscription;
        }
    }

    private void FaultShared(SharedDirectoryWatcher shared, Exception failure)
    {
        Subscription[] subscribers;
        lock (_sharedSync)
        {
            shared.Failure = failure;
            subscribers = shared.Subscribers;
        }

        // Failure is set first, so a subscriber that rearms gets a new watcher, not this one.
        foreach (var subscriber in subscribers)
            OnWatcherError(subscriber.WorkspaceId, subscriber.Entry, subscriber.Registration, failure);
    }

    private void Unsubscribe(Subscription subscription)
    {
        SharedDirectoryWatcher? orphaned = null;
        var shared = subscription.Shared;
        lock (_sharedSync)
        {
            if (shared.Remove(subscription) == 0)
            {
                // A faulted watcher may already have been replaced for this directory.
                if (_sharedWatchers.TryGetValue(subscription.Directory, out var current) && ReferenceEquals(current, shared))
                    _sharedWatchers.Remove(subscription.Directory);
                orphaned = shared;
            }
        }

        // Disposed outside the lock: a watcher callback may re-enter Unwatch and must not wait on it.
        orphaned?.Dispose();
    }

    private sealed class Subscription(
        FileWatcherService owner, SharedDirectoryWatcher shared, string directory, string workspaceId,
        WatcherEntry entry, int registration) : IDisposable
    {
        private int _disposed;

        public SharedDirectoryWatcher Shared { get; } = shared;
        public int Registration { get; } = registration;
        public string Directory { get; } = directory;
        public string WorkspaceId { get; } = workspaceId;
        public WatcherEntry Entry { get; } = entry;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.Unsubscribe(this);
        }
    }

    /// <summary>One non-recursive watcher on a directory that is an ancestor of one or more watched workspaces.</summary>
    private sealed class SharedDirectoryWatcher : IDisposable
    {
        private readonly FileSystemWatcher _watcher;
        private readonly Action<string> _raiseRootMissing;
        private volatile Subscription[] _subscribers = [];

        public SharedDirectoryWatcher(
            string directory, Action<string> raiseRootMissing, Action<SharedDirectoryWatcher, Exception> fault,
            Func<string, FileSystemWatcher> watcherFactory)
        {
            _raiseRootMissing = raiseRootMissing;
            _watcher = watcherFactory(directory);
            try
            {
                _watcher.IncludeSubdirectories = false;
                _watcher.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName;
                _watcher.Changed += (_, args) => MarkConfig(args.FullPath);
                _watcher.Created += (_, args) => MarkConfig(args.FullPath);
                _watcher.Deleted += (_, args) =>
                {
                    MarkConfig(args.FullPath);
                    RootRemoved(args.FullPath);
                };
                _watcher.Renamed += (_, args) =>
                {
                    MarkConfig(args.FullPath);
                    MarkConfig(args.OldFullPath);
                    RootRemoved(args.OldFullPath);
                };
                _watcher.Error += (_, args) => fault(this, args.GetException());
                _watcher.EnableRaisingEvents = true;
            }
            catch
            {
                _watcher.Dispose();
                throw;
            }
        }

        // Set once under FileWatcherService._sharedSync when the watcher raised Error.
        public Exception? Failure { get; set; }

        public Subscription[] Subscribers => _subscribers;

        // Callers hold FileWatcherService._sharedSync.
        public void Add(Subscription subscription) => _subscribers = [.. _subscribers, subscription];

        public int Remove(Subscription subscription)
        {
            var remaining = _subscribers.Where(s => !ReferenceEquals(s, subscription)).ToArray();
            _subscribers = remaining;
            return remaining.Length;
        }

        private void MarkConfig(string fullPath)
        {
            if (!string.Equals(Path.GetFileName(fullPath), EditorConfigName, StringComparison.OrdinalIgnoreCase))
                return;

            foreach (var subscriber in _subscribers)
                MarkStaleIfRelevant(subscriber.Entry, fullPath, checkExcludedPaths: false);
        }

        /// <summary>
        /// Raises root-missing for every subscriber whose root is <paramref name="removedPath"/> itself or
        /// lies beneath it: removing or moving an ancestor directory takes every workspace under it away.
        /// Runs on the watcher callback thread over the copy-on-write subscriber snapshot; takes no lock.
        /// </summary>
        private void RootRemoved(string removedPath)
        {
            foreach (var subscriber in _subscribers)
            {
                var root = subscriber.Entry.RootDirectory;
                if (FileSystemPath.Comparer.Equals(root, removedPath) ||
                    FileSystemPath.IsStrictDescendant(removedPath, root))
                    _raiseRootMissing(subscriber.WorkspaceId);
            }
        }

        public void Dispose() => _watcher.Dispose();
    }

    public void Unwatch(string workspaceId)
    {
        if (_watchers.TryRemove(workspaceId, out var entry))
        {
            entry.Dispose();
            logger.LogInformation("Stopped file watcher for workspace {WorkspaceId}", workspaceId);
        }
    }

    public bool IsStale(string workspaceId)
    {
        return _watchers.TryGetValue(workspaceId, out var entry) && entry.IsStale;
    }

    public Task WaitForStaleAsync(string workspaceId, CancellationToken ct)
    {
        // Unknown workspace: nothing will ever signal, so don't hand back a task that hangs
        // until cancellation. Mirror IsStale's "unknown == not stale" with an immediate return.
        if (!_watchers.TryGetValue(workspaceId, out var entry))
        {
            return Task.CompletedTask;
        }

        return entry.WaitForStaleAsync(ct);
    }

    public string? GetStaleReason(string workspaceId)
    {
        return _watchers.TryGetValue(workspaceId, out var entry) ? entry.StaleReason : null;
    }

    public void MarkStale(string workspaceId, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        if (_watchers.TryGetValue(workspaceId, out var entry))
        {
            entry.MarkStaleWithReason(reason);
        }
    }

    T IEditorConfigWriteCoordinator.RunOwnedWrite<T>(
        string workspaceId, string path, Func<EditorConfigFileTransaction, T> write)
    {
        if (!_watchers.TryGetValue(workspaceId, out var entry))
        {
            throw new InvalidOperationException($"Workspace '{workspaceId}' is not watched.");
        }

        return entry.RunOwnedWrite(path, write);
    }

    // Test-only unconditional clear (FileWatcherClearStaleAwaiterTests); production clears through
    // ClearStaleIfLoadInputsUnchanged, so this is not part of IFileWatcherService.
    internal void ClearStale(string workspaceId)
    {
        if (_watchers.TryGetValue(workspaceId, out var entry))
        {
            entry.ClearStale();
        }
    }

    public bool ClearStaleIfLoadInputsUnchanged(string workspaceId, long generation)
    {
        if (!_watchers.TryGetValue(workspaceId, out var entry))
        {
            return false;
        }

        if (entry.ClearStaleIfLoadInputsUnchanged(generation) is not { } reason)
        {
            return true;
        }

        logger.LogInformation(
            "Kept workspace {WorkspaceId} stale after reload: {Reason}", workspaceId, reason);
        return false;
    }

    /// <summary>
    /// Feeds one file-system event through the same ingress the OS watcher callbacks use, so tests
    /// can replay a duplicate or delayed event deterministically.
    /// </summary>
    internal void RecordFileChange(string workspaceId, string fullPath)
    {
        if (_watchers.TryGetValue(workspaceId, out var entry))
        {
            MarkStaleIfRelevant(entry, fullPath, checkExcludedPaths: true);
        }
    }

    public void Dispose()
    {
        foreach (var kvp in _watchers)
        {
            kvp.Value.Dispose();
        }
        _watchers.Clear();

        SharedDirectoryWatcher[] leftover;
        lock (_sharedSync)
        {
            leftover = [.. _sharedWatchers.Values];
            _sharedWatchers.Clear();
        }

        foreach (var shared in leftover)
            shared.Dispose();
    }

    private void RaiseWorkspaceRootMissing(string workspaceId)
    {
        var handlers = WorkspaceRootMissing;
        if (handlers is null)
        {
            return;
        }

        foreach (Action<string> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(workspaceId);
            }
            catch (Exception exception)
            {
                logger.LogWarning(
                    "Workspace-root-missing subscriber failed for workspace {WorkspaceId}; exceptionType={ExceptionType}",
                    workspaceId,
                    exception.GetType().FullName);
            }
        }
    }

    private static void MarkStaleIfRelevant(WatcherEntry entry, string fullPath, bool checkExcludedPaths)
    {
        if (checkExcludedPaths && ShouldIgnorePath(fullPath, entry.RootDirectory))
        {
            return;
        }

        // Compare config bytes with the committed owned write under the same state lock.
        // Delayed events for those bytes preserve Apply; different bytes are ExternalEdit.
        entry.MarkFileChange(fullPath);
    }

    internal static bool ShouldIgnorePath(string fullPath, string rootDirectory)
    {
        // Exclusions are relative to the watched workspace root. Inspecting the absolute path
        // makes a workspace rooted at <repo>/.worktrees/<id> ignore every event because the
        // root's own ancestry contains ".worktrees". The relative path still excludes nested
        // worktrees from a primary checkout without suppressing the worktree checkout itself.
        var relativePath = Path.GetRelativePath(rootDirectory, fullPath);
        return ContainsPathSegment(relativePath, "obj") ||
               ContainsPathSegment(relativePath, "bin") ||
               ContainsPathSegment(relativePath, ".git") ||
               ContainsPathSegment(relativePath, ".roslynmcp") ||
               ContainsPathSegment(relativePath, ".worktrees") ||
               relativePath.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)
                   .Any(ForkStorageDirectoryName.IsGenerated);
    }

    private static bool ContainsPathSegment(string path, string segment)
    {
        return path
            .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)
            .Any(part => string.Equals(part, segment, StringComparison.OrdinalIgnoreCase));
    }

    private sealed class WatcherEntry(string rootDirectory, string workspacePath) : IDisposable
    {
        private volatile bool _isStale;
        // Both under _reasonLock. Only the current registration's watchers can report lost coverage.
        private bool _coverageLost;
        private int _registration;
        private string? _staleReason;
        // Both under _reasonLock: what the ExternalEdit marks since the latest capture (or clear)
        // named. A mark without a path cannot be compared with a capture, so it blocks the clear.
        private readonly HashSet<string> _markedPaths = new(FileSystemPath.Comparer);
        private bool _pathlessExternalEdit;
        private readonly object _reasonLock = new();
        private readonly Dictionary<string, byte[]?> _ownedConfigBytes = new(FileSystemPath.Comparer);
        // Guarded by _resourceLock. A tree-watcher Deleted/Renamed callback can end in Unwatch and so
        // Dispose this entry while Watch is still attaching ancestor subscriptions; a resource added
        // after disposal is released immediately instead of leaking its inotify instance.
        private readonly object _resourceLock = new();
        private readonly List<IDisposable> _watchers = [];
        private bool _resourcesDisposed;

        // Completed when the entry flips stale; reset on ClearStale so a reloaded workspace can be
        // awaited again. RunContinuationsAsynchronously keeps the watcher callback that sets the
        // flag from running awaiter continuations inline on the FileSystemWatcher dispatch thread.
        private TaskCompletionSource _staleSignal =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        // All under _reasonLock. The baseline is the tracked content the loaded workspace was
        // read from; a reload's capture stays pending until the reload clears the stale state.
        private WatchedTreeSnapshot? _baseline;
        private WatchedTreeSnapshot? _pendingBaseline;
        private bool _baselineCaptured;
        // The capture of the newest load and its generation; null while it is taken or when it failed.
        private WatchedTreeSnapshot? _latestCapture;
        private long _generation;
        private int _verificationQueued;

        /// <summary>Serializes baseline captures and overflow comparisons of this workspace.</summary>
        public object VerifySync { get; } = new();

        public bool TryQueueVerification() => Interlocked.Exchange(ref _verificationQueued, 1) == 0;

        public void StartQueuedVerification() => Interlocked.Exchange(ref _verificationQueued, 0);

        public bool IsCurrentRegistration(int registration)
        {
            lock (_reasonLock)
            {
                return registration == _registration;
            }
        }

        /// <summary>
        /// Starts the capture of a load: earlier marks are covered by what that load reads, so only
        /// marks from here on are compared with the capture.
        /// </summary>
        public long BeginCapture()
        {
            lock (_reasonLock)
            {
                _markedPaths.Clear();
                _pathlessExternalEdit = false;
                _latestCapture = null;
                return ++_generation;
            }
        }

        public void RecordBaseline(WatchedTreeSnapshot? snapshot)
        {
            lock (_reasonLock)
            {
                _latestCapture = snapshot;
                if (_baselineCaptured)
                {
                    _pendingBaseline = snapshot;
                }
                else
                {
                    _baseline = snapshot;
                    _baselineCaptured = true;
                }
            }
        }

        /// <summary>
        /// Marks the tracked paths of <paramref name="current"/> whose content differs from the
        /// baseline and, while a reload is pending, the paths that differ in content or stamps from
        /// what that reload captured. Both are needed: a failed reload leaves its capture pending, and
        /// a change made before that capture differs only from the baseline. The reload's clear then
        /// decides which of the marked paths it absorbed.
        /// </summary>
        /// <returns><see langword="false"/> when there is no complete baseline to compare with.</returns>
        public bool MarkChangesSinceBaseline(WatchedTreeSnapshot current)
        {
            lock (_reasonLock)
            {
                if (_baseline is null || _baseline.HasUnreadableDirectory || current.HasUnreadableDirectory ||
                    _pendingBaseline is { HasUnreadableDirectory: true })
                {
                    return false;
                }

                var changed = current.ChangedPathsSince(_baseline);
                if (_pendingBaseline is not null)
                    changed.UnionWith(current.RestampedPathsSince(_pendingBaseline));

                foreach (var path in changed)
                    RecordChange(path);

                return true;
            }
        }

        /// <summary>
        /// Marks every file below <paramref name="directory"/> that the loaded workspace's capture or a
        /// pending reload's capture holds. Without a complete answer the mark names no file, unless
        /// the path itself has a watched name and so is already marked.
        /// </summary>
        public void MarkCapturedFilesUnder(string directory)
        {
            lock (_reasonLock)
            {
                var complete = _baseline is not null;
                foreach (var snapshot in new[] { _baseline, _pendingBaseline })
                {
                    if (snapshot is null)
                        continue;

                    if (!snapshot.TryGetFilesUnder(directory, out var files))
                    {
                        complete = false;
                        continue;
                    }

                    foreach (var file in files)
                        RecordChange(file);
                }

                if (!complete && !IsWatchedName(directory))
                    MarkStaleWithReason(StaleReasons.ExternalEdit);
            }
        }

        public string RootDirectory { get; } = rootDirectory;

        public string WorkspacePath { get; } = workspacePath;

        public bool CoverageLost
        {
            get
            {
                lock (_reasonLock)
                {
                    return _coverageLost;
                }
            }
        }

        public int BeginRegistration()
        {
            lock (_reasonLock)
            {
                _coverageLost = false;
                return ++_registration;
            }
        }

        /// <returns><see langword="false"/> when <paramref name="registration"/> is retired.</returns>
        public bool MarkCoverageLost(int registration)
        {
            lock (_reasonLock)
            {
                if (registration != _registration)
                    return false;

                _coverageLost = true;
                // Events may have been dropped, so assume a change the server did not make.
                MarkStaleWithReason(StaleReasons.ExternalEdit);
                return true;
            }
        }

        /// <summary>Swaps in a rearmed watcher set, or releases it when the entry was already disposed.</summary>
        public void ReplaceWatchers(IReadOnlyList<IDisposable> replacements)
        {
            IDisposable[] retired;
            lock (_resourceLock)
            {
                if (_resourcesDisposed)
                {
                    retired = [.. replacements];
                }
                else
                {
                    retired = [.. _watchers];
                    _watchers.Clear();
                    _watchers.AddRange(replacements);
                }
            }

            foreach (var watcher in retired)
                watcher.Dispose();
        }

        public bool IsStale => _isStale;

        public string? StaleReason
        {
            get
            {
                // Volatile read of _isStale gates the reason: if IsStale=false we report null
                // even if a stale reason was previously set and not yet cleared in this memory
                // fence, keeping the (IsStale, StaleReason) pair internally consistent.
                if (!_isStale) return null;
                lock (_reasonLock)
                {
                    return _staleReason;
                }
            }
        }

        public void AddWatcher(IDisposable watcher)
        {
            lock (_resourceLock)
            {
                if (!_resourcesDisposed)
                {
                    _watchers.Add(watcher);
                    return;
                }
            }

            watcher.Dispose();
        }

        public T RunOwnedWrite<T>(string path, Func<EditorConfigFileTransaction, T> write)
        {
            var physicalPath = PhysicalPathResolver.Resolve(path);
            lock (_reasonLock)
            {
                var before = ReadBytesOrNull(physicalPath);
                if (_ownedConfigBytes.TryGetValue(physicalPath, out var previous) &&
                    !EditorConfigBytes.AreEqual(previous, before))
                {
                    _ownedConfigBytes.Remove(physicalPath);
                    MarkStaleWithReason(StaleReasons.ExternalEdit);
                }
                EditorConfigFileTransaction? transaction = null;
                try
                {
                    try
                    {
                        transaction = new EditorConfigFileTransaction(physicalPath, before);
                    }
                    catch (IOException ex)
                    {
                        throw new EditorConfigConcurrentEditException(ex);
                    }
                    var result = write(transaction);
                    var writtenBytes = transaction.OwnedBytes
                        ?? throw new InvalidOperationException("The coordinated .editorconfig write did not write bytes.");
                    transaction.Dispose();
                    transaction = null;
                    _ownedConfigBytes[physicalPath] = writtenBytes;
                    var readable = TryReadBytesOrNull(physicalPath, out var current);
                    if (!readable || !EditorConfigBytes.AreEqual(writtenBytes, current))
                    {
                        MarkStaleWithReason(StaleReasons.ExternalEdit);
                        throw new EditorConfigConcurrentEditException();
                    }
                    else if (_staleReason != StaleReasons.ExternalEdit)
                    {
                        MarkStaleWithReason(StaleReasons.Apply);
                    }
                    return result;
                }
                catch (Exception ex)
                {
                    var writeStarted = transaction?.WriteStarted == true;
                    var createdWithoutWrite = transaction is { CreatedNewFile: true, WriteStarted: false };
                    var pathMatchedOwnedBytes = false;
                    Exception? restorationFailure = null;
                    if (writeStarted && transaction?.OwnedBytes is { } writtenBytes)
                    {
                        try
                        {
                            // Check the pathname before restoring the held handle: on POSIX
                            // a rename can replace the pathname while the old inode is locked.
                            pathMatchedOwnedBytes = EditorConfigBytes.AreEqual(writtenBytes, ReadBytesOrNull(physicalPath));
                            if (pathMatchedOwnedBytes)
                            {
                                transaction.RestoreOriginalBytes();
                            }
                        }
                        catch (Exception restoreEx) when (restoreEx is IOException or UnauthorizedAccessException or ObjectDisposedException)
                        {
                            restorationFailure = restoreEx;
                        }
                    }
                    var ownedBytes = transaction?.OwnedBytes;
                    transaction?.Dispose();
                    var readable = TryReadBytesOrNull(physicalPath, out var after);
                    Exception? cleanupFailure = null;
                    if ((createdWithoutWrite || (pathMatchedOwnedBytes && transaction?.CreatedNewFile == true)) &&
                        after is { Length: 0 })
                    {
                        // Opening a new file is itself a mutation. If the callback failed
                        // before writing, remove that empty file instead of stranding it.
                        try
                        {
                            File.Delete(physicalPath);
                            after = null;
                        }
                        catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException)
                        {
                            cleanupFailure = cleanupEx;
                        }
                    }
                    if (!readable ||
                        (writeStarted && !pathMatchedOwnedBytes && !EditorConfigBytes.AreEqual(before, after)) ||
                        (writeStarted && !EditorConfigBytes.AreEqual(ownedBytes, after) && !EditorConfigBytes.AreEqual(before, after)) ||
                        (!writeStarted && !createdWithoutWrite && !EditorConfigBytes.AreEqual(before, after)) ||
                        (!writeStarted && createdWithoutWrite && after is { Length: > 0 }))
                    {
                        _ownedConfigBytes.Remove(physicalPath);
                        MarkStaleWithReason(StaleReasons.ExternalEdit);
                    }
                    else if (readable && EditorConfigBytes.AreEqual(before, after))
                    {
                        // A failed write can still queue a watcher event. Its unchanged bytes
                        // are not a workspace change and must not turn the workspace stale.
                        _ownedConfigBytes[physicalPath] = after;
                    }
                    else
                    {
                        _ownedConfigBytes[physicalPath] = after;
                        if (_staleReason != StaleReasons.ExternalEdit)
                        {
                            MarkStaleWithReason(StaleReasons.Apply);
                        }
                        var failures = new List<Exception> { ex };
                        if (restorationFailure is not null)
                        {
                            failures.Add(restorationFailure);
                        }
                        if (cleanupFailure is not null)
                        {
                            failures.Add(cleanupFailure);
                        }
                        throw new EditorConfigUnrecoveredWriteException(
                            failures.Count == 1 ? ex : new AggregateException(failures));
                    }
                    if (cleanupFailure is not null)
                    {
                        throw new AggregateException(ex, cleanupFailure);
                    }
                    throw;
                }
            }
        }

        public void MarkFileChange(string path) => RecordChange(path);

        private void RecordChange(string path)
        {
            lock (_reasonLock)
            {
                if (Path.GetFileName(path).Equals(".editorconfig", StringComparison.OrdinalIgnoreCase))
                {
                    string physicalPath;
                    try
                    {
                        physicalPath = PhysicalPathResolver.Resolve(path);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                    {
                        RecordPathMark(path);
                        return;
                    }
                    var readable = TryReadBytesOrNull(physicalPath, out var current);
                    if (readable && _ownedConfigBytes.TryGetValue(physicalPath, out var committed) &&
                        EditorConfigBytes.AreEqual(committed, current))
                    {
                        return;
                    }
                    _ownedConfigBytes.Remove(physicalPath);
                }

                RecordPathMark(path);
            }
        }

        // Callers hold _reasonLock.
        private void RecordPathMark(string path)
        {
            _markedPaths.Add(path);
            SetStale(StaleReasons.ExternalEdit);
        }

        private static byte[]? ReadBytesOrNull(string path)
        {
            if (!File.Exists(path)) return null;

            using var stream = OpenConfigReadStream(path);
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            return buffer.ToArray();
        }

        // Unreadable (sharing or permission failure) is distinct from absent: callers treat it as drift.
        private static bool TryReadBytesOrNull(string path, out byte[]? bytes)
        {
            try
            {
                bytes = ReadBytesOrNull(path);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                bytes = null;
                return false;
            }
        }

        /// <summary>
        /// Returns a task that completes once the entry is (or becomes) stale, honoring
        /// <paramref name="ct"/>. Lets callers await the real staleness signal instead of polling.
        /// </summary>
        public Task WaitForStaleAsync(CancellationToken ct)
        {
            Task signal;
            lock (_reasonLock)
            {
                if (_isStale)
                {
                    return Task.CompletedTask;
                }

                signal = _staleSignal.Task;
            }

            return ct.CanBeCanceled ? signal.WaitAsync(ct) : signal;
        }

        /// <summary>
        /// Marks the entry stale and records <paramref name="reason"/>. Last-writer-wins
        /// inside a single stale window: each call overwrites the prior reason until
        /// <see cref="ClearStale"/> resets the slate. An ExternalEdit marked here names no path.
        /// </summary>
        public void MarkStaleWithReason(string reason)
        {
            lock (_reasonLock)
            {
                _pathlessExternalEdit |= reason == StaleReasons.ExternalEdit;
                SetStale(reason);
            }
        }

        // Callers hold _reasonLock.
        private void SetStale(string reason)
        {
            _staleReason = reason;
            _isStale = true;
            // Release any awaiters parked on WaitForStaleAsync. TrySetResult is a no-op when
            // the signal already fired earlier in this (not-yet-cleared) stale window.
            _staleSignal.TrySetResult();
        }

        /// <summary>
        /// Clears the slate when the load of <paramref name="generation"/> read everything that was
        /// marked. The check and the clear share one <c>_reasonLock</c> section, so a mark cannot slip
        /// between them. A skipped clear touches nothing: the signal stays completed (the entry is
        /// still stale), so no waiter is cancelled or leaked.
        /// </summary>
        /// <returns><see langword="null"/> when cleared, otherwise why the entry stays stale.</returns>
        public string? ClearStaleIfLoadInputsUnchanged(long generation)
        {
            lock (_reasonLock)
            {
                if (_coverageLost)
                    return "file watcher coverage is not restored";
                if (generation != _generation)
                    return "a later load captured the watched files again";
                if (_pathlessExternalEdit)
                    return "an external edit without a file was recorded during the load";
                if (!_markedPaths.All(path => _latestCapture?.Matches(path) == true))
                    return "a watched file changed during the load";

                // Promoted in the same section as the clear: a comparison sees both or neither.
                if (_pendingBaseline is not null)
                {
                    _baseline = _pendingBaseline;
                    _pendingBaseline = null;
                }

                ClearStale();
                return null;
            }
        }

        public void ClearStale()
        {
            lock (_reasonLock)
            {
                _isStale = false;
                _staleReason = null;
                _markedPaths.Clear();
                _pathlessExternalEdit = false;
                // Cancel the outgoing signal BEFORE replacing it. An awaiter parked on
                // WaitForStaleAsync holds a reference to this exact TCS's Task; swapping in a fresh
                // one without resolving the old leaves that awaiter stranded until ITS OWN
                // CancellationToken deadline. A clear/re-arm is the abandonment of the pending
                // stale-wait (the entry just went clean, the opposite of stale), so cancellation —
                // not completion — is the correct signal: completing would falsely wake the awaiter
                // as "stale" when IsStale is now false. TrySetCanceled is a no-op when the TCS
                // already fired earlier in this stale window, and races safely with a concurrent
                // SetStale completer (both use the Try* form under _reasonLock).
                _staleSignal.TrySetCanceled();
                // Arm a fresh signal so a post-reload write can be awaited again.
                _staleSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public void Dispose()
        {
            IDisposable[] resources;
            lock (_resourceLock)
            {
                _resourcesDisposed = true;
                resources = [.. _watchers];
                _watchers.Clear();
            }

            foreach (var w in resources)
                w.Dispose();
        }
    }
}
