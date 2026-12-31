using Microsoft.CodeAnalysis;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// Code that a preview moves into a new file must stay in every compilation that had it: each project head that
/// compiles the source file must also compile the new files after apply, or the preview is refused.
/// </summary>
internal static class NewDocumentCompileCoverage
{
    /// <summary>
    /// The refusal to return when a head that compiles <paramref name="sourceFilePath"/> would not compile every
    /// one of <paramref name="newFilePaths"/>, otherwise <see langword="null"/>.
    /// </summary>
    /// <param name="solutionWriterProjectPath">
    /// The project the new documents are added to, when apply goes through the solution writer: it writes a
    /// <c>Compile</c> item for a project without default items. <see langword="null"/> when apply writes files only.
    /// </param>
    /// <param name="referenceCovers">
    /// For a new file that declares only a new type: a head that references <c>ProjectPath</c> in
    /// <c>Pending</c> binds that type through the reference and need not compile the file itself.
    /// </param>
    public static RefactoringPreviewDto? Refusal(
        IWorkspaceManager workspace,
        string workspaceId,
        Solution baseline,
        string sourceFilePath,
        IReadOnlyList<string> newFilePaths,
        string? solutionWriterProjectPath,
        CancellationToken ct,
        (Solution Pending, string ProjectPath)? referenceCovers = null)
    {
        var writerAddsItems = solutionWriterProjectPath is not null
            && !ProjectMetadataParser.IsSdkStyleWithDefaultCompileItems(solutionWriterProjectPath);
        var uncovered = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var documentId in baseline.GetDocumentIdsWithFilePath(sourceFilePath))
        {
            ct.ThrowIfCancellationRequested();
            // The path lookup also answers for additional and analyzer-config files, which compile nothing.
            if (baseline.GetDocument(documentId)?.Project is not { } head)
            {
                continue;
            }

            // A project without a file on disk has no items to evaluate.
            if (head.FilePath is not { } projectPath || !File.Exists(projectPath))
            {
                continue;
            }

            if (writerAddsItems && FileSystemPath.Comparer.Equals(projectPath, solutionWriterProjectPath))
            {
                continue;
            }

            if (referenceCovers is { } reference && References(reference.Pending, head.Id, reference.ProjectPath))
            {
                continue;
            }

            var context = CentralPackagePolicy.ResolveContext(workspace, workspaceId, head);
            if (!MsBuildMetadataHelper.CompileItemsWouldInclude(projectPath, context.EffectiveGlobalProperties, sourceFilePath, newFilePaths))
            {
                uncovered.Add(head.Name);
            }
        }

        if (uncovered.Count == 0)
        {
            return null;
        }

        return new RefactoringPreviewDto(string.Empty, "Cannot preview the new file", [], Warnings: null,
            GuidanceMessage: "Cannot preview: the new file would not be compiled by every project that compiles the " +
                $"source file ({string.Join(", ", uncovered)}), so code would drop out of those builds. Include the " +
                "destination through a Compile wildcard those projects evaluate, or choose a destination they all " +
                "compile, then preview again.");
    }

    private static bool References(Solution solution, ProjectId head, string projectPath) =>
        solution.GetProject(head)?.ProjectReferences.Any(reference =>
            solution.GetProject(reference.ProjectId)?.FilePath is { } target
            && FileSystemPath.Comparer.Equals(target, projectPath)) == true;
}
