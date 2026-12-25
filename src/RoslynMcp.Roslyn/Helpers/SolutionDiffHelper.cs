using Microsoft.CodeAnalysis;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Services;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// Computes unified diffs between two Roslyn <see cref="Solution"/> snapshots.
/// </summary>
internal static class SolutionDiffHelper
{
    /// <summary>
    /// Item #4 — sentinel FilePath used on a synthetic FileChangeDto to name the files omitted by
    /// the per-solution 64 KB cap. PreviewStore tags a preview as truncated when this sentinel or a
    /// <see cref="FileChangeDto.IsTruncated"/> entry is present, and the apply path then refuses
    /// to proceed without an explicit <c>force</c> flag.
    /// </summary>
    public const string TruncatedSentinelFilePath = "<truncated>";

    /// <summary>
    /// FLAG-6A: Maximum total characters across all generated FileChangeDtos. When exceeded,
    /// the remaining file diffs are omitted and a summary file change is appended naming them.
    /// Protects MCP clients from runaway preview output budgets.
    /// </summary>
    public const int DefaultMaxTotalChars = 64 * 1024;

    /// <summary>
    /// <see cref="RenderReview"/> omission budget that keeps every file: a file past the review
    /// budget is shown cut, never dropped.
    /// </summary>
    internal const int NoOmission = int.MaxValue;

    /// <summary>
    /// Returns one <see cref="FileChangeDto"/> per changed physical path (or per DocumentId
    /// when no path is mapped) between
    /// <paramref name="oldSolution"/> and <paramref name="newSolution"/>,
    /// including added and removed documents.
    /// </summary>
    /// <param name="oldSolution">The baseline solution snapshot.</param>
    /// <param name="newSolution">The modified solution snapshot to compare against.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyList<FileChangeDto>> ComputeChangesAsync(
        Solution oldSolution,
        Solution newSolution,
        CancellationToken ct)
    {
        var candidates = new List<(string FilePath, string Identity, string Before, string After)>();
        var solutionChanges = newSolution.GetChanges(oldSolution);

        void AddCandidate(string filePath, string identity, string before, string after) =>
            candidates.Add((filePath, identity, before, after));

        foreach (var projectChange in solutionChanges.GetProjectChanges())
        {
            foreach (var docId in projectChange.GetChangedDocuments())
            {
                var oldDoc = oldSolution.GetDocument(docId);
                var newDoc = newSolution.GetDocument(docId);
                if (oldDoc is null || newDoc is null)
                {
                    continue;
                }

                var oldText = (await oldDoc.GetTextAsync(ct).ConfigureAwait(false)).ToString();
                var newText = (await newDoc.GetTextAsync(ct).ConfigureAwait(false)).ToString();
                if (oldText == newText)
                {
                    continue;
                }

                var filePath = oldDoc.FilePath ?? newDoc.FilePath ?? oldDoc.Name;
                AddCandidate(filePath, oldDoc.FilePath ?? newDoc.FilePath ?? "\0document:" + docId, oldText, newText);
            }

            foreach (var docId in projectChange.GetAddedDocuments())
            {
                var newDoc = newSolution.GetDocument(docId);
                if (newDoc is null)
                {
                    continue;
                }

                var newText = (await newDoc.GetTextAsync(ct).ConfigureAwait(false)).ToString();
                var filePath = newDoc.FilePath ?? newDoc.Name;
                AddCandidate(filePath, newDoc.FilePath ?? "\0document:" + docId, string.Empty, newText);
            }

            foreach (var docId in projectChange.GetRemovedDocuments())
            {
                var oldDoc = oldSolution.GetDocument(docId);
                if (oldDoc is null)
                {
                    continue;
                }

                var oldText = (await oldDoc.GetTextAsync(ct).ConfigureAwait(false)).ToString();
                var filePath = oldDoc.FilePath ?? oldDoc.Name;
                AddCandidate(filePath, oldDoc.FilePath ?? "\0document:" + docId, oldText, string.Empty);
            }
        }

        foreach (var mutation in await ProjectReferenceMutationRenderer.PlanAsync(oldSolution, newSolution, ct).ConfigureAwait(false))
        {
            var before = CsprojSemanticEquality.CreateSnapshot(mutation.Original).Content;
            var after = CsprojSemanticEquality.CreateSnapshot(mutation.Modified).Content;
            AddCandidate(mutation.Path, mutation.Path, before, after);
        }

        // A linked physical file may have several DocumentIds. Reconcile its diffs before charging the
        // output budget, or duplicate views can manufacture a truncated preview and a force-only apply.
        var files = new List<(string FilePath, string Before, string After)>();
        foreach (var group in candidates.GroupBy(candidate => candidate.Identity, FileSystemPath.Comparer))
        {
            var distinctEdits = group.Select(candidate => (candidate.Before, candidate.After))
                .Distinct().Take(2).ToArray();
            if (distinctEdits.Length > 1)
                throw new PublicInvalidOperationException($"Linked C# documents at '{Path.GetFileName(group.First().FilePath)}' have divergent preview diffs.");
            var candidate = group.First();
            // Keep no-op edits out of solution previews (including an added empty document).
            if (candidate.Before == candidate.After) continue;
            files.Add((candidate.FilePath, candidate.Before, candidate.After));
        }

        return RenderReview(files, DefaultMaxTotalChars);
    }

    /// <summary>
    /// Renders the review of a set of file edits. Files are first rendered at the per-file cap of
    /// <see cref="DiffGenerator.DefaultMaxDiffChars"/>, and a file that would take the total past
    /// <paramref name="omissionBudget"/> is omitted and named by a sentinel entry. A cut file is then
    /// shown up to <see cref="DefaultMaxTotalChars"/> when that fits beside the others, so a longer
    /// rendering never omits a file and never enlarges a review already past that budget. A file
    /// still cut keeps its entry, flagged <see cref="FileChangeDto.IsTruncated"/>. Identical edits are
    /// listed once; a file with equal texts keeps an entry with an empty diff.
    /// </summary>
    internal static IReadOnlyList<FileChangeDto> RenderReview(
        IReadOnlyList<(string FilePath, string Before, string After)> files, int omissionBudget)
    {
        var changes = new List<FileChangeDto>();
        var cut = new List<(int Index, string Before, string After)>();
        var totalChars = 0;
        var truncatedFiles = new List<string>();
        // Linked owners can report one physical edit once per DocumentId.
        foreach (var (filePath, before, after) in files.Distinct())
        {
            var (diff, isTruncated) = DiffGenerator.RenderUnifiedDiff(before, after, filePath);
            if (totalChars + diff.Length > omissionBudget)
            {
                truncatedFiles.Add(filePath);
                continue;
            }
            if (isTruncated)
                cut.Add((changes.Count, before, after));
            changes.Add(new FileChangeDto(filePath, diff) { IsTruncated = isTruncated });
            totalChars += diff.Length;
        }

        foreach (var (index, before, after) in cut)
        {
            var shown = changes[index];
            var (diff, isTruncated) = DiffGenerator.RenderUnifiedDiff(before, after, shown.FilePath, DefaultMaxTotalChars);
            // A cut rendering is its cap plus marker lines; charge the cap so one large file fits.
            var upgradedTotal = totalChars - shown.UnifiedDiff.Length + Math.Min(diff.Length, DefaultMaxTotalChars);
            if (upgradedTotal > DefaultMaxTotalChars) continue;
            changes[index] = new FileChangeDto(shown.FilePath, diff) { IsTruncated = isTruncated };
            totalChars = upgradedTotal;
        }

        if (truncatedFiles.Count > 0)
        {
            // move-file-preview-large-diff-truncation: surface the list of affected file paths
            // prominently so the caller can re-read them individually (or rerun with a narrower
            // scope) without guessing which files were dropped. NetworkDocumentation audit §15.
            var fileList = string.Join(", ", truncatedFiles.Take(10));
            if (truncatedFiles.Count > 10)
            {
                fileList += $", … ({truncatedFiles.Count - 10} more)";
            }
            changes.Add(new FileChangeDto(
                TruncatedSentinelFilePath,
                $"# FLAG-6A: solution diff exceeded {omissionBudget} characters total. " +
                $"{changes.Count} file diff(s) returned, {truncatedFiles.Count} omitted. " +
                $"Omitted file(s): {fileList}. " +
                "Re-run with narrower scope or read the listed files directly with the Read tool."));
        }

        return changes;
    }
}
