using Microsoft.CodeAnalysis;
using RoslynMcp.Core.Services;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// Refuses preview destinations that already hold a workspace document or an on-disk file,
/// preventing silent overwrites or duplicate documents when a preview token is redeemed.
/// </summary>
internal static class DestinationFileCollision
{
    public static void ThrowIfOccupied(Solution solution, string filePath, string errorMessage)
    {
        var fullPath = Path.GetFullPath(filePath);
        var inWorkspace = solution.Projects
            .SelectMany(project => project.Documents)
            .Any(document => document.FilePath is not null
                && FileSystemPath.Comparer.Equals(Path.GetFullPath(document.FilePath), fullPath));

        if (inWorkspace || File.Exists(fullPath))
        {
            throw new PublicInvalidOperationException(errorMessage);
        }
    }
}
