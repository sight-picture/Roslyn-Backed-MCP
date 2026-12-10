using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RoslynMcp.Core.Services;

namespace RoslynMcp.Host.Stdio.Tools;

/// <summary>Bounds ambiguous-symbol candidate envelopes by serialized UTF-8 payload.</summary>
public sealed class DisambiguationResponsePager
{
    public const string EnvironmentVariableName = "ROSLYNMCP_DISAMBIGUATION_RESPONSE_MAX_BYTES";
    public const int DefaultMaxBytes = 32_000;
    public const int MinimumMaxBytes = 1_024;

    // Released 5.x envelope text: a reply that lists the whole candidate set keeps it verbatim.
    private const string Note = "Metadata name resolved to multiple symbols. Re-call this tool with the chosen 'symbolHandle'.";
    private const string ContinuationNote = " More candidates remain: re-call with candidateOffset set to nextCandidateOffset.";
    internal static DisambiguationResponsePager Default { get; } = new();

    private static readonly JsonSerializerOptions Compact = new(JsonDefaults.Indented) { WriteIndented = false };
    private readonly int _maxBytes;

    public DisambiguationResponsePager(int maxBytes = DefaultMaxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, MinimumMaxBytes);
        _maxBytes = maxBytes;
    }

    public static DisambiguationResponsePager FromEnvironment(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxBytes)
            && maxBytes >= MinimumMaxBytes
            ? new(maxBytes)
            : Default;

    internal string Page(
        string metadataName,
        IReadOnlyList<JsonObject> allCandidates,
        int candidateOffset)
    {
        ArgumentException.ThrowIfNullOrEmpty(metadataName);
        ArgumentNullException.ThrowIfNull(allCandidates);
        if (candidateOffset < 0)
            throw new PublicArgumentException("candidateOffset must be non-negative.", nameof(candidateOffset));
        if (candidateOffset > allCandidates.Count)
            throw new PublicArgumentException(
                $"candidateOffset ({candidateOffset}) is past the end of the candidate set ({allCandidates.Count}).",
                nameof(candidateOffset));

        var totalCandidateCount = allCandidates.Count;
        var root = CreateEnvelopeRoot(metadataName, totalCandidateCount, candidateOffset);
        var page = new JsonArray();
        root["candidates"] = new JsonArray();
        long itemBytes = 0;
        for (var i = candidateOffset; i < allCandidates.Count; i++)
        {
            var item = allCandidates[i];
            var candidateBytes = itemBytes + Encoding.UTF8.GetByteCount(item.ToJsonString(Compact));
            var pageSize = page.Count + 1;
            SetContinuation(root, pageSize, candidateOffset, totalCandidateCount);
            if (Encoding.UTF8.GetByteCount(root.ToJsonString(Compact)) + candidateBytes + pageSize - 1 > _maxBytes)
            {
                if (page.Count == 0)
                    throw OversizedDisambiguation();
                break;
            }

            page.Add(item.DeepClone());
            itemBytes = candidateBytes;
        }

        SetContinuation(root, page.Count, candidateOffset, totalCandidateCount);
        root["candidates"] = page;
        var bounded = root.ToJsonString(Compact);
        if (Encoding.UTF8.GetByteCount(bounded) > _maxBytes)
            throw OversizedDisambiguation();
        return bounded;
    }

    private static JsonObject CreateEnvelopeRoot(string metadataName, int totalCandidateCount, int candidateOffset) =>
        new()
        {
            ["ambiguous"] = true,
            ["metadataName"] = metadataName,
            // The size of the whole candidate set, not of this page (the page is the candidates array).
            ["count"] = totalCandidateCount,
            ["candidateOffset"] = candidateOffset,
        };

    private static void SetContinuation(JsonObject root, int pageSize, int candidateOffset, int totalCandidateCount)
    {
        var hasMore = (long)candidateOffset + pageSize < totalCandidateCount;
        root["hasMore"] = hasMore;
        root["nextCandidateOffset"] = hasMore ? candidateOffset + pageSize : null;
        root["note"] = hasMore ? Note + ContinuationNote : Note;
    }

    private static PublicArgumentException OversizedDisambiguation() => new(
        "A disambiguation candidate page cannot fit within the response byte budget. Retry with a higher candidateOffset after " +
        $"narrowing metadataName, or ask the operator to increase {EnvironmentVariableName}.",
        "candidateOffset");
}