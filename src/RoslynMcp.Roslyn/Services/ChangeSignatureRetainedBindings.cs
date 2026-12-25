using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using RoslynMcp.Core.Services;

namespace RoslynMcp.Roslyn.Services;

/// <summary>
/// Verifies bindings that a parameter-list edit can change without any compiler diagnostic: a
/// reference spelled like a removed or added parameter, and the <c>Deconstruct</c> method that a
/// deconstruction or positional pattern selects (a record's synthesized one included). A node the edit
/// removed has nothing left to verify.
/// </summary>
internal sealed class ChangeSignatureRetainedBindings
{
    internal const string Tag = "signature-retained";

    private readonly HashSet<string> _changedNames = new(StringComparer.Ordinal);
    private readonly HashSet<string> _positionalNames = new(StringComparer.Ordinal);

    internal sealed record Entry(SyntaxAnnotation Annotation, SyntaxNode OriginalNode, string Identity);

    /// <summary>Records the parameter names one declaration loses or gains. Call before any <see cref="Collect"/>.</summary>
    /// <param name="positionalRecord">The list is a record's, so each parameter may back a synthesized property.</param>
    internal void Track(ParameterListSyntax original, ParameterListSyntax updated, bool positionalRecord)
    {
        var names = original.Parameters.Select(p => p.Identifier.ValueText).ToHashSet(StringComparer.Ordinal);
        names.SymmetricExceptWith(updated.Parameters.Select(p => p.Identifier.ValueText));
        _changedNames.UnionWith(names);
        if (positionalRecord) _positionalNames.UnionWith(names);
    }

    /// <summary>Returns the binding to verify at <paramref name="node"/>, or null when it has none. Safe to call concurrently.</summary>
    internal Entry? Collect(SyntaxNode node, SemanticModel model, Func<IMethodSymbol, string> methodIdentity, CancellationToken ct)
    {
        var identity = Identity(node, model, methodIdentity, ct);
        return identity is null ? null : new Entry(new SyntaxAnnotation(Tag), node, identity);
    }

    internal async Task VerifyAsync(
        Solution candidate, Dictionary<DocumentId, List<Entry>> entries,
        Func<IMethodSymbol, string> methodIdentity, CancellationToken ct)
    {
        foreach (var (documentId, documentEntries) in entries)
        {
            ct.ThrowIfCancellationRequested();
            var document = candidate.GetDocument(documentId)!;
            var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
            var model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
            if (root is null || model is null)
                throw new PublicInvalidOperationException("The candidate semantic model is unavailable.");
            // A generated constructor copy carries the original annotations, so one can mark several nodes.
            var annotated = root.GetAnnotatedNodes(Tag)
                .SelectMany(node => node.GetAnnotations(Tag).Select(annotation => (annotation, node)))
                .ToLookup(pair => pair.annotation, pair => pair.node);
            foreach (var entry in documentEntries)
            {
                IEnumerable<SyntaxNode> nodes = ReferenceEquals(entry.OriginalNode.SyntaxTree, root.SyntaxTree)
                    ? [entry.OriginalNode] : annotated[entry.Annotation];
                foreach (var node in nodes)
                {
                    if (Identity(node, model, methodIdentity, ct) == entry.Identity) continue;
                    throw new PublicInvalidOperationException(node switch
                    {
                        SimpleNameSyntax name when _positionalNames.Contains(name.Identifier.ValueText)
                            && entry.Identity.StartsWith(nameof(SymbolKind.Property) + ":", StringComparison.Ordinal) =>
                            "The requested signature change removes or replaces the positional property " +
                            $"'{name.Identifier.ValueText}' that an existing reader, 'with' expression or property " +
                            "pattern uses. Rewrite that use first.",
                        SimpleNameSyntax name =>
                            $"The requested signature change would bind an existing reference to '{name.Identifier.ValueText}' " +
                            "to a different symbol. Rename or qualify the conflicting reference first.",
                        _ => "The requested signature change alters the Deconstruct method or parameter order that a " +
                             "deconstruction or positional pattern uses. Rewrite that site first.",
                    });
                }
            }
        }
    }

    private string? Identity(SyntaxNode node, SemanticModel model, Func<IMethodSymbol, string> methodIdentity, CancellationToken ct)
    {
        switch (node)
        {
            case SimpleNameSyntax name when _changedNames.Contains(name.Identifier.ValueText):
                return SymbolIdentity(model.GetSymbolInfo(name, ct).Symbol, methodIdentity);
            case AssignmentExpressionSyntax { Left: TupleExpressionSyntax or DeclarationExpressionSyntax } assignment
                when assignment.IsKind(SyntaxKind.SimpleAssignmentExpression):
                return DeconstructionIdentity(model.GetDeconstructionInfo(assignment), methodIdentity);
            case ForEachVariableStatementSyntax loop:
                return DeconstructionIdentity(model.GetDeconstructionInfo(loop), methodIdentity);
            // Every pattern hangs off one of these three. `var (a, b)` has no operation of its own, so the
            // whole pattern is read from its root.
            case IsPatternExpressionSyntax:
                return PatternIdentity((model.GetOperation(node, ct) as IIsPatternOperation)?.Pattern, methodIdentity);
            case CasePatternSwitchLabelSyntax:
                return PatternIdentity((model.GetOperation(node, ct) as IPatternCaseClauseOperation)?.Pattern, methodIdentity);
            case SwitchExpressionArmSyntax:
                return PatternIdentity((model.GetOperation(node, ct) as ISwitchExpressionArmOperation)?.Pattern, methodIdentity);
            default:
                return null;
        }
    }

    // Locals, range variables and lambda parameters are declared inside the body; a parameter-list edit cannot take them over.
    private static string? SymbolIdentity(ISymbol? symbol, Func<IMethodSymbol, string> methodIdentity) => symbol switch
    {
        null or ILocalSymbol or IRangeVariableSymbol or ILabelSymbol => null,
        IParameterSymbol { ContainingSymbol: IMethodSymbol { MethodKind: MethodKind.AnonymousFunction } } => null,
        IParameterSymbol { ContainingSymbol: IMethodSymbol owner } parameter =>
            "parameter:" + methodIdentity(owner) + ":" + parameter.Name,
        // Overload selection is verified as a call binding; the signature itself may legitimately change here.
        IMethodSymbol method => "method:" + method.ContainingAssembly?.Identity + ":"
            + method.ContainingType?.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + ":" + method.Name,
        ITypeParameterSymbol type => "type-parameter:" + type.Ordinal + ":" + type.Name,
        _ => symbol.Kind + ":" + symbol.ContainingAssembly?.Identity + ":"
            + symbol.ContainingType?.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + ":"
            + symbol.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
    };

    private static string? DeconstructionIdentity(DeconstructionInfo info, Func<IMethodSymbol, string> methodIdentity)
    {
        var method = info.Method is null ? null : DeconstructIdentity(info.Method, methodIdentity);
        var nested = info.Nested.IsDefaultOrEmpty
            ? [] : info.Nested.Select(child => DeconstructionIdentity(child, methodIdentity)).ToArray();
        return method is null && nested.All(child => child is null) ? null : method + "[" + string.Join(";", nested) + "]";
    }

    private static string? PatternIdentity(IPatternOperation? pattern, Func<IMethodSymbol, string> methodIdentity)
    {
        var methods = pattern?.DescendantsAndSelf().OfType<IRecursivePatternOperation>()
            .Select(p => p.DeconstructSymbol is IMethodSymbol method ? DeconstructIdentity(method, methodIdentity) : null)
            .ToArray();
        return methods is null || methods.All(method => method is null) ? null : string.Join(";", methods);
    }

    // Deconstruction is positional: the same method with reordered out parameters assigns different values.
    private static string DeconstructIdentity(IMethodSymbol method, Func<IMethodSymbol, string> methodIdentity) =>
        methodIdentity(method) + "(" + string.Join(",", method.Parameters.Select(p =>
            p.Name + ":" + p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))) + ")";
}
