using Microsoft.CodeAnalysis;
using RoslynMcp.Core.Models;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// <c>MSBuildWorkspace.TryApplyChanges</c> ignores an added document's <see cref="TextDocument.FilePath"/>. It
/// writes <c>projectDirectory/Folders/Name</c>, with the extension replaced by the language's source extension,
/// over whatever is there. An added document is safe only when that path is its <see cref="TextDocument.FilePath"/>,
/// the one that is previewed, checked for a collision and snapshotted.
/// </summary>
internal static class WorkspaceWritePath
{
    public const string ApplyRefusal =
        "Cannot apply changes: a new file would also be written to a different path than the one previewed. " +
        "Use a destination that ends in the project's source extension (.cs for C#) and create a new preview.";

    private const string PreviewRefusal =
        "Cannot preview: applying would also write the new file to a different path than the one shown. " +
        "Choose a destination that ends in the project's source extension (.cs for C#) and preview again.";

    public static RefactoringPreviewDto RefusedPreview() =>
        new(string.Empty, "Cannot preview the new file", [], Warnings: null, GuidanceMessage: PreviewRefusal);

    /// <summary>
    /// Whether any added document would be written somewhere other than its file path. A document or project
    /// without a file path is left to the persistence validator, which refuses it.
    /// </summary>
    public static bool AddsDocumentWrittenElsewhere(SolutionChanges changes) =>
        changes.GetProjectChanges().Any(projectChange => projectChange.GetAddedDocuments().Any(id =>
            projectChange.NewProject.GetDocument(id) is { } document && IsWrittenElsewhere(document)));

    private static bool IsWrittenElsewhere(Document document)
    {
        if (string.IsNullOrWhiteSpace(document.FilePath)
            || Path.GetDirectoryName(document.Project.FilePath) is not { Length: > 0 } projectDirectory)
        {
            return false;
        }

        var extension = document.Project.Language == LanguageNames.VisualBasic ? ".vb" : ".cs";
        var written = Path.GetFullPath(Path.Combine(
            [projectDirectory, .. document.Folders, Path.ChangeExtension(document.Name, extension)]));
        return !FileSystemPath.Comparer.Equals(written, Path.GetFullPath(document.FilePath));
    }
}
