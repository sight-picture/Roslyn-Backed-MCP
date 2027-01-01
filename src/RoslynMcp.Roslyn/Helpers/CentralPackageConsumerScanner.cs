using System.Xml;
using System.Xml.Linq;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// Finds MSBuild files that still carry a <c>PackageReference</c> to a package whose central
/// <c>PackageVersion</c> entry is about to be removed.
/// The scan is rooted at the directory of the anchor file the caller passes, so it sees projects outside the loaded
/// workspace (for example a test project that is not part of the solution) — the files whose
/// reference would otherwise break with NU1010 once the central version disappears.
/// </summary>
/// <remarks>
/// Text-level by design: the scan ignores <c>Condition</c> attributes, imports and globbing
/// exclusions. That is sufficient for the keep-the-entry / warn decision it feeds. Directories named
/// bin, obj, .git, node_modules and .worktrees (relative to the scan root) are skipped so build
/// output and sibling worktree copies are not counted as consumers. Hidden and system entries are
/// searched. A file or directory that cannot be read or resolved is reported, never dropped, and
/// each physical directory is walked once so that link loops terminate.
/// </remarks>
internal static class CentralPackageConsumerScanner
{
    private static readonly HashSet<string> SkippedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin",
        "obj",
        ".git",
        "node_modules",
        ".worktrees",
    };

    private static readonly HashSet<string> ScannedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".csproj",
        ".fsproj",
        ".vbproj",
        ".props",
        ".targets",
    };

    /// <summary>
    /// Returns the full paths (sorted) of files under the directory of <paramref name="anchorFilePath"/>
    /// that contain a <c>PackageReference</c> whose <c>Include</c> equals <paramref name="packageId"/>
    /// (case-insensitive), excluding <paramref name="excludedFilePaths"/>. A file or directory link is
    /// followed only when <paramref name="mayFollow"/> accepts it; <c>SkippedLinks</c> reports a refusal.
    /// <c>Unsearched</c> lists the files and directories that could not be read or resolved.
    /// </summary>
    public static async Task<(IReadOnlyList<string> Consumers, bool SkippedLinks, IReadOnlyList<string> Unsearched)>
        FindConsumersAsync(
            string anchorFilePath,
            string packageId,
            Func<string, Task<bool>> mayFollow,
            IEnumerable<string?>? excludedFilePaths,
            CancellationToken ct)
    {
        var root = Path.GetDirectoryName(Path.GetFullPath(anchorFilePath));
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
        {
            return ([], false, []);
        }

        var excluded = new HashSet<string>(FileSystemPath.Comparer);
        foreach (var path in excludedFilePaths ?? [])
        {
            if (!string.IsNullOrWhiteSpace(path))
            {
                excluded.Add(Path.GetFullPath(path));
            }
        }

        var consumers = new List<string>();
        var unsearched = new List<string>();
        var skippedLinks = false;

        async Task<bool> MayEnterAsync(string path, bool isLink)
        {
            if (!isLink || await mayFollow(path).ConfigureAwait(false))
            {
                return true;
            }

            skippedLinks = true;
            return false;
        }

        static bool IsLink(string path) => File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);

        static bool IsUnsearchable(Exception ex) => ex is IOException or UnauthorizedAccessException;

        // A directory is walked under its logical path and remembered under its physical one.
        var directories = new Stack<(string Path, string Key)>();
        var links = new Stack<(string Path, string Key)>();
        var visited = new HashSet<string>(FileSystemPath.Comparer);
        try
        {
            directories.Push((root, PhysicalPathResolver.Resolve(root)));
        }
        catch (Exception ex) when (IsUnsearchable(ex))
        {
            unsearched.Add(root);
        }

        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };

        // Links wait until every real directory is walked, so a directory keeps its own spelling
        // (which the excluded paths use) when a link also reaches it.
        while (directories.TryPop(out var next) || links.TryPop(out next))
        {
            ct.ThrowIfCancellationRequested();
            var (directory, key) = next;
            if (!visited.Add(key))
            {
                continue;
            }

            string[] files;
            string[] children;
            try
            {
                files = Directory.GetFiles(directory, "*", options);
                children = Directory.GetDirectories(directory, "*", options);
            }
            catch (Exception ex) when (IsUnsearchable(ex))
            {
                unsearched.Add(directory);
                continue;
            }

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                var fullPath = Path.GetFullPath(file);
                if (!ScannedExtensions.Contains(Path.GetExtension(file)) || excluded.Contains(fullPath))
                {
                    continue;
                }

                try
                {
                    if (await MayEnterAsync(fullPath, IsLink(fullPath)).ConfigureAwait(false) &&
                        ReferencesPackage(fullPath, packageId))
                    {
                        consumers.Add(fullPath);
                    }
                }
                catch (Exception ex) when (IsUnsearchable(ex))
                {
                    unsearched.Add(fullPath);
                }
            }

            foreach (var child in children)
            {
                var name = Path.GetFileName(child);
                if (SkippedDirectoryNames.Contains(name))
                {
                    continue;
                }

                try
                {
                    var isLink = IsLink(child);
                    if (!await MayEnterAsync(child, isLink).ConfigureAwait(false))
                    {
                        continue;
                    }

                    if (isLink)
                    {
                        links.Push((child, PhysicalPathResolver.Resolve(child)));
                    }
                    else
                    {
                        directories.Push((child, Path.Combine(key, name)));
                    }
                }
                catch (Exception ex) when (IsUnsearchable(ex))
                {
                    unsearched.Add(child);
                }
            }
        }

        consumers.Sort(FileSystemPath.Comparer);
        unsearched.Sort(FileSystemPath.Comparer);
        return (consumers, skippedLinks, unsearched);
    }

    private static bool ReferencesPackage(string filePath, string packageId)
    {
        try
        {
            return XmlFileLoader.Load(filePath).Descendants("PackageReference").Any(element =>
                string.Equals((string?)element.Attribute("Include"), packageId, StringComparison.OrdinalIgnoreCase));
        }
        catch (XmlException)
        {
            // An unparseable file cannot be proven to be a non-consumer. Fall back to a raw text
            // match so the caller errs toward keeping/warning rather than silently dropping a version.
            return File.ReadAllText(filePath).Contains(packageId, StringComparison.OrdinalIgnoreCase);
        }
    }
}
