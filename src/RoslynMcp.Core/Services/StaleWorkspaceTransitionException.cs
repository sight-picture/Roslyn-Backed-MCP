namespace RoslynMcp.Core.Services;

/// <summary>
/// Thrown when a workspace state-read races an in-flight auto-reload and cannot be
/// served from a coherent snapshot. <c>ToolErrorHandler</c> maps this to the
/// <c>StaleWorkspaceTransition</c> envelope category; the failure is retryable
/// after <c>workspace_reload</c> or once the reload settles.
/// </summary>
public sealed class StaleWorkspaceTransitionException : Exception
{
    /// <summary>
    /// Identifier of the workspace that was in transition when the read failed.
    /// Carried separately from <see cref="Exception.Message"/> so the error envelope
    /// can surface it in <c>_meta</c> without re-parsing the message string.
    /// </summary>
    public string WorkspaceId { get; }

    public StaleWorkspaceTransitionException(string workspaceId, string message, Exception? inner = null)
        : base(message, inner)
    {
        WorkspaceId = workspaceId;
    }
}
