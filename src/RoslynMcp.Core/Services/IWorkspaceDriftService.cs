using RoslynMcp.Core.Models;

namespace RoslynMcp.Core.Services;

/// <summary>
/// Compares what a loaded workspace read against the files on disk so callers can branch — invoke
/// <c>workspace_reload</c> only when the workspace is actually behind disk instead of either
/// always-reloading (slow) or never-reloading (silent stale reads after out-of-band
/// <c>Edit</c>/<c>Write</c> mutations).
/// </summary>
/// <remarks>
/// <para>
/// Content is compared, never a time: every document, additional document and analyzer config against
/// the text the workspace holds or, while unread, against the content at the load; and the watched
/// files under the workspace root that are not documents against their content at the load.
/// </para>
/// <para>
/// This is intentionally a thin, deterministic probe — no semantic-model resolution, no
/// project loading. Callers use the resulting recommendation to decide whether to take
/// the cost of <c>workspace_reload</c> before issuing a read.
/// </para>
/// </remarks>
public interface IWorkspaceDriftService
{
    /// <summary>
    /// Probes the loaded workspace for drift between its in-memory snapshot and the
    /// current filesystem state.
    /// </summary>
    /// <param name="workspaceId">The workspace session identifier returned by <c>workspace_load</c>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// A <see cref="WorkspaceDriftResult"/> with <c>Stale=false</c> and
    /// <c>Recommended="noop"</c> when disk holds what the workspace read. Otherwise <c>Stale=true</c>, <c>FilesDrifted</c> populated with
    /// the affected paths in stable alphabetical order, and <c>Recommended="reload"</c>.
    /// </returns>
    Task<WorkspaceDriftResult> CheckDriftAsync(string workspaceId, CancellationToken ct);
}
