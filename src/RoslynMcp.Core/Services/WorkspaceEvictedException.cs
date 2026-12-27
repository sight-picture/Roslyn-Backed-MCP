namespace RoslynMcp.Core.Services;

/// <summary>
/// Thrown when a workspace lookup misses because the session was evicted (host recycle
/// or an earlier <c>workspace_close</c>). <c>ToolErrorHandler</c> maps this to
/// <c>WorkspaceEvicted</c> so callers recover with <c>workspace_load</c> instead of
/// treating it as a typo'd workspace id.
/// </summary>
/// <remarks>
/// Derives from <see cref="System.Collections.Generic.KeyNotFoundException"/> so existing
/// <c>catch (KeyNotFoundException)</c> sites keep working; the handler still selects the
/// nearer <c>WorkspaceEvicted</c> category.
/// </remarks>
public sealed class WorkspaceEvictedException : System.Collections.Generic.KeyNotFoundException
{
    /// <summary>
    /// Identifier of the workspace that was looked up. Carried separately from
    /// <see cref="System.Exception.Message"/> so consumers can branch without parsing
    /// the message string.
    /// </summary>
    public string WorkspaceId { get; }

    /// <summary>
    /// UTC timestamp when the CURRENT host process started. Always populated; the
    /// envelope surfaces this so callers can correlate with <c>server_info</c>'s
    /// <c>connection.serverStartedAt</c> field and confirm the process identity.
    /// </summary>
    public DateTimeOffset ServerStartedAtUtc { get; }

    /// <summary>
    /// UTC timestamp when the workspace was originally loaded. Populated for
    /// same-process evictions where the manager retained the prior <c>loadedAt</c>;
    /// <see langword="null"/> for cross-process recycle evictions where the prior
    /// process's <c>loadedAt</c> was lost with the process. The envelope omits this
    /// field via <c>JsonIgnoreCondition.WhenWritingNull</c> when null so cold-start
    /// envelopes remain compact.
    /// </summary>
    public DateTimeOffset? WorkspaceLoadedAtUtc { get; }

    /// <summary>
    /// Absolute path of the solution/project file the evicted workspace was originally
    /// loaded from. Populated for same-process evictions where the manager retained the
    /// session's <c>LoadedPath</c>; <see langword="null"/> for cross-process recycle
    /// evictions where the prior session metadata was lost with the process. When
    /// non-null, recovery code can reload the original workspace. Public error envelopes
    /// omit this path; callers recover using their original workspace-load input.
    /// </summary>
    public string? LoadedPath { get; }

    /// <summary>
    /// Constructs the exception for a same-process eviction where the original
    /// <c>loadedAt</c> and <c>loadedPath</c> are known.
    /// </summary>
    public WorkspaceEvictedException(
        string workspaceId,
        DateTimeOffset serverStartedAtUtc,
        DateTimeOffset workspaceLoadedAtUtc,
        string loadedPath,
        string message)
        : base(message)
    {
        WorkspaceId = workspaceId;
        ServerStartedAtUtc = serverStartedAtUtc;
        WorkspaceLoadedAtUtc = workspaceLoadedAtUtc;
        LoadedPath = loadedPath;
    }

    /// <summary>
    /// Constructs the exception for a cross-process recycle eviction where the prior
    /// session's <c>loadedAt</c> and <c>loadedPath</c> are unrecoverable.
    /// </summary>
    public WorkspaceEvictedException(
        string workspaceId,
        DateTimeOffset serverStartedAtUtc,
        string message)
        : base(message)
    {
        WorkspaceId = workspaceId;
        ServerStartedAtUtc = serverStartedAtUtc;
        WorkspaceLoadedAtUtc = null;
        LoadedPath = null;
    }
}

/// <summary>
/// Process-wide recycle-context publisher that <c>WorkspaceManager</c> consults on a
/// workspace lookup miss. Static so Roslyn can read the host-startup signal without
/// depending on the host-stdio assembly.
/// </summary>
/// <remarks>
/// <c>Program.cs</c> calls <see cref="PublishRecycleContext"/> once at startup.
/// Tests call <see cref="Reset"/> in teardown.
/// </remarks>
public static class WorkspaceEvictionRegistry
{
    private static readonly object s_lock = new();
    private static DateTimeOffset s_serverStartedAtUtc = DateTimeOffset.UtcNow;
    private static string? s_previousRecycleReason;

    /// <summary>
    /// UTC timestamp the current host process started. Defaulted to the static-ctor
    /// time so unit tests that construct <c>WorkspaceManager</c> without booting the
    /// full host get a non-null value. Production code overwrites this via
    /// <see cref="PublishRecycleContext"/> with the value sourced from
    /// <c>Process.StartTime.ToUniversalTime()</c> for accuracy.
    /// </summary>
    public static DateTimeOffset ServerStartedAtUtc
    {
        get { lock (s_lock) { return s_serverStartedAtUtc; } }
    }

    /// <summary>
    /// Recycle reason recorded by the prior host process at graceful shutdown
    /// (<c>"graceful"</c>) or normalized to <c>"unknown"</c> for stale records.
    /// <see langword="null"/> on a cold start (no prior process recorded).
    /// </summary>
    public static string? PreviousRecycleReason
    {
        get { lock (s_lock) { return s_previousRecycleReason; } }
    }

    /// <summary>
    /// <see langword="true"/> when <see cref="PreviousRecycleReason"/> is non-null —
    /// any prior-process recycle signal flips this on. Workspace lookups inside a
    /// freshly-started host that returns <see langword="true"/> here surface as
    /// <see cref="WorkspaceEvictedException"/> instead of bare
    /// <see cref="System.Collections.Generic.KeyNotFoundException"/> when the
    /// session set is empty (the prior process owned the now-missing ids).
    /// </summary>
    public static bool WasHostRecycled
    {
        get { lock (s_lock) { return s_previousRecycleReason is not null; } }
    }

    /// <summary>
    /// Publishes the current host process's start time and the prior process's recycle
    /// reason for <c>WorkspaceManager</c> to consult on workspace lookup misses. Called
    /// once at host startup from <c>Program.cs</c> immediately after reading the prior
    /// process's metadata.
    /// </summary>
    /// <param name="serverStartedAtUtc">When the current host process started.</param>
    /// <param name="previousRecycleReason">
    /// Recycle reason from the prior process's metadata file (e.g. <c>"graceful"</c>),
    /// or <see langword="null"/> on a cold start with no prior record.
    /// </param>
    public static void PublishRecycleContext(DateTimeOffset serverStartedAtUtc, string? previousRecycleReason)
    {
        lock (s_lock)
        {
            s_serverStartedAtUtc = serverStartedAtUtc;
            s_previousRecycleReason = previousRecycleReason;
        }
    }

    /// <summary>
    /// Test hook — restores the registry to its cold-start state (no recycle, default
    /// server-started timestamp). Production code should never call this.
    /// </summary>
    public static void Reset()
    {
        lock (s_lock)
        {
            s_serverStartedAtUtc = DateTimeOffset.UtcNow;
            s_previousRecycleReason = null;
        }
    }
}
