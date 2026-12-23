using System.Globalization;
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

    /// <summary>
    /// Compiles the projected solution and refuses any new error or nullable warning, so a preview never stores a
    /// result that breaks the build or loses state the compiler had proven at the original position.
    /// </summary>
    public static async Task<string?> FindIntroducedDiagnosticRefusalAsync(
        Solution baseline, Solution pending, ProjectId changedProject, CancellationToken ct)
    {
        var introduced = await PreviewCompilationDelta.IntroducedDiagnosticsAsync(
            baseline, pending, [changedProject], PreviewCompilationDelta.DocumentKey, BreaksTheOriginal, ct).ConfigureAwait(false);
        if (introduced.Count == 0) return null;

        var findings = introduced
            .Select(finding => $"{finding.Diagnostic.Id}: {finding.Diagnostic.GetMessage(CultureInfo.InvariantCulture)}")
            .Distinct(StringComparer.Ordinal);
        return "Cannot extract: the result would add compiler diagnostics the original does not have (" +
            string.Join("; ", findings) + ").";
    }

    // CS86xx and CS87xx are the nullable-analysis warnings.
    private static bool BreaksTheOriginal(Diagnostic diagnostic) =>
        InterfaceNullableProjection.IsError(diagnostic)
        || (diagnostic.Severity == DiagnosticSeverity.Warning
            && (diagnostic.Id.StartsWith("CS86", StringComparison.Ordinal)
                || diagnostic.Id.StartsWith("CS87", StringComparison.Ordinal)));
}
