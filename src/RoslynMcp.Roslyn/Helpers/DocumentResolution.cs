using RoslynMcp.Roslyn.Contracts;
using Microsoft.CodeAnalysis;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// Shared helpers for resolving a Roslyn <see cref="Document"/> from a <c>(workspaceId, filePath)</c>
/// pair via the authoritative <see cref="IWorkspaceManager"/> snapshot.
/// </summary>
/// <remarks>
/// <para>
/// <c>organize-usings-preview-document-not-found-after-apply</c> — prior to this helper,
/// <c>RefactoringService.PreviewOrganizeUsingsAsync</c>, <c>PreviewFormatDocumentAsync</c>,
/// <c>PreviewFormatRangeAsync</c>, and <c>EditService.ApplyTextEdits*</c> each wrote their own
/// <c>_workspace.GetCurrentSolution(...) + SymbolResolver.FindDocument(...)</c> pair with subtly
/// different error messages (<c>"Document not found: ..."</c> vs.
/// <c>"Document not found in workspace: ..."</c>) and divergent exception types
/// (<see cref="InvalidOperationException"/> vs. <see cref="KeyNotFoundException"/>). On an
/// auto-reload cascade triggered by the execution gate, a caller that captured the solution
/// reference too early could see a <c>Document not found</c> for a file its sibling preview tool
/// had just resolved successfully on the same turn.
/// </para>
/// <para>
/// <see cref="GetDocumentFromFreshSolutionOrThrow"/> centralizes the resolver: it asks the
/// <see cref="IWorkspaceManager"/> for <i>its current</i> snapshot at the moment of the call —
/// never a cached reference — and raises a single consistent <see cref="InvalidOperationException"/>
/// when the file is not in the workspace. Preview tools that need the solution alongside the
/// document get the same snapshot used to resolve the document so subsequent diff / apply steps
/// stay internally consistent.
/// </para>
/// </remarks>
internal static class DocumentResolution
{
    /// <summary>
    /// Re-acquires the current <see cref="Solution"/> from <paramref name="workspace"/> and
    /// resolves <paramref name="filePath"/> to its matching <see cref="Document"/>, returning
    /// both references from the same snapshot. Throws a consistent
    /// <see cref="InvalidOperationException"/> when the file is not part of the workspace
    /// session.
    /// </summary>
    public static (Solution Solution, Document Document) GetDocumentFromFreshSolutionOrThrow(
        IWorkspaceManager workspace,
        string workspaceId,
        string filePath)
    {
        var solution = workspace.GetCurrentSolution(workspaceId);
        return (solution, GetDocumentInSolutionOrThrow(solution, filePath));
    }

    /// <summary>
    /// Resolves <paramref name="filePath"/> against the supplied <paramref name="solution"/>
    /// (no re-acquisition). Use this overload when the caller owns the input snapshot, for example
    /// a batch preflight or a preview operating on the result of an earlier operation. Raises
    /// the same consistent <see cref="InvalidOperationException"/> as the workspace-manager overload.
    /// </summary>
    public static Document GetDocumentInSolutionOrThrow(
        Solution solution,
        string filePath)
    {
        return SymbolResolver.FindDocument(solution, filePath)
            ?? throw new InvalidOperationException($"Document not found: {filePath}");
    }
}
