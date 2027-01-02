using Microsoft.CodeAnalysis;
using RoslynMcp.Core.Models;

namespace RoslynMcp.Roslyn.Contracts;

/// <summary>
/// Stores and retrieves pending Roslyn <see cref="Solution"/> previews between a preview call and its
/// corresponding apply call.
/// </summary>
/// <remarks>
/// Entries expire after a fixed TTL. The store is bounded to prevent unbounded memory growth.
/// </remarks>
public interface IPreviewStore
{
    /// <summary>
    /// Stores a modified solution snapshot and returns an opaque preview token.
    /// </summary>
    /// <param name="workspaceId">The workspace session identifier the solution belongs to.</param>
    /// <param name="modifiedSolution">The modified Roslyn solution to store.</param>
    /// <param name="workspaceVersion">The workspace version at the time preview was computed.</param>
    /// <param name="description">A human-readable description of the pending operation.</param>
    /// <returns>An opaque token that can be passed to <see cref="Retrieve"/> or <see cref="Invalidate"/>.</returns>
    string Store(string workspaceId, Solution modifiedSolution, int workspaceVersion, string description);

    /// <summary>
    /// Stores a preview along with whether its diff was truncated by the per-solution /
    /// per-file caps in <c>RoslynMcp.Roslyn.Helpers.SolutionDiffHelper</c>. The apply path refuses to
    /// redeem a truncated preview unless the caller opts into a blind apply via <c>force: true</c>.
    /// </summary>
    string Store(string workspaceId, Solution modifiedSolution, int workspaceVersion, string description, bool diffTruncated);

    /// <summary>
    /// Stores a preview with a producer-family <paramref name="kind"/> so apply can verify provenance.
    /// </summary>
    /// <remarks>
    /// Default implementation drops <paramref name="kind"/> so test fakes keep compiling; only
    /// stores that persist provenance override it.
    /// </remarks>
    /// <param name="kind">The producer family that created this preview.</param>
    string Store(
        string workspaceId,
        Solution modifiedSolution,
        int workspaceVersion,
        string description,
        bool diffTruncated,
        PreviewKind kind)
        => Store(workspaceId, modifiedSolution, workspaceVersion, description, diffTruncated);

    /// <summary>
    /// Convenience overload: derives the truncated flag from the presence of
    /// <c>RoslynMcp.Roslyn.Helpers.SolutionDiffHelper.TruncatedSentinelFilePath</c> in <paramref name="changes"/>.
    /// </summary>
    string Store(
        string workspaceId,
        Solution modifiedSolution,
        int workspaceVersion,
        string description,
        IReadOnlyList<FileChangeDto> changes);

    /// <summary>
    /// Stores a preview from <paramref name="changes"/> with a producer-family <paramref name="kind"/>.
    /// </summary>
    /// <remarks>
    /// Default implementation drops <paramref name="kind"/> so test fakes keep compiling. Untagged
    /// producers are <see cref="PreviewKind.Unspecified"/>, which every apply route must accept.
    /// </remarks>
    /// <param name="kind">The producer family that created this preview.</param>
    string Store(
        string workspaceId,
        Solution modifiedSolution,
        int workspaceVersion,
        string description,
        IReadOnlyList<FileChangeDto> changes,
        PreviewKind kind)
        => Store(workspaceId, modifiedSolution, workspaceVersion, description, changes);

    /// <summary>
    /// Stores a <see cref="PreviewKind.SymbolRename"/> preview together with its post-apply rename
    /// hint. The hint is part of the entry: whatever removes the token removes the hint.
    /// </summary>
    /// <param name="renameHint">Where the renamed declaration is and the name it should carry.</param>
    string StoreRename(
        string workspaceId,
        Solution modifiedSolution,
        int workspaceVersion,
        string description,
        IReadOnlyList<FileChangeDto> changes,
        PostApplyRenameHint renameHint);

    /// <summary>
    /// Returns the rename hint stored with <paramref name="token"/> without consuming the entry, or
    /// <see langword="null"/> when the token is expired/not found or is not a rename preview.
    /// </summary>
    PostApplyRenameHint? PeekRenameHint(string token);

    /// <summary>
    /// Retrieves the stored solution pair for the given token, or <see langword="null"/>
    /// if the token is expired or not found.
    /// </summary>
    /// <remarks>
    /// Apply must rebase <c>ModifiedSolution.GetChanges(OriginalSolution)</c> onto the current
    /// workspace solution so a concurrent sibling apply does not invalidate this token.
    /// Passing <c>ModifiedSolution</c> to <c>TryApplyChanges</c> can fail a lineage check or
    /// undo unrelated sibling edits.
    /// </remarks>
    (string WorkspaceId, Solution OriginalSolution, Solution ModifiedSolution, int WorkspaceVersion, string Description, bool DiffTruncated)? Retrieve(string token);

    /// <summary>
    /// Removes the entry for the given token.
    /// </summary>
    void Invalidate(string token);

    /// <summary>
    /// Removes all entries, optionally scoped to a specific workspace.
    /// </summary>
    /// <param name="workspaceId">The workspace to clear, or <see langword="null"/> to clear all workspaces.</param>
    void InvalidateAll(string? workspaceId = null);

    /// <summary>
    /// Makes every entry currently held for <paramref name="workspaceId"/> unredeemable:
    /// <see cref="Retrieve"/> returns <see langword="null"/> for it. The peek members still answer,
    /// so an apply reaches its in-result stale-token refusal. Later entries are unaffected.
    /// </summary>
    /// <remarks>
    /// Called before an undo rewrites files, and when the workspace version is lowered (version numbers are
    /// then reused): an entry captured from the undone content would otherwise stay or become redeemable.
    /// </remarks>
    /// <param name="workspaceId">The workspace whose entries are revoked.</param>
    void RevokeAll(string workspaceId);

    /// <summary>
    /// Drops entries for <paramref name="workspaceId"/> whose pinned version span no longer
    /// covers <paramref name="newWorkspaceVersion"/>. Store pins
    /// <c>[StoreVersion, StoreVersion + MaxVersionSpan]</c>; one auto-reload still redeems,
    /// a second bump past the ceiling drops the token.
    /// </summary>
    /// <remarks>
    /// Captured solution snapshots remain readable after reload so apply can rebase the
    /// preview diff onto the post-reload solution. Use <see cref="InvalidateAll(string)"/>
    /// on workspace close, when the workspace is going away entirely.
    /// </remarks>
    /// <param name="workspaceId">The workspace whose entries are version-checked.</param>
    /// <param name="newWorkspaceVersion">The post-bump workspace version.</param>
    void InvalidateOnVersionBump(string workspaceId, int newWorkspaceVersion);

    /// <summary>
    /// Returns the workspace identifier associated with a preview token without consuming the entry,
    /// or <see langword="null"/> if the token is expired or not found.
    /// </summary>
    string? PeekWorkspaceId(string token);

    /// <summary>
    /// Returns the write-set paths the stored preview will persist, without consuming or
    /// TTL-refreshing the entry. Fail-open: <see langword="null"/> means expired, not found,
    /// or unknown — never treat it as an empty verified write set.
    /// </summary>
    IReadOnlyList<string>? PeekChangedPaths(string token) => null;

    /// <summary>
    /// Returns the producer family recorded at Store time, without consuming or
    /// TTL-refreshing the entry. Fail-open: <see cref="PreviewKind.Unspecified"/> means
    /// expired, untagged, or untracked — never treat it as a provenance mismatch.
    /// </summary>
    PreviewKind PeekKind(string token) => PreviewKind.Unspecified;
}
