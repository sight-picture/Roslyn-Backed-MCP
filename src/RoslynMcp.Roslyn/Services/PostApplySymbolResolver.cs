using Microsoft.CodeAnalysis;
using RoslynMcp.Core.Models;
using RoslynMcp.Roslyn.Contracts;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Roslyn.Services;

/// <summary>
/// Rebuilds the <see cref="SymbolDto"/> of a renamed symbol after apply, for
/// <see cref="ApplyResultDto.MutatedSymbol"/>.
/// </summary>
internal static class PostApplySymbolResolver
{
    /// <summary>
    /// Returns the symbol at the hint's declaration position in <paramref name="appliedSolution"/>,
    /// or null if nothing resolves there or it does not carry the expected new name.
    /// </summary>
    public static async Task<SymbolDto?> ResolveAsync(PostApplyRenameHint hint, Solution appliedSolution, CancellationToken ct)
    {
        var symbol = await SymbolResolver.ResolveAtPositionAsync(
            appliedSolution,
            hint.DeclarationFilePath,
            hint.DeclarationLine,
            hint.DeclarationColumn,
            ct).ConfigureAwait(false);

        if (symbol is null)
            return null;

        // The declaration position is stable across renames, so the symbol at the stashed
        // position should now carry the new name. If it doesn't, something else mutated the
        // position — return null rather than emit a misleading rotated handle.
        if (!string.Equals(symbol.Name, hint.ExpectedNewName, StringComparison.Ordinal))
            return null;

        return SymbolMapper.ToDto(symbol, appliedSolution);
    }
}
