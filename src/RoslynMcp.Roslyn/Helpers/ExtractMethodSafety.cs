using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// The extractions <c>extract_method</c> must refuse because the result would not preserve the original.
/// Every check returns the client-facing refusal reason, or <see langword="null"/> when the selection passes it.
/// </summary>
internal static class ExtractMethodSafety
{
    /// <summary>
    /// A using declaration disposes at the end of its block. Moving it while statements stay behind it in that block
    /// would dispose when the new method returns, before those statements run.
    /// </summary>
    public static string? FindUsingDeclarationRefusal(IReadOnlyList<StatementSyntax> selection, BlockSyntax parentBlock)
    {
        var usingDeclaration = selection.OfType<LocalDeclarationStatementSyntax>()
            .FirstOrDefault(declaration => declaration.UsingKeyword.IsKind(SyntaxKind.UsingKeyword));
        if (usingDeclaration is null) return null;

        var remaining = parentBlock.Statements.Skip(parentBlock.Statements.IndexOf(selection[^1]) + 1);
        if (remaining.All(statement => statement is LocalFunctionStatementSyntax)) return null;

        return $"Cannot extract: the using declaration of '{usingDeclaration.Declaration.Variables[0].Identifier.ValueText}' " +
            "would be disposed when the extracted method returns, before the statements that follow the selection. " +
            "Extend the selection to the end of the block, or convert the declaration to a using statement.";
    }
}
