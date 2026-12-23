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
    /// Parameters and results are emitted by value. A ref local (writable or readonly) or an <c>in</c> parameter that
    /// crosses the selection boundary would become a copy: writes through the reference are lost and later changes to
    /// the referenced storage are not seen. Read-only use is refused too; writes cannot be detected reliably.
    /// </summary>
    public static string? FindByReferenceRefusal(
        SemanticModel model,
        MemberDeclarationSyntax member,
        IReadOnlyList<StatementSyntax> moved,
        IReadOnlySet<ISymbol> carried,
        CancellationToken ct)
    {
        var copied = carried
            .Concat(ReferencedSymbols(model, moved, ct).Where(symbol => IsDeclaredOutside(symbol, member, moved)))
            .FirstOrDefault(IsReadThroughReference);
        return copied is null
            ? null
            : $"Cannot extract: '{copied.Name}' refers to its storage by reference, and the extracted method would receive " +
                "or return a copy of the value. Select the whole lifetime of the reference, or copy it into a local first.";
    }

    private static bool IsReadThroughReference(ISymbol symbol) => symbol switch
    {
        ILocalSymbol local => local.RefKind != RefKind.None,
        IParameterSymbol parameter => parameter.RefKind is RefKind.In or RefKind.RefReadOnlyParameter,
        _ => false,
    };

    /// <summary>
    /// The extracted method is a sibling of the enclosing member, so it sees nothing that member declares unless the
    /// declaration moves with the selection or is carried in. A name left behind fails to bind, or binds to a member of
    /// the same name and silently changes behavior. Symbols are compared, never names.
    /// </summary>
    public static string? FindUncarriedSymbolRefusal(
        SemanticModel model,
        MemberDeclarationSyntax member,
        IReadOnlyList<StatementSyntax> moved,
        IReadOnlySet<ISymbol> carried,
        CancellationToken ct)
    {
        foreach (var symbol in ReferencedSymbols(model, moved, ct))
        {
            if (carried.Contains(symbol) || !IsDeclaredOutside(symbol, member, moved)) continue;
            if (DescribeMemberScoped(symbol) is not { } kind) continue;

            return $"Cannot extract: the selection uses the {kind} '{symbol.Name}', which is declared in the enclosing " +
                "method outside the selection and would not reach the extracted method. Include its declaration in the selection.";
        }

        return null;
    }

    private static IEnumerable<ISymbol> ReferencedSymbols(SemanticModel model, IEnumerable<SyntaxNode> nodes, CancellationToken ct) =>
        nodes.SelectMany(node => node.DescendantNodesAndSelf().OfType<SimpleNameSyntax>())
            // A named-argument label binds to a parameter of the callee; it is not a read of that parameter.
            .Where(name => name.Parent is not NameColonSyntax)
            .SelectMany(name =>
            {
                var info = model.GetSymbolInfo(name, ct);
                return info.Symbol is { } symbol ? [symbol] : info.CandidateSymbols;
            })
            .Select(symbol => symbol.OriginalDefinition);

    private static bool IsDeclaredOutside(ISymbol symbol, SyntaxNode member, IReadOnlyList<StatementSyntax> moved) =>
        symbol.DeclaringSyntaxReferences.Any(declaration =>
            declaration.SyntaxTree == member.SyntaxTree
            && member.Span.Contains(declaration.Span)
            && !moved.Any(statement => statement.Span.Contains(declaration.Span)));

    // Null for every symbol kind that stays visible from a sibling member.
    private static string? DescribeMemberScoped(ISymbol symbol) => symbol switch
    {
        ILocalSymbol => "local",
        IMethodSymbol { MethodKind: MethodKind.LocalFunction } => "local function",
        IParameterSymbol => "parameter",
        ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Method } => "type parameter",
        _ => null,
    };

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
