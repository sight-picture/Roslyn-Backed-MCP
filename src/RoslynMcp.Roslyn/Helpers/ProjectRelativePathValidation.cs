using RoslynMcp.Core.Services;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// Validates caller-supplied folder segments and resolved output paths so a generated
/// document can never land outside its target project's directory. Two failure classes
/// are guarded: (1) hostile segments — rooted paths (<c>C:/evil</c>, <c>\\host\share</c>),
/// traversal (<c>..</c>), separators, and invalid file-name characters — which
/// <see cref="Path.Combine(string[])"/> would otherwise honor by discarding every
/// preceding segment or walking out of the root; and (2) any combined result whose
/// canonical form does not sit strictly under the canonical project root.
///
/// Mirrors the refusal-helper pattern of <see cref="IdentifierValidation"/>: static
/// class, throwing checks. The refusals are public, so they identify the offending input by
/// label and segment number and never publish its text or a resolved path. Deliberately does
/// NOT use <c>StartsWith(root)</c> for the containment check — that admits
/// sibling-prefix escapes (<c>C:/Proj</c> vs <c>C:/Proj2</c>); it uses
/// <see cref="Path.GetRelativePath(string, string)"/> and refuses any leading
/// <c>..</c> segment instead.
/// </summary>
internal static class ProjectRelativePathValidation
{
    private static readonly char[] Separators = ['/', '\\'];

    /// <summary>
    /// Throws <see cref="PublicInvalidOperationException"/> when any segment is empty or
    /// whitespace, is <c>.</c> or <c>..</c>, contains a directory separator, is a
    /// rooted path, or contains a character invalid in file names on this platform.
    /// </summary>
    /// <param name="segments">Folder segments that will each become one directory level.</param>
    /// <param name="parameterLabel">Human-readable label for the offending parameter (e.g. "dtoFolders").</param>
    public static void ValidateFolderSegments(IReadOnlyList<string> segments, string parameterLabel)
    {
        for (var index = 0; index < segments.Count; index++)
        {
            var segment = segments[index];
            var position = $"{parameterLabel} segment {index + 1}";
            if (string.IsNullOrWhiteSpace(segment))
                throw new PublicInvalidOperationException(
                    $"{position} is an empty or whitespace path segment " +
                    "(check for doubled, leading, or trailing separators).");

            if (segment is "." or "..")
                throw new PublicInvalidOperationException(
                    $"{position} is a relative directory reference ('.' or '..'); " +
                    "folder segments must name directories inside the target project.");

            if (segment.IndexOfAny(Separators) >= 0)
                throw new PublicInvalidOperationException(
                    $"{position} contains a directory separator; supply one folder name per segment.");

            if (Path.IsPathRooted(segment))
                throw new PublicInvalidOperationException(
                    $"{position} is a rooted path; " +
                    "folder segments must be relative directory names inside the target project.");

            if (segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new PublicInvalidOperationException(
                    $"{position} contains an invalid file-name character.");
        }
    }

    /// <summary>
    /// Canonicalizes both paths and throws <see cref="PublicInvalidOperationException"/> unless
    /// <paramref name="candidatePath"/> sits strictly under <paramref name="rootDirectory"/>.
    /// Returns the canonical candidate path on success.
    /// </summary>
    /// <param name="rootDirectory">The directory the candidate must live under.</param>
    /// <param name="candidatePath">The path to check.</param>
    /// <param name="parameterLabel">Human-readable label for the offending parameter (e.g. "dtoFolders").</param>
    public static string EnsureDescendantOfRoot(string rootDirectory, string candidatePath, string parameterLabel)
    {
        var fullRoot = Path.GetFullPath(rootDirectory);
        var fullCandidate = Path.GetFullPath(candidatePath);
        if (!FileSystemPath.IsStrictDescendant(fullRoot, fullCandidate))
            throw new PublicInvalidOperationException(
                $"{parameterLabel} resolves to a path outside the target project directory.");
        return fullCandidate;
    }
}
