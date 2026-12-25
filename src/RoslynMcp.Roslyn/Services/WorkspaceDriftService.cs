using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Contracts;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Roslyn.Services;

/// <summary>What one load read, kept with the workspace that load produced.</summary>
/// <param name="RootDirectory">The directory of the loaded solution or project file.</param>
/// <param name="Documents">
/// Content of every document, additional document and analyzer config that has a file path.
/// </param>
/// <param name="Watched">
/// The watched tree as captured for that load, or <see langword="null"/> when none could be taken.
/// </param>
internal sealed record LoadedInputs(
    string RootDirectory,
    IReadOnlyDictionary<string, FileContent> Documents,
    WatchedTreeSnapshot? Watched)
{
    internal static LoadedInputs Read(
        Solution solution, string workspacePath, WatchedTreeSnapshot? watched, CancellationToken ct)
    {
        var documents = new Dictionary<string, FileContent>(FileSystemPath.Comparer);
        foreach (var (_, path) in FileDocuments(solution))
        {
            ct.ThrowIfCancellationRequested();
            if (!documents.ContainsKey(path))
                documents.Add(path, FileContent.Read(path));
        }

        return new LoadedInputs(Path.GetDirectoryName(workspacePath)!, documents, watched);
    }

    /// <summary>Every document of <paramref name="solution"/> that is backed by a file.</summary>
    internal static IEnumerable<(TextDocument Document, string Path)> FileDocuments(Solution solution)
    {
        foreach (var project in solution.Projects)
        {
            var documents = project.Documents.Cast<TextDocument>()
                .Concat(project.AdditionalDocuments)
                .Concat(project.AnalyzerConfigDocuments);
            foreach (var document in documents)
            {
                // In-memory documents have no file to drift against.
                if (!string.IsNullOrEmpty(document.FilePath))
                    yield return (document, document.FilePath);
            }
        }
    }
}

/// <summary>Supplies what the current load of a workspace read.</summary>
internal interface ILoadedInputSource
{
    LoadedInputs? GetLoadedInputs(string workspaceId);
}

/// <summary>
/// Default <see cref="IWorkspaceDriftService"/> implementation. Compares the files on disk with the
/// content the current load of the workspace read; no time is compared.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this exists.</b> Out-of-band <c>Edit</c>/<c>Write</c> mutations (an editor or a
/// peer agent writing a <c>.cs</c> file directly) silently break Roslyn reads — the
/// workspace continues to serve the stale <see cref="SourceText"/>
/// it loaded into memory at <c>workspace_load</c> time. Agents had two options before
/// this tool: always call <c>workspace_reload</c> before reads (slow) or never call it
/// (silent staleness). <see cref="CheckDriftAsync"/> turns that into a fast probe so the
/// reload only happens when it would actually change something.
/// </para>
/// <para>
/// <b>Drift definition.</b> A document, additional document or analyzer config is drifted when the
/// text the workspace holds differs from disk or, while the workspace has not read it yet, when disk
/// differs from what was there at the load. A watched file under the workspace root that is not a
/// document is drifted when it was added, removed or changed since the load.
/// </para>
/// <para>
/// <b>Determinism.</b> The returned <see cref="WorkspaceDriftResult.FilesDrifted"/>
/// list is sorted ordinally so repeated calls on the same drifted state produce identical
/// JSON — important for snapshot tests and for agents that key on the list.
/// </para>
/// </remarks>
public sealed class WorkspaceDriftService : IWorkspaceDriftService
{
    private readonly IWorkspaceManager _workspace;
    private readonly ILoadedInputSource _loadedInputs;
    private readonly ILogger<WorkspaceDriftService> _logger;

    internal WorkspaceDriftService(
        IWorkspaceManager workspace, ILoadedInputSource loadedInputs, ILogger<WorkspaceDriftService> logger)
    {
        _workspace = workspace;
        _loadedInputs = loadedInputs;
        _logger = logger;
    }

    public async Task<WorkspaceDriftResult> CheckDriftAsync(string workspaceId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var solution = _workspace.GetCurrentSolution(workspaceId);
        var inputs = _loadedInputs.GetLoadedInputs(workspaceId);

        var drifted = new HashSet<string>(FileSystemPath.Comparer);
        // Linked documents share a file; it is read once.
        var onDisk = new Dictionary<string, FileContent>(FileSystemPath.Comparer);
        foreach (var (document, path) in LoadedInputs.FileDocuments(solution))
        {
            ct.ThrowIfCancellationRequested();
            if (!onDisk.TryGetValue(path, out var disk))
                onDisk.Add(path, disk = FileContent.Read(path));

            FileContent? loaded = inputs is not null && inputs.Documents.TryGetValue(path, out var recorded)
                ? recorded
                : null;
            if (await IsDriftedAsync(document, path, disk, loaded, ct).ConfigureAwait(false))
                drifted.Add(path);
        }

        AddWatchedDrift(workspaceId, inputs, onDisk, drifted, ct);

        var ordered = drifted.OrderBy(p => p, StringComparer.Ordinal).ToArray();
        var stale = ordered.Length > 0;
        return new WorkspaceDriftResult(
            Stale: stale,
            FilesDrifted: ordered,
            Recommended: stale ? "reload" : "noop");
    }

    private static async Task<bool> IsDriftedAsync(
        TextDocument document, string path, FileContent disk, FileContent? loaded, CancellationToken ct)
    {
        if (loaded is { Exists: false } && !disk.Exists)
            return false;

        // Not read yet: the workspace will serve whatever is on disk, so the load's content is the
        // only reference. A document with no record was added after the load by a server apply.
        if (!document.TryGetTextVersion(out _))
            return loaded is { } unread ? !disk.SameAs(unread) : !disk.Exists;

        var held = await document.GetTextAsync(ct).ConfigureAwait(false);
        if (!disk.Exists)
            return held.Length != 0;

        try
        {
            // Decoded as the workspace decoded it, so a code-page file compares equal to itself.
            var current = await new FileTextLoader(path, held.Encoding)
                .LoadTextAndVersionAsync(new LoadTextOptions(held.ChecksumAlgorithm), ct)
                .ConfigureAwait(false);
            return !held.ContentEquals(current.Text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // Locked or not decodable as text: only the load's content can still answer.
            return loaded is { } recorded && !disk.SameAs(recorded);
        }
    }

    /// <summary>
    /// Adds the watched files that are not documents and were added, removed or changed since the
    /// load; documents are judged by what the workspace holds.
    /// </summary>
    private void AddWatchedDrift(
        string workspaceId,
        LoadedInputs? inputs,
        Dictionary<string, FileContent> documents,
        HashSet<string> drifted,
        CancellationToken ct)
    {
        if (inputs?.Watched is not { } atLoad)
        {
            _logger.LogWarning(
                "No watched-file record for workspace {WorkspaceId}; drift covers its documents only", workspaceId);
            return;
        }

        try
        {
            var now = WatchedTreeSnapshot.Capture(inputs.RootDirectory, ct);
            foreach (var (path, removed) in now.ContentDifferencesSince(atLoad))
            {
                // A removed file that was a document at the load and is none now was deleted by the server.
                if (!documents.ContainsKey(path) && !(removed && inputs.Documents.ContainsKey(path)))
                    drifted.Add(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(
                "Could not read the watched files of workspace {WorkspaceId}; drift covers its documents only. exceptionType={ExceptionType}",
                workspaceId,
                ex.GetType().FullName);
        }
    }
}
