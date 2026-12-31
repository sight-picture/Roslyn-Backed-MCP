using Microsoft.Build.FileSystem;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// The file system MSBuild evaluation sees once <c>pendingFiles</c> have been written: those files and their
/// directories answer existence checks and wildcard enumeration. Nothing is written to disk.
/// </summary>
/// <remarks>
/// Derives from a Microsoft.Build type, so only methods that run after <see cref="MsBuildInitializer"/> may
/// name it.
/// </remarks>
internal sealed class PendingFilesFileSystem : MSBuildFileSystemBase
{
    private readonly HashSet<string> _files = new(FileSystemPath.Comparer);
    private readonly HashSet<string> _directories = new(FileSystemPath.Comparer);

    public PendingFilesFileSystem(IEnumerable<string> pendingFiles)
    {
        foreach (var file in pendingFiles.Select(Normalize))
        {
            _files.Add(file);
            for (var directory = Path.GetDirectoryName(file); directory is not null; directory = Path.GetDirectoryName(directory))
            {
                _directories.Add(directory);
            }
        }
    }

    public override bool FileExists(string path) => _files.Contains(Normalize(path)) || base.FileExists(path);

    public override bool DirectoryExists(string path) => _directories.Contains(Normalize(path)) || base.DirectoryExists(path);

    public override bool FileOrDirectoryExists(string path) => FileExists(path) || DirectoryExists(path);

    public override FileAttributes GetAttributes(string path)
    {
        if (base.FileOrDirectoryExists(path))
        {
            return base.GetAttributes(path);
        }

        var normalized = Normalize(path);
        return _files.Contains(normalized) ? FileAttributes.Normal
            : _directories.Contains(normalized) ? FileAttributes.Directory
            : base.GetAttributes(path);
    }

    public override DateTime GetLastWriteTimeUtc(string path) =>
        !base.FileOrDirectoryExists(path) && FileOrDirectoryExists(path) ? DateTime.UtcNow : base.GetLastWriteTimeUtc(path);

    public override IEnumerable<string> EnumerateFiles(
        string path, string searchPattern = "*", SearchOption searchOption = SearchOption.TopDirectoryOnly) =>
        Merge(path, searchPattern, searchOption, _files,
            () => base.EnumerateFiles(path, searchPattern, searchOption));

    public override IEnumerable<string> EnumerateDirectories(
        string path, string searchPattern = "*", SearchOption searchOption = SearchOption.TopDirectoryOnly) =>
        Merge(path, searchPattern, searchOption, _directories,
            () => base.EnumerateDirectories(path, searchPattern, searchOption));

    public override IEnumerable<string> EnumerateFileSystemEntries(
        string path, string searchPattern = "*", SearchOption searchOption = SearchOption.TopDirectoryOnly) =>
        EnumerateDirectories(path, searchPattern, searchOption).Concat(EnumerateFiles(path, searchPattern, searchOption));

    /// <summary>
    /// The real entries of <paramref name="path"/> plus the pending ones, spelled under the caller's
    /// <paramref name="path"/> as <see cref="Directory"/> enumeration spells them.
    /// </summary>
    private IEnumerable<string> Merge(
        string path,
        string searchPattern,
        SearchOption searchOption,
        HashSet<string> pending,
        Func<IEnumerable<string>> real)
    {
        var root = Normalize(path);
        var added = pending
            .Where(entry => searchOption == SearchOption.AllDirectories
                ? entry.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, FileSystemPath.Comparison)
                : FileSystemPath.Comparer.Equals(Path.GetDirectoryName(entry), root))
            .Where(entry => System.IO.Enumeration.FileSystemName.MatchesWin32Expression(
                System.IO.Enumeration.FileSystemName.TranslateWin32Expression(searchPattern),
                Path.GetFileName(entry)))
            .Select(entry => Path.Combine(path, Path.GetRelativePath(root, entry)));
        var existing = base.DirectoryExists(path) ? real() : [];
        return existing.Concat(added).Distinct(FileSystemPath.Comparer);
    }

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}
