using Microsoft.CodeAnalysis;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// Picks the <c>compile_check</c> project scope for verifying a change to source files.
/// </summary>
internal static class VerifyProjectScope
{
    /// <summary>
    /// Returns the name of the one project the change can affect, or <see langword="null"/> (compile
    /// every project) when it can affect none or several. Affected projects are
    /// <paramref name="seedProjects"/>, every project sharing one of
    /// <paramref name="changedFilePaths"/>, and everything that transitively depends on those, in
    /// any of <paramref name="solutions"/>.
    /// </summary>
    public static string? ResolveSingleProject(
        IReadOnlyList<Solution> solutions,
        IEnumerable<ProjectId> seedProjects,
        IEnumerable<string?> changedFilePaths)
    {
        var affectedProjectIds = new HashSet<ProjectId>(seedProjects);
        var changedPaths = new HashSet<string>(FileSystemPath.Comparer);
        foreach (var filePath in changedFilePaths)
        {
            if (!string.IsNullOrWhiteSpace(filePath))
            {
                changedPaths.Add(PhysicalPathResolver.Resolve(filePath));
            }
        }

        if (changedPaths.Count > 0)
        {
            foreach (var solution in solutions)
            {
                AddLinkedOwnerProjects(solution, changedPaths, affectedProjectIds);
            }
        }

        var owners = affectedProjectIds.ToList();
        foreach (var solution in solutions)
        {
            AddDependentProjects(solution, owners, affectedProjectIds);
        }

        if (affectedProjectIds.Count != 1)
        {
            return null;
        }

        var singleProjectId = affectedProjectIds.First();
        return solutions.Select(solution => solution.GetProject(singleProjectId)?.Name)
            .FirstOrDefault(name => name is not null);
    }

    private static void AddLinkedOwnerProjects(
        Solution solution,
        HashSet<string> changedPaths,
        HashSet<ProjectId> affectedProjectIds)
    {
        foreach (var project in solution.Projects)
        {
            if (affectedProjectIds.Contains(project.Id))
            {
                continue;
            }

            if (project.Documents.Any(doc =>
                !string.IsNullOrWhiteSpace(doc.FilePath)
                && changedPaths.Contains(PhysicalPathResolver.Resolve(doc.FilePath))))
            {
                affectedProjectIds.Add(project.Id);
            }
        }
    }

    private static void AddDependentProjects(
        Solution solution,
        IReadOnlyCollection<ProjectId> seedProjects,
        HashSet<ProjectId> affectedProjectIds)
    {
        var graph = solution.GetProjectDependencyGraph();
        foreach (var projectId in seedProjects)
        {
            if (solution.GetProject(projectId) is not null)
            {
                affectedProjectIds.UnionWith(graph.GetProjectsThatTransitivelyDependOnThisProject(projectId));
            }
        }
    }
}
