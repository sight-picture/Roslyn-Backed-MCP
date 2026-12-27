using ModelContextProtocol;

namespace RoslynMcp.Host.Stdio.Tools;

/// <summary>
/// Helper for reporting MCP progress via IProgress&lt;ProgressNotificationValue&gt;.
/// The MCP SDK automatically binds IProgress&lt;ProgressNotificationValue&gt; parameters in tools
/// to forward notifications to the client when a ProgressToken is provided.
/// </summary>
/// <remarks>
/// Long-running tools (workspace_load, workspace_warm, build_workspace, test_run) should call
/// <see cref="ReportStage"/> at coarse stage boundaries so clients can render a label. Labels
/// are kebab-case, ≤32 chars, and stable; put counts and paths on Progress/Total, not in the
/// label. Emitted labels are documented at each tool's call site.
/// </remarks>
public static class ProgressHelper
{
    /// <summary>
    /// Reports progress safely, handling null progress instances. Use this overload when no
    /// stage label is meaningful (e.g. tools fast enough that a single 0→1 emission suffices).
    /// </summary>
    public static void Report(IProgress<ProgressNotificationValue>? progress, float current, float? total = null)
    {
        progress?.Report(new ProgressNotificationValue { Progress = current, Total = total });
    }

    /// <summary>
    /// Reports progress with an additional stage label so MCP clients can render a textual
    /// description of the current phase (e.g. "evaluating-msbuild", "running-tests").
    /// </summary>
    /// <param name="progress">The progress sink supplied by the MCP SDK; may be <see langword="null"/>.</param>
    /// <param name="current">Current progress value (typically a stage index, e.g. 1 of 4).</param>
    /// <param name="total">Total progress value (typically the stage count, e.g. 4).</param>
    /// <param name="stageLabel">
    /// Short kebab-case label naming the stage. Stable across releases; clients may key UI
    /// strings off it. See the remarks on <see cref="ProgressHelper"/> for guidance.
    /// </param>
    public static void ReportStage(
        IProgress<ProgressNotificationValue>? progress,
        float current,
        float total,
        string stageLabel)
    {
        progress?.Report(new ProgressNotificationValue
        {
            Progress = current,
            Total = total,
            Message = stageLabel,
        });
    }
}
