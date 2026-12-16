using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using RoslynMcp.Core.Services;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// Replaces the whole text of an existing document for rewrite previews.
/// </summary>
internal static class DocumentTextRewrite
{
    /// <summary>
    /// Returns a solution in which the document carries <paramref name="newContent"/> under its current
    /// <see cref="SourceText.Encoding"/> and <see cref="SourceText.ChecksumAlgorithm"/>. A bare
    /// <c>SourceText.From(content)</c> has no encoding, so the applied file would lose its byte-order mark.
    /// </summary>
    public static async Task<Solution> WithDocumentContentAsync(
        this Solution solution, DocumentId documentId, string newContent, CancellationToken ct)
    {
        var document = solution.GetDocument(documentId)
            ?? throw InvalidOperationErrors.Internal("The document to rewrite is not part of the solution.");
        var text = await document.GetTextAsync(ct).ConfigureAwait(false);
        return solution.WithDocumentText(documentId, SourceText.From(newContent, text.Encoding, text.ChecksumAlgorithm));
    }
}
