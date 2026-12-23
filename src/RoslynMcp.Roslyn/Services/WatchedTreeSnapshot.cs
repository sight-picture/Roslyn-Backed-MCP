using System.IO.Enumeration;
using System.Security.Cryptography;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Roslyn.Services;

/// <summary>
/// Content hashes of every file a workspace's watchers track: the watched-name files under the root
/// (same name and excluded-path rules as the event path) and each ancestor <c>.editorconfig</c>.
/// Comparing two snapshots answers whether a dropped event could have hidden a content change.
/// </summary>
internal sealed class WatchedTreeSnapshot
{
    // A null hash marks a file that could not be read; it never compares equal.
    private readonly Dictionary<string, byte[]?> _hashes;

    private WatchedTreeSnapshot(Dictionary<string, byte[]?> hashes) => _hashes = hashes;

    internal int FileCount => _hashes.Count;

    /// <summary>
    /// Reads and hashes the tracked files. A directory that cannot be enumerated throws: a snapshot
    /// with a silent hole would report a change inside it as no change.
    /// </summary>
    internal static WatchedTreeSnapshot Capture(string rootDirectory)
    {
        var hashes = new Dictionary<string, byte[]?>(FileSystemPath.Comparer);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            // The defaults skip hidden and system files, which the watchers report.
            AttributesToSkip = 0,
            IgnoreInaccessible = false,
        };
        var files = new FileSystemEnumerable<string>(
            rootDirectory, static (ref FileSystemEntry entry) => entry.ToFullPath(), options)
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory,
            ShouldRecursePredicate = (ref FileSystemEntry entry) =>
                !FileWatcherService.ShouldIgnorePath(entry.ToFullPath(), rootDirectory) && !IsDirectoryLink(ref entry),
        };
        foreach (var path in files)
        {
            if (FileWatcherService.IsWatchedName(path) && !FileWatcherService.ShouldIgnorePath(path, rootDirectory))
                hashes[path] = TryHash(path);
        }

        for (var ancestor = Path.GetDirectoryName(rootDirectory); ancestor is not null;
             ancestor = Path.GetDirectoryName(ancestor))
        {
            var config = Path.Combine(ancestor, FileWatcherService.EditorConfigName);
            if (File.Exists(config))
                hashes[config] = TryHash(config);
        }

        return new WatchedTreeSnapshot(hashes);
    }

    /// <summary>Paths added, removed, changed or unreadable relative to <paramref name="baseline"/>.</summary>
    internal HashSet<string> ChangedPathsSince(WatchedTreeSnapshot baseline)
    {
        var changed = new HashSet<string>(FileSystemPath.Comparer);
        foreach (var (path, hash) in _hashes)
        {
            if (!baseline._hashes.TryGetValue(path, out var previous) ||
                hash is null || previous is null || !hash.AsSpan().SequenceEqual(previous))
            {
                changed.Add(path);
            }
        }

        changed.UnionWith(baseline._hashes.Keys.Where(path => !_hashes.ContainsKey(path)));
        return changed;
    }

    // The watchers do not traverse symbolic links or junctions. Other reparse points (cloud-file
    // placeholders, for example) are ordinary directories to them and have no link target.
    private static bool IsDirectoryLink(ref FileSystemEntry entry) =>
        (entry.Attributes & FileAttributes.ReparsePoint) != 0 && entry.ToFileSystemInfo().LinkTarget is not null;

    private static byte[]? TryHash(string path)
    {
        try
        {
            using var stream = FileWatcherService.OpenConfigReadStream(path);
            return SHA256.HashData(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
