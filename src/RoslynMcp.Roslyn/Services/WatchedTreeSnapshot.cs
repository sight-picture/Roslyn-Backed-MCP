using System.IO.Enumeration;
using System.Security.Cryptography;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Roslyn.Services;

/// <summary>A file's content as the drift check compares it: absent, unreadable, or its hash.</summary>
internal readonly struct FileContent
{
    private readonly byte[]? _hash;

    private FileContent(bool exists, byte[]? hash)
    {
        Exists = exists;
        _hash = hash;
    }

    internal bool Exists { get; }

    internal static FileContent Read(string path) =>
        File.Exists(path) ? new FileContent(true, TryHash(path)) : default;

    /// <summary>Whether both are absent, both unreadable, or both hold the same bytes.</summary>
    internal bool SameAs(FileContent other) => Exists == other.Exists && SameHash(_hash, other._hash);

    internal static bool SameHash(byte[]? left, byte[]? right) =>
        left is null ? right is null : right is not null && left.AsSpan().SequenceEqual(right);

    /// <returns>The content hash, or <see langword="null"/> when the file cannot be read.</returns>
    internal static byte[]? TryHash(string path)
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

/// <summary>
/// Recorded state of every file a workspace's watchers track: the watched-name files under the root
/// (same name and excluded-path rules as the event path) and each ancestor <c>.editorconfig</c>, plus
/// the state of the directories that hold them. Comparing two snapshots answers whether a dropped
/// event could have hidden a change; <see cref="Matches"/> answers whether a path is still what it was
/// at the capture. Stamps are only ever compared for equality, never with a clock. The drift check
/// compares the content alone, against the snapshot of the load it serves.
/// </summary>
internal sealed class WatchedTreeSnapshot
{
    // A null hash marks a file that could not be read. An overflow or clear comparison never counts it
    // equal; only the drift check counts two unreadable reads as the same.
    private readonly record struct FileState(byte[]? Hash, DateTime WriteTimeUtc, long? ChangeTime);

    private readonly record struct DirectoryState(DateTime WriteTimeUtc, long? ChangeTime);

    private readonly Dictionary<string, FileState> _files = new(FileSystemPath.Comparer);
    private readonly Dictionary<string, DirectoryState> _directories = new(FileSystemPath.Comparer);
    private readonly HashSet<string> _unreadableDirectories = new(FileSystemPath.Comparer);

    private WatchedTreeSnapshot()
    {
    }

    /// <summary>
    /// Whether a directory could not be enumerated. A change inside it is invisible to a comparison,
    /// so only <see cref="Matches"/>, which refuses every path below it, may use such a snapshot.
    /// </summary>
    internal bool HasUnreadableDirectory => _unreadableDirectories.Count > 0;

    /// <summary>Reads, stamps and hashes the tracked files and their directories.</summary>
    internal static WatchedTreeSnapshot Capture(string rootDirectory, CancellationToken ct) =>
        Capture(rootDirectory, ct, static _ => { });

    // Test seam: enteringDirectory runs after a directory was discovered and before it is read.
    internal static WatchedTreeSnapshot Capture(
        string rootDirectory, CancellationToken ct, Action<string> enteringDirectory)
    {
        var snapshot = new WatchedTreeSnapshot();
        var pending = new Stack<string>();
        pending.Push(rootDirectory);
        while (pending.TryPop(out var directory))
        {
            ct.ThrowIfCancellationRequested();
            enteringDirectory(directory);
            snapshot.CaptureDirectory(rootDirectory, directory, pending, ct);
        }

        for (var ancestor = Path.GetDirectoryName(rootDirectory); ancestor is not null;
             ancestor = Path.GetDirectoryName(ancestor))
        {
            // Stamped before the file is looked for, so a later change moves the stamp.
            snapshot._directories[ancestor] = ReadDirectoryState(ancestor);
            var config = Path.Combine(ancestor, FileWatcherService.EditorConfigName);
            if (File.Exists(config))
                snapshot._files[config] = ReadFileState(config);
        }

        return snapshot;
    }

    private void CaptureDirectory(
        string rootDirectory, string directory, Stack<string> pending, CancellationToken ct)
    {
        // Stamped before the enumeration, so a change during it moves the stamp.
        var state = ReadDirectoryState(directory);
        try
        {
            foreach (var (path, isDirectory) in EnumerateTracked(rootDirectory, directory))
            {
                ct.ThrowIfCancellationRequested();
                if (isDirectory)
                    pending.Push(path);
                else
                    _files[path] = ReadFileState(path);
            }

            _directories[directory] = state;
        }
        catch (DirectoryNotFoundException) when (directory != rootDirectory)
        {
            // Removed or renamed since its parent listed it, so its files are simply absent. The
            // parent was stamped before that listing, so Matches still sees the removal.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _unreadableDirectories.Add(directory);
        }
    }

    /// <summary>
    /// The watched files directly in <paramref name="directory"/> and the subdirectories the watchers
    /// descend into. Exclusions are relative to <paramref name="rootDirectory"/>, the workspace root.
    /// </summary>
    private static IEnumerable<(string Path, bool IsDirectory)> EnumerateTracked(
        string rootDirectory, string directory)
    {
        var options = new EnumerationOptions
        {
            // The defaults skip hidden and system files, which the watchers report.
            AttributesToSkip = 0,
            IgnoreInaccessible = false,
        };
        var entries = new FileSystemEnumerable<(string Path, bool IsDirectory, bool IsLink)>(
            directory,
            static (ref FileSystemEntry entry) =>
                (entry.ToFullPath(), entry.IsDirectory, entry.IsDirectory && IsDirectoryLink(ref entry)),
            options);
        foreach (var (path, isDirectory, isLink) in entries)
        {
            if (isDirectory ? isLink : !FileWatcherService.IsWatchedName(path))
                continue;

            if (!FileWatcherService.ShouldIgnorePath(path, rootDirectory))
                yield return (path, isDirectory);
        }
    }

    /// <summary>Lists, by name only, the tracked files below a directory of the watched tree.</summary>
    /// <returns><see langword="false"/> when a directory could not be read.</returns>
    internal static bool TryListTrackedFiles(string rootDirectory, string directory, out List<string> files)
    {
        files = [];
        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.TryPop(out var current))
        {
            try
            {
                foreach (var (path, isDirectory) in EnumerateTracked(rootDirectory, current))
                {
                    if (isDirectory)
                        pending.Push(path);
                    else
                        files.Add(path);
                }
            }
            catch (DirectoryNotFoundException)
            {
                // Removed or renamed since it was reported, so there is nothing to list here.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The captured files below <paramref name="directory"/>.</summary>
    /// <returns>
    /// <see langword="false"/> when a directory at, above or below it could not be read, so the
    /// captured files may not be all of them.
    /// </returns>
    internal bool TryGetFilesUnder(string directory, out IReadOnlyList<string> files)
    {
        files = [];
        if (_unreadableDirectories.Any(unreadable =>
                FileSystemPath.Comparer.Equals(unreadable, directory) ||
                FileSystemPath.IsStrictDescendant(unreadable, directory) ||
                FileSystemPath.IsStrictDescendant(directory, unreadable)))
        {
            return false;
        }

        if (_directories.ContainsKey(directory))
            files = [.. _files.Keys.Where(file => FileSystemPath.IsStrictDescendant(directory, file))];

        return true;
    }

    /// <summary>
    /// Whether <paramref name="path"/> is what it was at the capture: a captured file has the same
    /// content and stamps; a path that was absent is still absent and the nearest directory that
    /// exists above it has the same stamps, which a create and delete in between would have moved.
    /// Anything that cannot be read is not a match.
    /// </summary>
    internal bool Matches(string path)
    {
        if (_files.TryGetValue(path, out var captured))
            return File.Exists(path) && SameState(captured, ReadFileState(path));

        if (File.Exists(path))
            return false;

        string? nearest = null;
        for (var directory = Path.GetDirectoryName(path); directory is not null;
             directory = Path.GetDirectoryName(directory))
        {
            if (_unreadableDirectories.Contains(directory))
                return false;
            if (nearest is null && Directory.Exists(directory))
                nearest = directory;
        }

        return nearest is not null && _directories.TryGetValue(nearest, out var recorded) &&
               recorded == ReadDirectoryState(nearest);
    }

    /// <summary>Paths added, removed, changed or unreadable relative to <paramref name="baseline"/>.</summary>
    internal HashSet<string> ChangedPathsSince(WatchedTreeSnapshot baseline) =>
        DifferingPaths(baseline, static (current, previous) => SameContent(current, previous));

    /// <summary>
    /// As <see cref="ChangedPathsSince"/>, also listing a file whose content is equal but whose stamps
    /// moved: it may have held other content in between.
    /// </summary>
    internal HashSet<string> RestampedPathsSince(WatchedTreeSnapshot baseline) =>
        DifferingPaths(baseline, static (current, previous) => SameState(current, previous));

    /// <summary>
    /// Paths whose content differs from <paramref name="atLoad"/>, ignoring stamps; a file unreadable
    /// in both is unchanged. <c>Removed</c> marks a path this snapshot no longer has.
    /// </summary>
    internal IEnumerable<(string Path, bool Removed)> ContentDifferencesSince(WatchedTreeSnapshot atLoad)
    {
        foreach (var (path, state) in _files)
        {
            if (!atLoad._files.TryGetValue(path, out var previous) || !FileContent.SameHash(state.Hash, previous.Hash))
                yield return (path, false);
        }

        foreach (var path in atLoad._files.Keys.Where(path => !_files.ContainsKey(path)))
            yield return (path, true);
    }

    private HashSet<string> DifferingPaths(WatchedTreeSnapshot baseline, Func<FileState, FileState, bool> same)
    {
        var changed = new HashSet<string>(FileSystemPath.Comparer);
        foreach (var (path, state) in _files)
        {
            if (!baseline._files.TryGetValue(path, out var previous) || !same(state, previous))
                changed.Add(path);
        }

        changed.UnionWith(baseline._files.Keys.Where(path => !_files.ContainsKey(path)));
        return changed;
    }

    private static bool SameContent(FileState left, FileState right) =>
        left.Hash is not null && FileContent.SameHash(left.Hash, right.Hash);

    private static bool SameState(FileState left, FileState right) =>
        SameContent(left, right) && left.WriteTimeUtc == right.WriteTimeUtc && left.ChangeTime == right.ChangeTime;

    // The watchers do not traverse symbolic links or junctions. Other reparse points (cloud-file
    // placeholders, for example) are ordinary directories to them and have no link target.
    private static bool IsDirectoryLink(ref FileSystemEntry entry) =>
        (entry.Attributes & FileAttributes.ReparsePoint) != 0 && entry.ToFileSystemInfo().LinkTarget is not null;

    private static DirectoryState ReadDirectoryState(string directory)
    {
        var changeTime = FileChangeStamp.Read(directory);
        try
        {
            return new DirectoryState(Directory.GetLastWriteTimeUtc(directory), changeTime);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new DirectoryState(default, changeTime);
        }
    }

    private static FileState ReadFileState(string path)
    {
        // Stamps first: a write after them moves them, whichever content the hash then sees.
        var changeTime = FileChangeStamp.Read(path);
        try
        {
            var writeTime = File.GetLastWriteTimeUtc(path);
            return FileContent.TryHash(path) is { } hash
                ? new FileState(hash, writeTime, changeTime)
                : new FileState(null, default, changeTime);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new FileState(null, default, changeTime);
        }
    }
}
