using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// Keeps <c>extract_method</c> results faithful to the original: chooses the selected statements that can move, and
/// finds the extractions that must be refused. Every <c>Find</c> check returns the client-facing refusal reason, or
/// <see langword="null"/> when the selection passes it.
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
    /// The selected statements that move. A constant or local function that code outside the moved statements uses, and
    /// no moved statement uses, stays in the caller.
    /// </summary>
    public static List<StatementSyntax> SelectMovedStatements(
        SemanticModel model,
        MemberDeclarationSyntax member,
        IReadOnlyList<StatementSyntax> selection,
        CancellationToken ct)
    {
        var moved = selection.ToList();
        bool keptAny;
        do
        {
            // Keeping one declaration can make another one used only by kept code, so repeat until stable.
            keptAny = false;
            foreach (var candidate in moved.ToArray())
            {
                var declared = DeclaredByKeepable(model, candidate, ct);
                if (declared.Length == 0
                    || ReferencedSymbols(model, moved.Where(statement => statement != candidate), ct).Any(declared.Contains)
                    || !ReferencedOutside(model, member, moved, ct).Any(declared.Contains))
                {
                    continue;
                }

                moved.Remove(candidate);
                keptAny = true;
            }
        }
        while (keptAny);

        return moved;
    }

    // Only declarations that can follow the call unchanged: a constant has no runtime effect, a local function is hoisted.
    private static ISymbol[] DeclaredByKeepable(SemanticModel model, StatementSyntax statement, CancellationToken ct) => statement switch
    {
        LocalDeclarationStatementSyntax { IsConst: true } constant => constant.Declaration.Variables
            .Select(variable => model.GetDeclaredSymbol(variable, ct)).OfType<ISymbol>().ToArray(),
        LocalFunctionStatementSyntax function when model.GetDeclaredSymbol(function, ct) is { } symbol => [symbol],
        _ => [],
    };

    /// <summary>
    /// A local or local function that the moved statements declare and other code uses has no declaration left in the
    /// caller, unless the call returns it.
    /// </summary>
    public static string? FindEscapingDeclarationRefusal(
        SemanticModel model,
        MemberDeclarationSyntax member,
        IReadOnlyList<StatementSyntax> moved,
        IReadOnlySet<ISymbol> carried,
        CancellationToken ct)
    {
        var escaping = ReferencedOutside(model, member, moved, ct).FirstOrDefault(symbol =>
            symbol is ILocalSymbol or IMethodSymbol { MethodKind: MethodKind.LocalFunction }
            && !carried.Contains(symbol)
            && symbol.DeclaringSyntaxReferences.Any(declaration =>
                moved.Any(statement => statement.SyntaxTree == declaration.SyntaxTree && statement.Span.Contains(declaration.Span))));
        return escaping is null
            ? null
            : $"Cannot extract: the selection declares '{escaping.Name}', which code outside the moved statements uses, so " +
                "the declaration cannot move into the new method. Leave the declaration out of the selection, or include every use.";
    }

    /// <summary>
    /// <c>ref</c> and <c>out</c> parameters are passed by reference; other parameters and results are emitted by value.
    /// A ref local (writable or readonly) or an <c>in</c> parameter that crosses the selection boundary would become a
    /// copy: writes through the reference are lost and later changes to the referenced storage are not seen. Read-only
    /// use is refused too; writes cannot be detected reliably. A moved ref assignment to a by-reference parameter is
    /// refused because it would rebind only the new method's alias, which compiles.
    /// </summary>
    public static string? FindByReferenceRefusal(
        SemanticModel model,
        MemberDeclarationSyntax member,
        IReadOnlyList<StatementSyntax> moved,
        IReadOnlySet<ISymbol> carried,
        CancellationToken ct)
    {
        var rebound = moved
            .SelectMany(statement => statement.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>())
            .Select(assignment => model.GetOperation(assignment, ct))
            .OfType<ISimpleAssignmentOperation>()
            .Where(assignment => assignment.IsRef)
            .Select(assignment => assignment.Target)
            .OfType<IParameterReferenceOperation>()
            .Select(reference => reference.Parameter)
            .FirstOrDefault(parameter => parameter.RefKind != RefKind.None && IsDeclaredOutside(parameter, member, moved));
        if (rebound is not null)
            return $"Cannot extract: the selection ref-assigns the parameter '{rebound.Name}', which would change only " +
                "the new method's reference and leave the caller on the old storage. Leave the ref assignment in the caller.";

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
        BoundSymbols(model, nodes.SelectMany(node => node.DescendantNodesAndSelf().OfType<SimpleNameSyntax>()), ct);

    private static IEnumerable<ISymbol> ReferencedOutside(
        SemanticModel model, SyntaxNode member, IReadOnlyList<StatementSyntax> moved, CancellationToken ct) =>
        BoundSymbols(
            model,
            member.DescendantNodes().OfType<SimpleNameSyntax>()
                .Where(name => !moved.Any(statement => statement.Span.Contains(name.Span))),
            ct);

    private static IEnumerable<ISymbol> BoundSymbols(SemanticModel model, IEnumerable<SimpleNameSyntax> names, CancellationToken ct) =>
        names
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

    // The CS86xx and CS87xx ranges hold the nullable-analysis warnings and a few others, such as CS8656 (a readonly
    // member copying `this`). A new one of either kind means the result does not behave like the original.
    private static bool BreaksTheOriginal(Diagnostic diagnostic) =>
        InterfaceNullableProjection.IsError(diagnostic)
        || (diagnostic.Severity == DiagnosticSeverity.Warning
            && (diagnostic.Id.StartsWith("CS86", StringComparison.Ordinal)
                || diagnostic.Id.StartsWith("CS87", StringComparison.Ordinal)));
}
