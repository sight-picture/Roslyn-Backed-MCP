using RoslynMcp.Core.Models;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// Detects a reload that tolerated a partial load: a project that had documents before an apply
/// comes back without them. A caller that writes and then reloads must not treat "did not throw"
/// as synchronized.
/// </summary>
internal static class WorkspaceProjectLoss
{
    /// <summary>Result text for a forward apply whose files were written but whose reload lost a project.</summary>
    public const string ForwardApplyError =
        "Files were written, but the workspace reload did not load a project that loaded before the apply. "
        + "Fix the project and call workspace_reload, or call revert_last_apply.";

    /// <summary>The baseline to read before the first write: project files that have documents.</summary>
    public static IReadOnlyList<string> LoadedProjectFiles(WorkspaceStatusDto status) =>
        status.Projects
            .Where(project => project.DocumentCount > 0)
            .Select(project => project.FilePath)
            .ToArray();

    /// <summary>
    /// The first project file from the baseline that still exists and has no documents after a reload
    /// that reported a workspace failure; else null. A project already broken at the baseline, removed
    /// from the solution or emptied without a load failure does not count.
    /// </summary>
    public static string? FindLostProject(WorkspaceStatusDto status, IReadOnlyList<string> loadedProjectFiles)
    {
        if (!status.WorkspaceDiagnostics.Any(diagnostic => diagnostic is { Id: "WORKSPACE_FAILURE", Severity: "Error" }))
            return null;

        return loadedProjectFiles.FirstOrDefault(file => File.Exists(file)
            && !status.Projects.Any(project => project.DocumentCount > 0 && FileSystemPath.Comparer.Equals(project.FilePath, file)));
    }
}
