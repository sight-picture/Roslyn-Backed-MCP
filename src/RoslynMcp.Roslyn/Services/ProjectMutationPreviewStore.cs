using RoslynMcp.Core.Services;

namespace RoslynMcp.Roslyn.Services;

public sealed class ProjectMutationPreviewStore : BoundedStore<ProjectMutationPreviewStore.Entry>, IProjectMutationPreviewStore
{
    public ProjectMutationPreviewStore(int maxEntries = 20, TimeSpan ttl = default) : base(maxEntries, ttl) { }

    public string Store(string workspaceId, string projectFilePath, string updatedContent, string? sourceSha256, int workspaceVersion, string description, bool diffTruncated)
    {
        return StoreEntry(new Entry(workspaceId, projectFilePath, updatedContent, sourceSha256, workspaceVersion, description, diffTruncated, DateTime.UtcNow));
    }

    public (string WorkspaceId, string ProjectFilePath, string UpdatedContent, string? SourceSha256, int WorkspaceVersion, string Description, bool DiffTruncated)? Retrieve(string token)
    {
        var entry = RetrieveEntry(token);
        if (entry is null) return null;
        return (entry.WorkspaceId, entry.ProjectFilePath, entry.UpdatedContent, entry.SourceSha256, entry.WorkspaceVersion, entry.Description, entry.DiffTruncated);
    }

    public IReadOnlyList<string>? PeekChangedPaths(string token)
    {
        var entry = RetrieveEntry(token);
        return entry is null ? null : [entry.ProjectFilePath];
    }

    public sealed record Entry(
        string WorkspaceId,
        string ProjectFilePath,
        string UpdatedContent,
        string? SourceSha256,
        int WorkspaceVersion,
        string Description,
        bool DiffTruncated,
        DateTime CreatedAt) : IBoundedStoreEntry;
}
