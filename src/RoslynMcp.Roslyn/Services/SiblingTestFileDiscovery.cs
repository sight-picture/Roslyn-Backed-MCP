namespace RoslynMcp.Roslyn.Services;

/// <summary>
/// A sibling fixture the caller's roots allow. <paramref name="Path"/> is the enumerated path, used
/// for compilation-tree matching and output; <paramref name="ReadPath"/> is its canonical form, used
/// only to read.
/// </summary>
internal sealed record SiblingTestFile(string Path, string ReadPath);

internal sealed record SiblingTestFiles(IReadOnlyList<SiblingTestFile> Allowed, bool AnySkipped)
{
    public const string SkippedWarning =
        "One or more sibling test files are outside the configured roots and were not read.";
}

/// <summary>The one enumeration of <c>*Tests.cs</c> siblings shared by the test scaffolders.</summary>
internal static class SiblingTestFileDiscovery
{
    /// <summary>
    /// Returns the siblings under <paramref name="projectDirectory"/>, newest first, excluding the
    /// destination and <c>obj</c>/<c>bin</c>. Each candidate is validated before it is stat-ed or read.
    /// </summary>
    public static async Task<SiblingTestFiles> FindAsync(
        SanctionedPathValidator validatePath,
        string workspaceId,
        string projectDirectory,
        string destinationFilePath,
        CancellationToken ct)
    {
        if (!Directory.Exists(projectDirectory))
            return new SiblingTestFiles([], AnySkipped: false);

        var destinationNormalized = Path.GetFullPath(destinationFilePath);
        var allowed = new List<(SiblingTestFile File, DateTime LastWriteTimeUtc)>();
        var anySkipped = false;
        foreach (var candidate in Directory.EnumerateFiles(projectDirectory, "*Tests.cs", SearchOption.AllDirectories))
        {
            var normalized = Path.GetFullPath(candidate);
            if (string.Equals(normalized, destinationNormalized, StringComparison.OrdinalIgnoreCase))
                continue;
            var relative = Path.GetRelativePath(projectDirectory, normalized);
            if (relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(segment => string.Equals(segment, "obj", StringComparison.OrdinalIgnoreCase)
                             || string.Equals(segment, "bin", StringComparison.OrdinalIgnoreCase)))
                continue;

            var readPath = await validatePath.TryResolveAllowedAsync(workspaceId, normalized, ct).ConfigureAwait(false);
            if (readPath is null)
            {
                anySkipped = true;
                continue;
            }

            allowed.Add((new SiblingTestFile(normalized, readPath), new FileInfo(readPath).LastWriteTimeUtc));
        }

        return new SiblingTestFiles(
            [.. allowed.OrderByDescending(entry => entry.LastWriteTimeUtc).Select(entry => entry.File)],
            anySkipped);
    }
}
