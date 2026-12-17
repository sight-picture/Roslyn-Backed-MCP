using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Roslyn.Services;

/// <summary>Materializes one physical C# edit in every project that links the file.</summary>
internal static class InterfaceLinkedDocumentReconciler
{
    /// <summary>What a caller of the same-project route can change when the copies of a file were edited differently.</summary>
    internal const string StandaloneRemedy =
        "Preview with replaceUsages=false, or choose a different interface name, before previewing again.";

    /// <summary>What a caller of a cross-project route can change (those routes have no replaceUsages).</summary>
    internal const string CrossProjectRemedy =
        "Choose a different interface name, or unlink the file from one of the projects, before previewing again.";

    internal static ProjectId ResolveGeneratedInterfaceProjectId(Solution baseline, Solution pending, string interfaceName)
    {
        var documents = pending.GetChanges(baseline).GetProjectChanges()
            .SelectMany(change => change.GetAddedDocuments())
            .Select(pending.GetDocument)
            .Where(document => document?.Name == interfaceName + ".cs")
            .ToArray();
        if (documents.Length == 0 ||
            documents.Skip(1).Any(document => !CrossProjectRefactoringService.SameProjectFile(document!.Project, documents[0]!.Project)))
        {
            throw InvalidOperationErrors.Internal($"Generated interface '{interfaceName}' has no unique project identity.");
        }

        return documents[0]!.Project.Id;
    }

    /// <summary>
    /// Reconciles only the files a route edited after <paramref name="afterRepin"/> (the source type's base list, the documents
    /// a usage, constructor or registration rewrite changed). A document the re-pin edited in every linked copy is already
    /// consistent, and reconciling it would only add a project reference its text does not need. A copy still holding its
    /// <paramref name="afterRepin"/> text carries at most the re-pin, which every copy edited afterwards already contains, so
    /// the later-edited copies decide the final text. <paramref name="remedy"/> is what the caller can change when those
    /// were edited differently.
    /// </summary>
    internal static async Task<Solution> ReconcileLinkedCopiesAsync(
        Solution baseline, Solution afterRepin, Solution pending, ProjectId interfaceProjectId, string remedy, CancellationToken ct)
    {
        var paths = pending.GetChanges(afterRepin).GetProjectChanges().SelectMany(change => change.GetChangedDocuments())
            .Select(id => pending.GetDocument(id)?.FilePath)
            .Where(path => !string.IsNullOrWhiteSpace(path)).ToHashSet(FileSystemPath.Comparer);
        var changedIds = pending.GetChanges(baseline).GetProjectChanges()
            .SelectMany(change => change.GetChangedDocuments().Concat(change.GetAddedDocuments()))
            .ToHashSet();
        var groups = pending.Projects.SelectMany(project => project.Documents)
            .Where(document => !string.IsNullOrWhiteSpace(document.FilePath))
            .GroupBy(document => document.FilePath!, FileSystemPath.Comparer)
            .Where(group => paths.Contains(group.Key));
        foreach (var group in groups)
            pending = await ReconcileGroupAsync(baseline, afterRepin, pending, group.Key, group.ToArray(), changedIds, interfaceProjectId, remedy, ct).ConfigureAwait(false);

        return pending;
    }

    private static async Task<Solution> ReconcileGroupAsync(
        Solution baseline, Solution afterRepin, Solution pending, string path, Document[] linked, HashSet<DocumentId> changedIds,
        ProjectId interfaceProjectId, string remedy, CancellationToken ct)
    {
        if (linked.Length < 2 || !linked.Any(document => changedIds.Contains(document.Id))) return pending;

        var originals = linked.Select(document => baseline.GetDocument(document.Id))
            .Where(document => document is not null).ToArray();
        var originalTexts = await Task.WhenAll(originals.Select(document => document!.GetTextAsync(ct))).ConfigureAwait(false);
        if (originalTexts.Select(text => text.ToString()).Distinct(StringComparer.Ordinal).Skip(1).Any())
        {
            throw new PublicInvalidOperationException(
                $"Linked C# documents at '{path}' have different content in different projects, so the preview cannot write one final " +
                "text to the shared file; reload the workspace, or unlink the file from one of the projects, and retry.");
        }

        var editedSince = new List<SourceText>();
        var carriedOnly = new List<SourceText>();
        foreach (var document in linked.Where(document => changedIds.Contains(document.Id)))
        {
            var text = await document.GetTextAsync(ct).ConfigureAwait(false);
            var earlier = afterRepin.GetDocument(document.Id) is { } previous
                ? await previous.GetTextAsync(ct).ConfigureAwait(false)
                : null;
            (earlier is not null && text.ContentEquals(earlier) ? carriedOnly : editedSince).Add(text);
        }

        // A file reaches here with no text edited since the re-pin when only its syntax annotations changed.
        var candidates = editedSince.Count > 0 ? editedSince : carriedOnly;
        if (candidates.Select(text => text.ToString()).Distinct(StringComparer.Ordinal).Skip(1).Any())
        {
            throw new PublicInvalidOperationException(
                $"Linked C# documents at '{path}' were changed in different ways in different projects, so one final text cannot be " +
                $"written to the shared file. {remedy}");
        }

        var interfaceProject = pending.GetProject(interfaceProjectId)
            ?? throw InvalidOperationErrors.Internal("Generated interface project is unavailable.");
        foreach (var document in linked)
        {
            pending = pending.WithDocumentText(document.Id, candidates[0]);
            if (!CrossProjectRefactoringService.SameProjectFile(document.Project, interfaceProject))
            {
                var compatibleHead = CrossProjectRefactoringService.CompatibleHead(document.Project, interfaceProject);
                pending = CrossProjectRefactoringService.EnsureProjectReference(pending, document.Project.Id, compatibleHead);
            }
        }

        return pending;
    }
}
