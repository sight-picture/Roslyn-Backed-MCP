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
    /// would give them (<see cref="TransitiveReferenceProjection"/>). <paramref name="pending"/>,
    /// which is what gets stored and written to the project files, is left alone.
    /// </summary>
    public static async Task ValidateAsync(Solution baseline, Solution pending, CancellationToken ct)
    {
        var verification = TransitiveReferenceProjection.Apply(baseline, pending, ct);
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
}
