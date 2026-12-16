using Microsoft.CodeAnalysis;
using RoslynMcp.Core.Services;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>Refuses a move-type preview whose pending solution has compiler errors the baseline did not have.</summary>
internal static class MovedTypeProjectionGate
{
    private const string Remedy =
        "Preview with preserveNamespace=true and omit targetNamespace, or move or reference the dependency, then preview again.";

    /// <summary>
    /// Compiles every project the move changes, and every dependent, with the transitive project references a build
    /// would give them. Those extra references exist only in the verification solution; <paramref name="pending"/>,
    /// which is what gets stored and written to the project files, is left alone.
    /// </summary>
    public static async Task ValidateAsync(Solution baseline, Solution pending, CancellationToken ct)
    {
        var verification = WithTransitiveReferences(baseline, pending);
        var changed = verification.GetChanges(baseline).GetProjectChanges()
            .Select(change => change.NewProject.Id).ToHashSet();
        var introduced = await PreviewCompilationDelta.IntroducedErrorsAsync(
            baseline, verification, changed, PreviewCompilationDelta.DocumentKey, ct).ConfigureAwait(false);
        if (introduced.Count == 0)
            return;

        var projects = introduced.GroupBy(error => error.ProjectName, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group =>
            {
                var files = group.Select(error => Path.GetFileName(error.Diagnostic.Location.SourceTree?.FilePath))
                    .Where(name => !string.IsNullOrEmpty(name))
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
                var ids = InterfaceNullableProjection.FormatIds(group.Select(error => error.Diagnostic));
                return $"{group.Key} ({string.Join(", ", files)}: {ids})";
            });
        throw new PublicInvalidOperationException(
            $"Moving the type would introduce compiler errors: {string.Join("; ", projects)}. {Remedy}");
    }

    /// <summary>
    /// The compilation head of <paramref name="head"/>'s project file that <paramref name="project"/> already references, if any.
    /// </summary>
    public static ProjectId? ReferencedHead(Project project, Project head) =>
        project.ProjectReferences.Select(reference => reference.ProjectId).FirstOrDefault(id =>
            id == head.Id || head.FilePath is not null && project.Solution.GetProject(id) is { } referenced &&
            FileSystemPath.Comparer.Equals(referenced.FilePath, head.FilePath));

    /// <summary>
    /// A loaded workspace carries MSBuild's transitive project references as direct ones; an added reference does
    /// not. Every project that gains an edge, and every project that depends on it, gets the added project's closure.
    /// </summary>
    private static Solution WithTransitiveReferences(Solution baseline, Solution pending)
    {
        var graph = baseline.GetProjectDependencyGraph();
        var edges = pending.GetChanges(baseline).GetProjectChanges()
            .SelectMany(change => change.GetAddedProjectReferences()
                .Select(reference => (From: change.ProjectId, To: reference.ProjectId)))
            .ToArray();

        var verification = pending;
        foreach (var (from, to) in edges)
        {
            var closure = new List<ProjectId> { to };
            for (var index = 0; index < closure.Count; index++)
            {
                closure.AddRange(pending.GetProject(closure[index])!.ProjectReferences
                    .Select(reference => reference.ProjectId)
                    .Where(id => pending.GetProject(id) is not null && !closure.Contains(id)));
            }

            foreach (var recipientId in graph.GetProjectsThatTransitivelyDependOnThisProject(from).Append(from))
            {
                foreach (var dependencyId in closure)
                {
                    var recipient = verification.GetProject(recipientId)!;
                    var dependency = verification.GetProject(dependencyId)!;
                    if (recipientId != dependencyId && ReferencedHead(recipient, dependency) is null &&
                        !ProjectGraphHelpers.WouldCreateProjectReferenceCycle(recipient, dependency))
                    {
                        verification = verification.AddProjectReference(recipientId, new ProjectReference(dependencyId));
                    }
                }
            }
        }

        return verification;
    }
}
