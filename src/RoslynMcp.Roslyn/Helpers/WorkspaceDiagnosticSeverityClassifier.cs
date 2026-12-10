using Microsoft.CodeAnalysis;
using RoslynMcp.Core.Services;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// Classifies <see cref="WorkspaceDiagnostic"/> entries into a normalized severity string
/// at the point of ingress (the workspace failure handler) so every reader — `workspace_load`,
/// `workspace_status`, `roslyn://workspaces`, and `project_diagnostics` — sees the same
/// severity for the same diagnostic. Previously the normalization was applied only inside
/// `DiagnosticService.GetDiagnosticsAsync`, so other readers leaked the raw `Error` severity
/// for informational SDK messages such as the missing-Git-repository warning.
/// </summary>
public static class WorkspaceDiagnosticSeverityClassifier
{
    /// <summary>
    /// Returns the canonical severity string ("Error", "Warning") for a Roslyn workspace
    /// diagnostic. Failures are normally `Error`, but a small allowlist of known
    /// informational SDK messages is downgraded to `Warning`.
    /// </summary>
    public static string Classify(WorkspaceDiagnosticKind kind, string message)
    {
        var raw = kind == WorkspaceDiagnosticKind.Failure ? "Error" : "Warning";
        if (raw == "Error" && IsInformationalWorkspaceFailureMessage(message))
        {
            return "Warning";
        }

        return raw;
    }

    /// <summary>
    /// Returns true if the message matches a known informational SDK pattern that
    /// MSBuildWorkspace surfaces as a failure but should not gate-fail callers.
    /// </summary>
    public static bool IsInformationalWorkspaceFailureMessage(string message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return false;
        }

        if (IsKnownSdkWarning(message))
        {
            return true;
        }

        // VS-MSBuild-only failure indicators: COM references and .NET Framework-only MSBuild
        // tasks that the .NET Core MSBuild bundled with this server cannot resolve. Downgrade
        // to Warning so partial-load UX surfaces a concrete remediation hint instead of
        // gating callers with raw WORKSPACE_FAILURE errors that suggest `dotnet restore`.
        // See `workspace-toolchain-status-preflight` (BioRemote 2026-05).
        if (IsVsMsbuildRequiredMessage(message))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Recognizes actual SDK task warnings that MSBuildWorkspace reports as Failure. Unlike
    /// presentation-only VS toolchain downgrades, these do not indicate a failed native load.
    /// Match complete diagnostic bodies so project paths and task-error fragments cannot
    /// turn a real failure into a warning. NuGet restore warnings are not matched by text:
    /// see <see cref="RestoreWarningDiagnostics"/>.
    /// </summary>
    internal static bool IsKnownSdkWarning(string message)
    {
        if (string.IsNullOrEmpty(message) || message.Contains('\r') || message.Contains('\n'))
            return false;

        const string wrapper = "Msbuild failed when processing the file '";
        const string delimiter = "' with message: ";
        if (message.StartsWith(wrapper, StringComparison.Ordinal))
        {
            var separator = message.LastIndexOf(delimiter, StringComparison.Ordinal);
            if (separator < wrapper.Length) return false;
            message = message[(separator + delimiter.Length)..];
        }

        // Microsoft.Build.Tasks.Git.LocateRepository logs this as a warning when a
        // detached source copy has no repository; Git read/task failures remain errors.
        const string missingRepository = "Unable to locate repository with working directory that contains directory '";
        return message.StartsWith(missingRepository, StringComparison.Ordinal)
            && message.EndsWith("'.", StringComparison.Ordinal)
            && message.Length > missingRepository.Length + 2;
    }

    /// <summary>Delegates VS-MSBuild detection to the shared Core policy.</summary>
    public static bool IsVsMsbuildRequiredMessage(string message) =>
        WorkspaceToolchainClassifier.IsVsMsbuildRequiredMessage(message);
}
