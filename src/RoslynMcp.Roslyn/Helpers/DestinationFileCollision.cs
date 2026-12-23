using Microsoft.CodeAnalysis;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Services;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// Detects preview destinations that already hold a workspace document or an on-disk file,
/// preventing silent overwrites or duplicate documents when a preview token is redeemed.
/// </summary>
internal static class DestinationFileCollision
{
    public static void ThrowIfOccupied(Solution solution, string filePath, string errorMessage)
    {
        if (IsOccupied(solution, filePath))
        {
            throw new PublicInvalidOperationException(errorMessage);
        }
    }

    /// <summary>
    /// <see cref="IsOccupied"/> for a caller-chosen destination on a stable preview: a path outside
    /// the sanctioned roots is not probed, so the response cannot reveal whether it exists. Skipping
    /// writes nothing: apply revalidates the write set and refuses an occupied destination.
    /// </summary>
    internal static async Task<bool> IsOccupiedWithinRootsAsync(
        SanctionedPathValidator validatePath, string workspaceId, Solution solution, string path, CancellationToken ct) =>
        await validatePath.TryResolveAllowedAsync(workspaceId, path, ct).ConfigureAwait(false) is not null &&
        IsOccupied(solution, path);

    public static bool IsOccupied(Solution solution, string filePath) =>
        IsOccupiedAfterRemovals(solution, filePath, new HashSet<DocumentId>());

    /// <summary>
    /// As <see cref="IsOccupied"/> for a change set that also removes documents: a removed document
    /// frees its own path, so remove-and-add of one file is a replacement. A surviving document at
    /// that path (for example a linked owner) still occupies it.
    /// </summary>
    public static bool IsOccupiedAfterRemovals(
        Solution solution, string filePath, IReadOnlySet<DocumentId> removedDocuments)
    {
        var fullPath = Path.GetFullPath(filePath);
        var freed = false;
        foreach (var document in solution.Projects.SelectMany(project => project.Documents))
        {
            if (string.IsNullOrWhiteSpace(document.FilePath)
                || !FileSystemPath.Comparer.Equals(Path.GetFullPath(document.FilePath), fullPath))
            {
                continue;
            }

            if (!removedDocuments.Contains(document.Id))
            {
                return true;
            }

            freed = true;
        }

        return !freed && File.Exists(fullPath);
    }
}
