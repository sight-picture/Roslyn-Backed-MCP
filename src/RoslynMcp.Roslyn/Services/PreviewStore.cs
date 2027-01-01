using Microsoft.CodeAnalysis;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Contracts;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Roslyn.Services;

/// <summary>
/// Thread-safe, TTL-bounded in-memory store for pending Roslyn <see cref="Solution"/> previews.
/// Entries expire after a configurable TTL (default 5 minutes). The store is capped at
/// <paramref name="maxEntries"/> entries; oldest entries are evicted when the limit is reached.
/// </summary>
/// <remarks>
/// Each entry captures <c>OriginalSolution</c> and <c>ModifiedSolution</c> so apply rebases
/// <c>ModifiedSolution.GetChanges(OriginalSolution)</c> onto the current workspace. Reload
/// drops tokens whose pinned version span has been exceeded; workspace close still wipes
/// every token. Peek helpers fail open (<see langword="null"/> / <see cref="PreviewKind.Unspecified"/>)
/// when the store cannot enumerate a write set or provenance.
/// </remarks>
public sealed class PreviewStore : BoundedStore<PreviewStore.PreviewEntry>, IPreviewStore
{
    /// <summary>
    /// Ceiling on how many workspace-version bumps a token may survive past its store-time
    /// version before <see cref="InvalidateOnVersionBump"/> drops it. <c>1</c> means a token
    /// stored at version <c>V</c> is still redeemable at <c>V+1</c> but not at <c>V+2</c>.
    /// The store TTL still applies independently.
    /// </summary>
    public const int DefaultMaxVersionSpan = 1;

    private readonly int _maxVersionSpan;

    public PreviewStore(int maxEntries = 20, TimeSpan? ttl = null, int maxVersionSpan = DefaultMaxVersionSpan)
        : base(maxEntries, ttl ?? TimeSpan.FromMinutes(5))
    {
        _maxVersionSpan = maxVersionSpan >= 0 ? maxVersionSpan : DefaultMaxVersionSpan;
    }

    /// <summary>
    /// Legacy overload — assumes the preview's diff was not truncated. Kept so unrelated
    /// callers (e.g. tests) don't need to adjust. New production callers should use the
    /// overload that accepts <paramref name="diffTruncated"/>.
    /// </summary>
    public string Store(string workspaceId, Solution modifiedSolution, int workspaceVersion, string description)
        => Store(workspaceId, modifiedSolution, workspaceVersion, description, diffTruncated: false);

    /// <summary>
    /// Stores a preview along with whether its on-the-wire diff was truncated. The apply
    /// path refuses to redeem a truncated token unless the caller opts in via <c>force: true</c>.
    /// </summary>
    /// <remarks>
    /// The captured <c>OriginalSolution</c> is the workspace current solution at Store time.
    /// Prefer the explicit-original overload when the base snapshot differs.
    /// </remarks>
    public string Store(string workspaceId, Solution modifiedSolution, int workspaceVersion, string description, bool diffTruncated)
        => Store(workspaceId, modifiedSolution, workspaceVersion, description, diffTruncated, PreviewKind.Unspecified);

    /// <summary>
    /// As above, but records the producer family so an apply route can verify provenance.
    /// </summary>
    public string Store(string workspaceId, Solution modifiedSolution, int workspaceVersion, string description, bool diffTruncated, PreviewKind kind)
        => Store(workspaceId, modifiedSolution.Workspace.CurrentSolution, modifiedSolution, workspaceVersion, description, diffTruncated, kind);

    /// <summary>
    /// Explicit-original-solution overload. Use this when the caller needs a different base
    /// snapshot than the workspace's current solution at Store time.
    /// </summary>
    public string Store(
        string workspaceId,
        Solution originalSolution,
        Solution modifiedSolution,
        int workspaceVersion,
        string description,
        bool diffTruncated)
        => Store(workspaceId, originalSolution, modifiedSolution, workspaceVersion, description, diffTruncated, PreviewKind.Unspecified);

    /// <summary>
    /// Explicit-original-solution overload that also records the producer family. All other
    /// <c>Store</c> overloads funnel here.
    /// </summary>
    public string Store(
        string workspaceId,
        Solution originalSolution,
        Solution modifiedSolution,
        int workspaceVersion,
        string description,
        bool diffTruncated,
        PreviewKind kind)
        => AddPreview(workspaceId, originalSolution, modifiedSolution, workspaceVersion, description, diffTruncated, kind, renameHint: null);

    /// <inheritdoc />
    public string StoreRename(
        string workspaceId,
        Solution modifiedSolution,
        int workspaceVersion,
        string description,
        IReadOnlyList<FileChangeDto> changes,
        PostApplyRenameHint renameHint)
        => AddPreview(
            workspaceId,
            modifiedSolution.Workspace.CurrentSolution,
            modifiedSolution,
            workspaceVersion,
            description,
            diffTruncated: IsTruncatedReview(changes),
            PreviewKind.SymbolRename,
            renameHint);

    private string AddPreview(
        string workspaceId,
        Solution originalSolution,
        Solution modifiedSolution,
        int workspaceVersion,
        string description,
        bool diffTruncated,
        PreviewKind kind,
        PostApplyRenameHint? renameHint)
        => StoreEntry(new PreviewEntry(
            workspaceId,
            originalSolution,
            modifiedSolution,
            workspaceVersion,
            // Pin the redeemable version range at Store time so InvalidateOnVersionBump
            // drops only entries whose range has been exceeded.
            MaxRedeemableVersion: workspaceVersion + _maxVersionSpan,
            description,
            diffTruncated,
            kind,
            renameHint,
            DateTime.UtcNow));

    /// <summary>
    /// Convenience: when the caller has a freshly-computed <see cref="FileChangeDto"/> list
    /// from <see cref="SolutionDiffHelper.ComputeChangesAsync"/>, derive the truncated flag
    /// from its entries so the caller doesn't have to remember to inspect them.
    /// </summary>
    public string Store(
        string workspaceId,
        Solution modifiedSolution,
        int workspaceVersion,
        string description,
        IReadOnlyList<FileChangeDto> changes)
        => Store(workspaceId, modifiedSolution, workspaceVersion, description, changes, PreviewKind.Unspecified);

    /// <summary>
    /// As above, but records the producer family. This is the overload in-tree producers should call.
    /// </summary>
    public string Store(
        string workspaceId,
        Solution modifiedSolution,
        int workspaceVersion,
        string description,
        IReadOnlyList<FileChangeDto> changes,
        PreviewKind kind)
        => Store(
            workspaceId,
            modifiedSolution,
            workspaceVersion,
            description,
            diffTruncated: IsTruncatedReview(changes),
            kind);

    // A review is incomplete when a file was omitted (sentinel) or a shown file was cut.
    private static bool IsTruncatedReview(IReadOnlyList<FileChangeDto> changes) =>
        changes.Any(change => change.IsTruncated
            || string.Equals(change.FilePath, SolutionDiffHelper.TruncatedSentinelFilePath, StringComparison.Ordinal));

    /// <summary>
    /// Returns the stored snapshot pair so apply can rebase
    /// <c>ModifiedSolution.GetChanges(OriginalSolution)</c> onto the current workspace.
    /// Do not pass <c>ModifiedSolution</c> to <c>TryApplyChanges</c> directly.
    /// </summary>
    public (string WorkspaceId, Solution OriginalSolution, Solution ModifiedSolution, int WorkspaceVersion, string Description, bool DiffTruncated)? Retrieve(string token)
    {
        var entry = RetrieveEntry(token);
        if (entry is null || entry.Revoked) return null;
        return (entry.WorkspaceId, entry.OriginalSolution, entry.ModifiedSolution, entry.WorkspaceVersion, entry.Description, entry.DiffTruncated);
    }

    /// <summary>
    /// Enumerates the preview's write set without consuming or TTL-refreshing the entry so
    /// apply can revalidate paths at redemption time. Fail-open: returns <see langword="null"/>
    /// when the token is expired or not found.
    /// </summary>
    public IReadOnlyList<string>? PeekChangedPaths(string token)
    {
        var entry = RetrieveEntry(token);
        if (entry is null) return null;

        var paths = new List<string>();
        var changes = entry.ModifiedSolution.GetChanges(entry.OriginalSolution);
        foreach (var projectChanges in changes.GetProjectChanges())
        {
            if (ProjectReferenceMutationRenderer.HasChanges(projectChanges)
                && projectChanges.NewProject.FilePath is { } projectPath)
                paths.Add(projectPath);
            foreach (var documentId in projectChanges.GetChangedDocuments())
            {
                AddDocumentPath(paths, projectChanges.NewProject.GetDocument(documentId));
            }
            foreach (var documentId in projectChanges.GetAddedDocuments())
            {
                AddDocumentPath(paths, projectChanges.NewProject.GetDocument(documentId));
            }
            foreach (var documentId in projectChanges.GetRemovedDocuments())
            {
                AddDocumentPath(paths, projectChanges.OldProject.GetDocument(documentId));
            }
        }

        // A preview that introduces a whole new project (e.g. scaffold flows) writes every
        // document of that project; enumerate them too rather than silently under-reporting.
        foreach (var addedProject in changes.GetAddedProjects())
        {
            foreach (var document in addedProject.Documents)
            {
                AddDocumentPath(paths, document);
            }
        }

        // Removing a whole project deletes every source document it owned. Project-level
        // removals are not repeated in GetProjectChanges(), so enumerate them explicitly just
        // like additions or the redemption-time write-set check would silently omit deletions.
        foreach (var removedProject in changes.GetRemovedProjects())
        {
            foreach (var document in removedProject.Documents)
            {
                AddDocumentPath(paths, document);
            }
        }

        return paths.Distinct(FileSystemPath.Comparer).ToArray();
    }

    /// <summary>
    /// Returns the producer family recorded at Store time. Fail-open:
    /// <see cref="PreviewKind.Unspecified"/> when the token is expired, not found, or untagged.
    /// Non-consuming lookup, so a later <see cref="Retrieve"/> still succeeds.
    /// </summary>
    public PreviewKind PeekKind(string token)
    {
        var entry = RetrieveEntry(token);
        return entry?.Kind ?? PreviewKind.Unspecified;
    }

    /// <inheritdoc />
    public PostApplyRenameHint? PeekRenameHint(string token) => RetrieveEntry(token)?.RenameHint;

    private static void AddDocumentPath(List<string> paths, Document? document)
    {
        if (document?.FilePath is { Length: > 0 } filePath
            // The truncated-diff sentinel is a synthetic marker, not a real write target.
            && !string.Equals(filePath, SolutionDiffHelper.TruncatedSentinelFilePath, StringComparison.Ordinal))
        {
            paths.Add(filePath);
        }
    }

    /// <inheritdoc />
    public void RevokeAll(string workspaceId)
    {
        ArgumentException.ThrowIfNullOrEmpty(workspaceId);
        UpdateWhere(
            entry => string.Equals(entry.WorkspaceId, workspaceId, StringComparison.Ordinal),
            entry => entry with { Revoked = true });
    }

    /// <inheritdoc />
    public void InvalidateOnVersionBump(string workspaceId, int newWorkspaceVersion)
    {
        ArgumentException.ThrowIfNullOrEmpty(workspaceId);
        InvalidateWhere(entry =>
            string.Equals(entry.WorkspaceId, workspaceId, StringComparison.Ordinal)
            && newWorkspaceVersion > entry.MaxRedeemableVersion);
    }

    public sealed record PreviewEntry(
        string WorkspaceId,
        Solution OriginalSolution,
        Solution ModifiedSolution,
        int WorkspaceVersion,
        // Ceiling for InvalidateOnVersionBump. Dropped on reload only when the post-bump
        // workspace version exceeds this ceiling.
        int MaxRedeemableVersion,
        string Description,
        bool DiffTruncated,
        // Producer family recorded at Store time; PeekKind is fail-open (Unspecified = untagged).
        PreviewKind Kind,
        // Set only by StoreRename; kept in the entry so every removal path releases it.
        PostApplyRenameHint? RenameHint,
        DateTime CreatedAt) : IBoundedStoreEntry
    {
        /// <summary>Set by <see cref="PreviewStore.RevokeAll"/>; the entry can no longer be redeemed.</summary>
        public bool Revoked { get; init; }
    }
}
