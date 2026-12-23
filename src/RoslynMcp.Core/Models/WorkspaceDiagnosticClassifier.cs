namespace RoslynMcp.Core.Models;

/// <summary>
/// Canonical classification for diagnostics that signal a required build or package restore.
/// </summary>
public static class WorkspaceDiagnosticClassifier
{
    private const string UnresolvedAnalyzerDiagnosticId = "WORKSPACE_UNRESOLVED_ANALYZER";

    public static bool IsBuildRequired(DiagnosticDto diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        return string.Equals(
            diagnostic.Id,
            UnresolvedAnalyzerDiagnosticId,
            StringComparison.OrdinalIgnoreCase);
    }

    public static bool HasBuildRequired(IEnumerable<DiagnosticDto> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        return diagnostics.Any(IsBuildRequired);
    }

    /// <summary>
    /// True for an <c>Error</c> diagnostic whose id or message indicates missing restore assets.
    /// Warning and Info diagnostics are never restore-failure signals.
    /// </summary>
    public static bool IsRestoreFailureSignal(DiagnosticDto diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        if (!string.Equals(diagnostic.Severity, "Error", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(diagnostic.Id, "CS0234", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var message = diagnostic.Message;
        return message is not null &&
               (message.Contains("could not be found", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("does not exist in the namespace", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("could not load file or assembly", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>True when at least three diagnostics are restore-failure signals.</summary>
    public static bool HasRestoreRequired(IEnumerable<DiagnosticDto> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        return diagnostics.Count(IsRestoreFailureSignal) >= 3;
    }
}
