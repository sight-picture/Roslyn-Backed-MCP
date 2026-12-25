using System.Text.Json.Serialization;

namespace RoslynMcp.Core.Models;

/// <summary>
/// Represents the unified diff for a single changed file.
/// </summary>
public sealed record FileChangeDto(
    string FilePath,
    string UnifiedDiff)
{
    /// <summary>
    /// True when <see cref="UnifiedDiff"/> does not show the whole change. Read by the preview store
    /// to refuse a blind apply; not part of the wire shape.
    /// </summary>
    [JsonIgnore]
    public bool IsTruncated { get; init; }
}
