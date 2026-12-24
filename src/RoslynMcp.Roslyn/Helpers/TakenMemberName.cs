using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// Whether a name that a preview wants to give a new method is already spoken for. Adding a member of a taken name can
/// silently rebind existing calls to the new method, or bind the new call to something else, and both compile.
/// </summary>
internal static class TakenMemberName
{
    /// <summary>
    /// True when some declaration of <paramref name="owner"/> already sees a member of that name (declared, inherited,
    /// of a containing type, imported by that file's <c>using static</c> or a primary constructor parameter). With
    /// <paramref name="includeExtensions"/>, an applicable extension method counts too: an instance method wins over it.
    /// </summary>
    public static bool IsVisibleInOwner(
        Compilation compilation, INamedTypeSymbol owner, string name, bool includeExtensions, CancellationToken ct)
    {
        foreach (var reference in owner.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax(ct) is not TypeDeclarationSyntax part) continue;
            var model = compilation.GetSemanticModel(part.SyntaxTree);
            // Just inside the opening brace the type's members are in scope and no method's locals hide them; at the
            // closing brace the lookup is already outside the type.
            var position = part.OpenBraceToken.IsKind(SyntaxKind.None)
                ? part.SemicolonToken.SpanStart
                : part.OpenBraceToken.Span.End;
            if (model.LookupSymbols(position, name: name).Any(symbol => IsMember(symbol) || symbol is IParameterSymbol)
                || (includeExtensions && model.LookupSymbols(position, owner, name, includeReducedExtensionMethods: true)
                    .Any(IsMember)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// True when a local, parameter, range variable or local function of that name is in scope at
    /// <paramref name="position"/>, so a call written there would not reach a method. Declarations inside
    /// <paramref name="moved"/> leave that scope with the statements.
    /// </summary>
    public static bool IsLocalNameAt(SemanticModel model, int position, string name, IReadOnlyList<StatementSyntax> moved) =>
        model.LookupSymbols(position, name: name).Any(symbol =>
            symbol is ILocalSymbol or IParameterSymbol or IRangeVariableSymbol
                or IMethodSymbol { MethodKind: MethodKind.LocalFunction }
            && !symbol.DeclaringSyntaxReferences.Any(declaration =>
                moved.Any(statement => statement.SyntaxTree == declaration.SyntaxTree && statement.Span.Contains(declaration.Span))));

    /// <summary>
    /// For a helper that code outside <paramref name="owner"/> can see: true when a derived type, or a file that imports
    /// the owner with <c>using static</c>, already calls something else by that unqualified name.
    /// </summary>
    public static async Task<bool> IsBoundOutsideOwnerAsync(
        Solution solution, INamedTypeSymbol owner, string name, CancellationToken ct)
    {
        IEnumerable<INamedTypeSymbol> derived = owner.TypeKind == TypeKind.Interface
            ? await SymbolFinder.FindDerivedInterfacesAsync(owner, solution, transitive: true, cancellationToken: ct)
                .ConfigureAwait(false)
            : await SymbolFinder.FindDerivedClassesAsync(owner, solution, transitive: true, cancellationToken: ct)
                .ConfigureAwait(false);
        foreach (var type in derived)
        {
            foreach (var reference in type.DeclaringSyntaxReferences)
            {
                var part = await reference.GetSyntaxAsync(ct).ConfigureAwait(false);
                if (solution.GetDocument(part.SyntaxTree) is not { } document) continue;
                var model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
                // Only a member of a type between the call and the derived type keeps it away from the helper.
                if (model is not null && CallsSomethingElse(model, part, name, part, ct)) return true;
            }
        }

        var ownerProject = solution.GetDocument(owner.DeclaringSyntaxReferences[0].SyntaxTree)?.Project.Id;
        if (ownerProject is null) return false;
        var projects = solution.GetProjectDependencyGraph()
            .GetProjectsThatTransitivelyDependOnThisProject(ownerProject)
            .Append(ownerProject);
        foreach (var projectId in projects)
        {
            if (solution.GetProject(projectId) is not { } project) continue;
            if (await project.GetCompilationAsync(ct).ConfigureAwait(false) is not { } compilation) continue;
            if (await ImportersCallSomethingElseAsync(compilation, owner, name, ct).ConfigureAwait(false)) return true;
        }

        return false;
    }

    private static async Task<bool> ImportersCallSomethingElseAsync(
        Compilation compilation, INamedTypeSymbol owner, string name, CancellationToken ct)
    {
        var ownerId = owner.OriginalDefinition.GetDocumentationCommentId();
        var importers = new List<(SemanticModel Model, SyntaxNode Root)>();
        var trees = new List<(SemanticModel Model, SyntaxNode Root)>();
        var importedEverywhere = false;
        foreach (var tree in compilation.SyntaxTrees)
        {
            var root = await tree.GetRootAsync(ct).ConfigureAwait(false);
            var model = compilation.GetSemanticModel(tree);
            trees.Add((model, root));
            var imports = root.DescendantNodes(node => node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
                .OfType<UsingDirectiveSyntax>()
                .Where(directive => directive.StaticKeyword.IsKind(SyntaxKind.StaticKeyword)
                    && model.GetSymbolInfo(directive.NamespaceOrType, ct).Symbol is INamedTypeSymbol imported
                    && imported.OriginalDefinition.GetDocumentationCommentId() == ownerId
                    && imported.ContainingAssembly.Name == owner.ContainingAssembly.Name)
                .ToList();
            if (imports.Count == 0) continue;
            importers.Add((model, root));
            importedEverywhere |= imports.Any(directive => directive.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword));
        }

        return (importedEverywhere ? trees : importers)
            .Any(tree => CallsSomethingElse(tree.Model, tree.Root, name, outermost: null, ct));
    }

    // An unqualified name under `scope` that binds to a member which is not declared by a type enclosing the name
    // (no further out than `outermost`, when given): the new helper could take that binding over.
    private static bool CallsSomethingElse(
        SemanticModel model, SyntaxNode scope, string name, SyntaxNode? outermost, CancellationToken ct) =>
        scope.DescendantNodes().OfType<SimpleNameSyntax>()
            .Where(node => node.Identifier.ValueText == name && IsUnqualified(node))
            .Any(node =>
            {
                var info = model.GetSymbolInfo(node, ct);
                var bound = info.Symbol is { } symbol ? [symbol] : info.CandidateSymbols;
                var enclosing = node.Ancestors().OfType<TypeDeclarationSyntax>()
                    .Where(type => outermost is null || outermost.Span.Contains(type.Span))
                    .Select(type => model.GetDeclaredSymbol(type, ct))
                    .ToList();
                return bound.Any(candidate => IsMember(candidate)
                    && !enclosing.Contains(candidate.ContainingType?.OriginalDefinition, SymbolEqualityComparer.Default));
            });

    private static bool IsUnqualified(SimpleNameSyntax name) => name.Parent switch
    {
        MemberAccessExpressionSyntax access => access.Name != name,
        MemberBindingExpressionSyntax => false,
        QualifiedNameSyntax qualified => qualified.Right != name,
        AliasQualifiedNameSyntax => false,
        NameColonSyntax or NameEqualsSyntax => false,
        _ => true,
    };

    private static bool IsMember(ISymbol symbol) =>
        symbol.Kind is SymbolKind.Property or SymbolKind.Field or SymbolKind.Event
        || symbol is IMethodSymbol { MethodKind: not MethodKind.LocalFunction };
}
