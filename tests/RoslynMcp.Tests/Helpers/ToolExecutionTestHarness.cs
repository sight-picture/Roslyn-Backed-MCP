using System.Diagnostics;
using RoslynMcp.Core.Services;
using RoslynMcp.Host.Stdio.Tools;

namespace RoslynMcp.Tests.Helpers;

/// <summary>
/// In-process approximation of the metrics scope <c>StructuredDispatchPipeline</c> opens and the
/// terminal projection <c>StructuredResultProjector</c> applies to each
/// <c>tools/call</c> dispatch, intended as a unit-test harness for
/// <see cref="ClassifyAndFormat"/> and
/// <see cref="ToolErrorHandler.InjectMetaIfPossible"/>. Keeping this logic in the test
/// project (instead of shipping a redundant path in production) means:
/// <list type="bullet">
///   <item>Production has a single error boundary — the filter — with no sibling wrappers.</item>
///   <item>Unit tests can still assert classifier + envelope + <c>_meta</c> behavior
///         without constructing a real <c>RequestContext</c>, transport, and DI graph.</item>
///   <item>Filter-level regressions live in <c>StructuredCallToolFilterTests</c>
///         (end-to-end path, including pre-binding failures).</item>
/// </list>
/// This harness reproduces only the ambient-metrics scope, elapsed recording,
/// <see cref="OperationCanceledException"/> rethrow, <c>ClassifyAndFormat</c>, and <c>_meta</c>
/// injection. It omits logging, InternalError exception reporting, missing-required-parameter
/// refinement, McpException/McpProtocolException passthrough (production rethrows them; the harness
/// turns them into error envelopes), MRTR input-required handling, protocol result shaping, and
/// <c>find_references</c> paging; assert those through the real pipeline
/// (<c>StructuredCallToolFilterTests</c> and the wire suites).
/// </summary>
internal static class ToolExecutionTestHarness
{
    /// <summary>
    /// Classifies an exception and returns the formatted JSON error envelope (without
    /// <c>_meta</c>) via <see cref="ToolErrorHandler.ClassifyError"/> +
    /// <see cref="ToolErrorHandler.FormatErrorResponse"/>. Production uses those two calls
    /// separately so <c>StructuredResultProjector</c> can refine the classification.
    /// </summary>
    internal static string ClassifyAndFormat(Exception ex, string toolName)
    {
        ArgumentException.ThrowIfNullOrEmpty(toolName);
        var info = ToolErrorHandler.ClassifyError(ex, toolName);
        return ToolErrorHandler.FormatErrorResponse(info, toolName, ex);
    }

    /// <summary>
    /// Runs <paramref name="action"/> under an ambient gate-metrics scope. On success,
    /// injects <c>_meta</c> into the JSON result. On exception (other than
    /// <see cref="OperationCanceledException"/>, which is rethrown), classifies and
    /// formats the exception into the standard error envelope and injects <c>_meta</c>.
    /// Returns the final JSON string.
    /// </summary>
    public static async Task<string> RunAsync(string toolName, Func<Task<string>> action)
    {
        ArgumentException.ThrowIfNullOrEmpty(toolName);
        ArgumentNullException.ThrowIfNull(action);

        using var scope = AmbientGateMetrics.BeginRequest();
        var stopwatch = Stopwatch.StartNew();

        try
        {
            var result = await action().ConfigureAwait(false);
            stopwatch.Stop();
            RecordElapsed(stopwatch.ElapsedMilliseconds);
            return ToolErrorHandler.InjectMetaIfPossible(result, toolName);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            RecordElapsed(stopwatch.ElapsedMilliseconds);
            var envelope = ClassifyAndFormat(ex, toolName);
            return ToolErrorHandler.InjectMetaIfPossible(envelope, toolName);
        }
    }

    private static void RecordElapsed(long elapsedMs)
    {
        if (AmbientGateMetrics.Current is { } metrics)
        {
            metrics.ElapsedMs = elapsedMs;
        }
    }
}
