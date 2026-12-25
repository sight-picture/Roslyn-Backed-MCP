using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using RoslynMcp.Core.Services;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// Spells a reference to a generated interface so it binds to that exact symbol at the use site:
/// the bare name when it already binds there, otherwise the namespace-qualified name, otherwise the
/// <c>global::</c>-qualified name (an alias or type shadows the first namespace segment).
/// </summary>
internal static class GeneratedInterfaceReference
{
    public static TypeSyntax Spell(INamedTypeSymbol generated, SemanticModel model, int position) =>
        TryCreate(generated, model, position, out var spelling) ? spelling : throw Unspellable(model, position);

    /// <summary>
    /// <see cref="Spell"/> for a generic interface: each of <paramref name="arguments"/> is the syntax to write and the type it
    /// has to bind to at <paramref name="position"/>.
    /// </summary>
    public static TypeSyntax SpellConstructed(
        INamedTypeSymbol generated, IReadOnlyList<(TypeSyntax Syntax, ITypeSymbol Type)> arguments, SemanticModel model, int position) =>
        TrySpell(generated, arguments, model, position, out var spelling) ? spelling : throw Unspellable(model, position);

    private static PublicInvalidOperationException Unspellable(SemanticModel model, int position)
    {
        var tree = model.SyntaxTree;
        var line = tree.GetLineSpan(new TextSpan(position, 0)).StartLinePosition.Line + 1;
        return new PublicInvalidOperationException(
            $"A reference to the generated interface on line {line} of '{Path.GetFileName(tree.FilePath)}' cannot be re-pinned: " +
            "no spelling of the interface binds to it from there (it is visible only through an extern alias, or another type " +
            "of the same name makes it ambiguous). Choose a different interface name, or make the declaring project reachable " +
            "without an extern alias from that file, before previewing again.");
    }

    /// <summary>
    /// <see cref="Spell"/> without the refusal, for a caller that words its own. <c>false</c> means no spelling binds to
    /// <paramref name="generated"/> at <paramref name="position"/> (an extern alias hides the type, or another type of that
    /// name is visible under the global alias): the returned <c>global::</c> spelling then means something else or nothing.
    /// </summary>
    public static bool TryCreate(INamedTypeSymbol generated, SemanticModel model, int position, out TypeSyntax spelling) =>
        TrySpell(generated, [], model, position, out spelling);

    private static bool TrySpell(
        INamedTypeSymbol generated, IReadOnlyList<(TypeSyntax Syntax, ITypeSymbol Type)> arguments, SemanticModel model, int position,
        out TypeSyntax spelling)
    {
        SimpleNameSyntax leaf = Name(generated.Name);
        if (arguments.Count > 0)
        {
            leaf = SyntaxFactory.GenericName(((IdentifierNameSyntax)leaf).Identifier, SyntaxFactory.TypeArgumentList(
                SyntaxFactory.SeparatedList(arguments.Select(argument => argument.Syntax.WithoutTrivia()))));
        }

        TypeSyntax bare = leaf;
        if (Binds(model, position, bare, generated, arguments))
        {
            spelling = bare;
            return true;
        }

        if (generated.ContainingNamespace is { IsGlobalNamespace: false })
        {
            var qualified = Qualify(generated, leaf, global: false);
            if (Binds(model, position, qualified, generated, arguments))
            {
                spelling = qualified;
                return true;
            }
        }

        spelling = Qualify(generated, leaf, global: true);
        return Binds(model, position, spelling, generated, arguments);
    }

    /// <summary>Identity across compilations: a referenced project's symbol is not guaranteed to be the same instance.</summary>
    public static bool IsSame(ISymbol? candidate, INamedTypeSymbol expected) =>
        candidate is INamedTypeSymbol type &&
        (SymbolEqualityComparer.Default.Equals(type, expected) || IsSameAcrossCompilations(type, expected));

    // Same metadata name, same chain of containing types (a nested `Outer.IFoo` is not `IFoo`), and for the
    // outermost type the same namespace and assembly.
    private static bool IsSameAcrossCompilations(INamedTypeSymbol type, INamedTypeSymbol expected)
    {
        if (type.MetadataName != expected.MetadataName) return false;
        if (type.ContainingType is null || expected.ContainingType is null)
        {
            return type.ContainingType is null && expected.ContainingType is null &&
                type.ContainingNamespace.ToDisplayString() == expected.ContainingNamespace.ToDisplayString() &&
                type.ContainingAssembly?.Identity.Name == expected.ContainingAssembly?.Identity.Name;
        }

        return IsSameAcrossCompilations(type.ContainingType, expected.ContainingType);
    }

    private static bool Binds(
        SemanticModel model, int position, TypeSyntax candidate, INamedTypeSymbol generated,
        IReadOnlyList<(TypeSyntax Syntax, ITypeSymbol Type)> arguments)
    {
        var bound = model.GetSpeculativeSymbolInfo(position, candidate, SpeculativeBindingOption.BindAsTypeOrNamespace).Symbol
            as INamedTypeSymbol;
        return bound is not null && IsSame(bound.OriginalDefinition, generated.OriginalDefinition) &&
            (arguments.Count == 0 || bound.TypeArguments.AsEnumerable().SequenceEqual(arguments.Select(argument => argument.Type), SymbolEqualityComparer.Default));
    }

    private static TypeSyntax Qualify(INamedTypeSymbol generated, SimpleNameSyntax leaf, bool global)
    {
        var segments = new Stack<string>();
        for (var ns = generated.ContainingNamespace; ns is { IsGlobalNamespace: false }; ns = ns.ContainingNamespace)
            segments.Push(ns.Name);
        var globalAlias = SyntaxFactory.IdentifierName(SyntaxFactory.Token(SyntaxKind.GlobalKeyword));
        if (segments.Count == 0) return SyntaxFactory.AliasQualifiedName(globalAlias, leaf);

        NameSyntax name = global
            ? SyntaxFactory.AliasQualifiedName(globalAlias, Name(segments.Pop()))
            : Name(segments.Pop());
        while (segments.Count > 0)
            name = SyntaxFactory.QualifiedName(name, Name(segments.Pop()));
        return SyntaxFactory.QualifiedName(name, leaf);
    }

    /// <summary>
    /// An identifier whose text is escaped (<c>@namespace</c>) and whose value is not: a node built from
    /// the escaped text alone would bind to a name that literally contains the '@'.
    /// </summary>
    private static IdentifierNameSyntax Name(string identifier)
    {
        var escaped = SyntaxFacts.GetKeywordKind(identifier) != SyntaxKind.None || SyntaxFacts.GetContextualKeywordKind(identifier) != SyntaxKind.None
            ? "@" + identifier
            : identifier;
        return SyntaxFactory.IdentifierName(SyntaxFactory.Identifier(default, SyntaxKind.IdentifierToken, escaped, identifier, default));
    }

    /// <summary>The interface declared by <paramref name="interfaceDocumentId"/> in <paramref name="solution"/>.</summary>
    public static async Task<INamedTypeSymbol> ResolveGeneratedAsync(Solution solution, DocumentId interfaceDocumentId, CancellationToken ct)
    {
        var document = solution.GetDocument(interfaceDocumentId)
            ?? throw InvalidOperationErrors.Internal("Generated interface document is unavailable.");
        var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false)
            ?? throw InvalidOperationErrors.Internal("Generated interface syntax is unavailable.");
        var model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false)
            ?? throw InvalidOperationErrors.Internal("Generated interface semantic model is unavailable.");
        return model.GetDeclaredSymbol(root.DescendantNodes().OfType<InterfaceDeclarationSyntax>().Single(), ct)
            ?? throw InvalidOperationErrors.Internal("Generated interface symbol is unavailable.");
    }

    /// <summary>
    /// Adds the generated interface to the base list of the type marked by <paramref name="typeMark"/> in
    /// <paramref name="sourceDocumentId"/> (see <see cref="SiblingInterfaceRepin"/>), spelled so it binds at that
    /// declaration. A type that already implements the generated symbol is left alone. The mark is removed.
    /// </summary>
    public static async Task<Solution> AddToBaseListAsync(
        Solution solution, DocumentId sourceDocumentId, SyntaxAnnotation typeMark, DocumentId interfaceDocumentId,
        bool multilineContinuation, CancellationToken ct)
    {
        var generated = await ResolveGeneratedAsync(solution, interfaceDocumentId, ct).ConfigureAwait(false);
        var document = solution.GetDocument(sourceDocumentId)
            ?? throw InvalidOperationErrors.Internal("Source document is unavailable.");
        var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false)
            ?? throw InvalidOperationErrors.Internal("Source syntax is unavailable.");
        var model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false)
            ?? throw InvalidOperationErrors.Internal("Source semantic model is unavailable.");
        var declaration = root.GetAnnotatedNodes(typeMark).OfType<TypeDeclarationSyntax>().Single();
        if (model.GetDeclaredSymbol(declaration, ct) is { } symbol && symbol.Interfaces.Any(i => IsSame(i, generated)))
            return solution.WithDocumentSyntaxRoot(sourceDocumentId, root.ReplaceNode(declaration, declaration.WithoutAnnotations(typeMark)));

        var declared = model.GetDeclaredSymbol(declaration, ct)
            ?? throw InvalidOperationErrors.Internal("Source type symbol is unavailable.");
        // The declaration's own type parameters are in scope from inside its header, not from its start.
        var position = declaration.TypeParameterList?.GreaterThanToken.SpanStart ?? declaration.SpanStart;
        var reference = InterfaceTypeParameters.Of(declared, generated).SpellReference(generated, declared, model, position);
        var updated = InterfaceBaseTypeWriter.AddBaseType(declaration, reference, multilineContinuation);
        return solution.WithDocumentSyntaxRoot(sourceDocumentId, root.ReplaceNode(declaration, updated.WithoutAnnotations(typeMark)));
    }
}
