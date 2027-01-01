using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// The method type parameters that code moved into a new sibling method loses the scope of, and how the new method
/// declares them and its callers pass them.
/// </summary>
internal static class CarriedTypeParameters
{
    /// <summary>
    /// The type parameters of the methods and local functions enclosing <paramref name="moved"/> that the moved syntax
    /// or the new signature refers to, outermost method first. A local function that moves keeps its own.
    /// </summary>
    public static IReadOnlyList<ITypeParameterSymbol> Collect(
        SemanticModel model, IReadOnlyList<SyntaxNode> moved, IEnumerable<ITypeSymbol?> signatureTypes, CancellationToken ct)
    {
        var visited = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        var carried = new List<(ITypeParameterSymbol Parameter, int OwnerStart)>();

        void Visit(ITypeSymbol? type)
        {
            if (type is null || !visited.Add(type)) return;
            switch (type)
            {
                case ITypeParameterSymbol parameter:
                    var owner = parameter.DeclaringSyntaxReferences
                        .Select(reference => reference.GetSyntax(ct).Parent?.Parent)
                        .FirstOrDefault(node => moved[0].Ancestors().Any(ancestor => ancestor == node));
                    if (parameter.TypeParameterKind != TypeParameterKind.Method || owner is null) return;
                    carried.Add((parameter, owner.SpanStart));
                    foreach (var constraint in parameter.ConstraintTypes) Visit(constraint);
                    break;
                case INamedTypeSymbol named:
                    Visit(named.ContainingType);
                    foreach (var argument in named.TypeArguments) Visit(argument);
                    break;
                case IArrayTypeSymbol array:
                    Visit(array.ElementType);
                    break;
                case IPointerTypeSymbol pointer:
                    Visit(pointer.PointedAtType);
                    break;
                case IFunctionPointerTypeSymbol function:
                    Visit(function.Signature.ReturnType);
                    foreach (var parameter in function.Signature.Parameters) Visit(parameter.Type);
                    break;
            }
        }

        foreach (var type in signatureTypes) Visit(type);

        // The symbols as bound: their original definitions would drop the type arguments.
        var names = moved.SelectMany(node => node.DescendantNodesAndSelf().OfType<SimpleNameSyntax>());
        foreach (var symbol in ExtractMethodSafety.BoundSymbolsAsWritten(model, names, ct))
        {
            switch (symbol)
            {
                case ITypeSymbol type:
                    Visit(type);
                    break;
                case IMethodSymbol method:
                    Visit(method.ContainingType);
                    foreach (var argument in method.TypeArguments) Visit(argument);
                    break;
                case IFieldSymbol or IPropertySymbol or IEventSymbol:
                    Visit(symbol.ContainingType);
                    break;
            }
        }

        return carried.OrderBy(entry => entry.OwnerStart).ThenBy(entry => entry.Parameter.Ordinal)
            .Select(entry => entry.Parameter)
            .ToList();
    }

    /// <summary>
    /// An attribute on a type parameter can state a contract, such as the members trimming must keep, which the new
    /// method would not repeat.
    /// </summary>
    public static string? FindAttributeRefusal(IReadOnlyList<ITypeParameterSymbol> carried) =>
        carried.FirstOrDefault(parameter => !parameter.GetAttributes().IsEmpty) is { } attributed
            ? $"Cannot extract: the extracted code uses the type parameter '{attributed.Name}', whose attributes the new " +
              "method would not keep. Select code that does not use it."
            : null;

    /// <summary>Gives <paramref name="method"/> the carried type parameters and their constraints.</summary>
    public static MethodDeclarationSyntax Declare(
        MethodDeclarationSyntax method, IReadOnlyList<ITypeParameterSymbol> carried, SemanticModel model, int position)
    {
        if (carried.Count == 0) return method;

        var format = SymbolDisplayFormat.MinimallyQualifiedFormat.AddMiscellaneousOptions(
            SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);
        return method
            .WithTypeParameterList(SyntaxFactory.TypeParameterList(SyntaxFactory.SeparatedList(
                carried.Select(parameter => SyntaxFactory.TypeParameter(IdentifierValidation.EscapeVariableName(parameter.Name))))))
            .WithConstraintClauses(ConstraintClauses(carried, type => type.ToMinimalDisplayString(model, position, format)));
    }

    /// <summary>The name a call uses: the type arguments are written out, since not every call can infer them.</summary>
    public static SimpleNameSyntax CallName(SyntaxToken methodName, IReadOnlyList<ITypeParameterSymbol> carried) =>
        carried.Count == 0
            ? SyntaxFactory.IdentifierName(methodName)
            : SyntaxFactory.GenericName(methodName, SyntaxFactory.TypeArgumentList(SyntaxFactory.SeparatedList<TypeSyntax>(
                carried.Select(parameter => SyntaxFactory.IdentifierName(IdentifierValidation.EscapeVariableName(parameter.Name))))));

    /// <summary>Constraint clauses rebuilt from symbols, for a declaration whose source clauses cannot be copied.</summary>
    public static SyntaxList<TypeParameterConstraintClauseSyntax> ConstraintClauses(
        IEnumerable<ITypeParameterSymbol> parameters, Func<ITypeSymbol, string> formatType)
    {
        var clauses = new List<TypeParameterConstraintClauseSyntax>();
        foreach (var parameter in parameters)
        {
            // Source order: class/struct/unmanaged, notnull, type constraints, new(), allows ref struct.
            var constraints = new List<TypeParameterConstraintSyntax>();
            if (parameter.HasReferenceTypeConstraint)
            {
                var reference = SyntaxFactory.ClassOrStructConstraint(SyntaxKind.ClassConstraint);
                constraints.Add(parameter.ReferenceTypeConstraintNullableAnnotation == NullableAnnotation.Annotated
                    ? reference.WithQuestionToken(SyntaxFactory.Token(SyntaxKind.QuestionToken))
                    : reference);
            }

            if (parameter.HasUnmanagedTypeConstraint) constraints.Add(SyntaxFactory.TypeConstraint(SyntaxFactory.IdentifierName("unmanaged")));
            else if (parameter.HasValueTypeConstraint) constraints.Add(SyntaxFactory.ClassOrStructConstraint(SyntaxKind.StructConstraint));
            if (parameter.HasNotNullConstraint) constraints.Add(SyntaxFactory.TypeConstraint(SyntaxFactory.IdentifierName("notnull")));
            constraints.AddRange(parameter.ConstraintTypes.Select(type =>
                SyntaxFactory.TypeConstraint(SyntaxFactory.ParseTypeName(formatType(type)))));
            if (parameter.HasConstructorConstraint && !parameter.HasValueTypeConstraint && !parameter.HasUnmanagedTypeConstraint)
                constraints.Add(SyntaxFactory.ConstructorConstraint());
            if (parameter.AllowsRefLikeType)
                constraints.Add(SyntaxFactory.AllowsConstraintClause(SyntaxFactory.SingletonSeparatedList<AllowsConstraintSyntax>(SyntaxFactory.RefStructConstraint())));
            if (constraints.Count > 0)
            {
                clauses.Add(SyntaxFactory.TypeParameterConstraintClause(SyntaxFactory.IdentifierName(IdentifierValidation.EscapeVariableName(parameter.Name)))
                    .WithConstraints(SyntaxFactory.SeparatedList(constraints)));
            }
        }

        return SyntaxFactory.List(clauses);
    }
}
