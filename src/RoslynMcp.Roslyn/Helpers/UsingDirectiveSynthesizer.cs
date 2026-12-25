using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoslynMcp.Core.Services;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// Shared using-directive synthesis for refactors that emit a new interface file from an
/// existing symbol. Consumers: <c>InterfaceExtractionService.BuildInterfaceFile</c> and
/// <c>CrossProjectRefactoringService.CreateInterfaceCompilationUnit</c>. Raw cross-project type
/// move does not use this helper (it copies source usings verbatim via
/// <c>MovedDeclarationFileWriter</c>). Merges the semantically-required namespaces with the
/// source file's using block: keeps source-file aliases and static usings, and keeps global
/// namespace and static imports only when the receiving project differs (same-project globals are
/// already in scope). A global alias is never copied as global: see <c>SelectVisibleAliasUsings</c>.
/// Adds plain-<c>using</c> directives for required namespaces that are not already supplied by
/// a source or destination-project global using, and drops unrelated plain source-file usings.
/// Copied globals always precede non-global usings (CS8915).
/// </summary>
internal static class UsingDirectiveSynthesizer
{
    public static SyntaxList<UsingDirectiveSyntax> BuildUsingDirectives(
        IEnumerable<UsingDirectiveSyntax> sourceUsings,
        IReadOnlyCollection<string> requiredNamespaces,
        bool preserveGlobalUsings,
        IReadOnlyCollection<string> destinationGlobalPlainNamespaces,
        SemanticModel? sourceSemanticModel,
        CancellationToken ct)
    {
        var result = new List<UsingDirectiveSyntax>();
        var requiredKeys = requiredNamespaces.Select(NamespaceNameIdentity.Of).ToHashSet(StringComparer.Ordinal);
        var alreadyAddedPlainNamespaces = new HashSet<string>(
            destinationGlobalPlainNamespaces.Select(NamespaceNameIdentity.Of), StringComparer.Ordinal);

        PreserveSpecialAndRequiredSourceUsings(
            sourceUsings,
            requiredKeys,
            preserveGlobalUsings,
            sourceSemanticModel,
            ct,
            result,
            alreadyAddedPlainNamespaces);
        AddMissingRequiredUsingDirectives(requiredNamespaces, alreadyAddedPlainNamespaces, result);
        return SortUsingDirectives(result);
    }

    /// <summary>
    /// Lifts the alias directives the projected signatures use, and the alias-qualified imports visible to any declaration
    /// that contributed them: a partial type's members may be written in files other than <paramref name="sourceRoot"/>.
    /// Every alias is emitted for the interface file alone, and none under a name the receiving project declares globally.
    /// </summary>
    public static (IReadOnlyList<UsingDirectiveSyntax> SourceUsings, IReadOnlyList<UsingDirectiveSyntax> QualifiedNamespaceUsings)
        SelectVisibleAliasUsings(CompilationUnitSyntax sourceRoot, TypeDeclarationSyntax typeDeclaration,
            IReadOnlyCollection<MemberDeclarationSyntax> contributingDeclarations,
            IReadOnlyCollection<UsingDirectiveSyntax> referencedAliases, IReadOnlyCollection<string> receivingAliasNames,
            IReadOnlyCollection<ITypeSymbol> referencedUnqualifiedTypes,
            SemanticModel sourceSemanticModel, CancellationToken ct)
    {
        // Another file's comments and conditional directives do not belong in the interface file.
        UsingDirectiveSyntax Lift(UsingDirectiveSyntax directive) =>
            directive.SyntaxTree == sourceRoot.SyntaxTree ? directive : directive.WithoutTrivia();

        // A referenced alias, or one the receiving project declares globally, replaces any other directive of that name.
        var referencedNames = referencedAliases.Select(directive => directive.Alias!.Name.Identifier.ValueText)
            .ToHashSet(StringComparer.Ordinal);
        var sourceUsings = sourceRoot.Usings
            .Where(directive => directive.Alias is not { } alias || referencedAliases.Contains(directive)
                || !referencedNames.Contains(alias.Name.Identifier.ValueText)
                    && !receivingAliasNames.Contains(alias.Name.Identifier.ValueText))
            .Select(directive => directive.Alias is null ? directive : WithoutGlobalKeyword(directive))
            .Concat(referencedAliases.Except(sourceRoot.Usings).Select(Lift)).ToArray();

        var declarations = contributingDeclarations.Prepend<SyntaxNode>(typeDeclaration).ToArray();
        var qualifiedNamespaceUsings = declarations
            .SelectMany(declaration => declaration.Ancestors().OfType<BaseNamespaceDeclarationSyntax>()) // Nearest scope first.
            .SelectMany(scope => scope.Usings)
            .Concat(sourceRoot.Usings)
            .Concat(declarations.SelectMany(declaration => CompilationUnitOf(declaration, ct)?.Usings ?? default))
            .Distinct()
            .Where(directive =>
            {
                if (directive.Alias is not null || directive.Name is not { } name
                    || !name.DescendantNodesAndSelf().OfType<AliasQualifiedNameSyntax>().Any()) return false;
                var model = sourceSemanticModel.Compilation.GetSemanticModel(directive.SyntaxTree);
                // The source root's own static imports are already among the source usings.
                return directive.StaticKeyword.IsKind(SyntaxKind.StaticKeyword)
                    ? directive.Parent != sourceRoot
                        && model.GetSymbolInfo(name, ct).Symbol is INamedTypeSymbol importedType
                        && referencedUnqualifiedTypes.OfType<INamedTypeSymbol>()
                            .Any(type => SymbolEqualityComparer.Default.Equals(type.ContainingType, importedType))
                    // A type a global reference also supplies binds through the plain using; repeating it here is CS0105.
                    : model.GetSymbolInfo(name, ct).Symbol is INamespaceSymbol importedNamespace
                        && referencedUnqualifiedTypes.Any(type => SymbolEqualityComparer.Default.Equals(type.ContainingNamespace, importedNamespace)
                            && !HasGlobalReference(sourceSemanticModel.Compilation, type));
            })
            .DistinctBy(directive => (directive.StaticKeyword.RawKind, Name: directive.Name!.ToString()))
            .Select(Lift);
        return (sourceUsings, qualifiedNamespaceUsings.ToArray());
    }

    /// <summary>The directive scoped to the file it is written in; a local directive is returned as it is.</summary>
    public static UsingDirectiveSyntax WithoutGlobalKeyword(UsingDirectiveSyntax directive) =>
        IsGlobalUsingDirective(directive) ? directive.WithoutTrivia().WithGlobalKeyword(default) : directive;

    // FullyQualifiedFormat alone drops reference nullability, so `List<string?>` and `List<string>` would compare equal.
    private static readonly SymbolDisplayFormat _aliasTargetFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    /// <summary>
    /// What an alias binds, comparable across compilations: the fully qualified target including reference nullability,
    /// tuple element names and native-integer spelling.
    /// </summary>
    public static string AliasTargetIdentity(INamespaceOrTypeSymbol target) => target.ToDisplayString(_aliasTargetFormat);

    /// <summary>Each global alias a project declares, by name, with its <see cref="AliasTargetIdentity"/>.</summary>
    public static IReadOnlyDictionary<string, string> GetGlobalAliases(Compilation compilation, CancellationToken ct)
    {
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var tree in compilation.SyntaxTrees)
        {
            if (tree.GetRoot(ct) is not CompilationUnitSyntax root) continue;
            foreach (var directive in root.Usings.Where(directive => directive.Alias is not null && IsGlobalUsingDirective(directive)))
            {
                if (compilation.GetSemanticModel(tree).GetDeclaredSymbol(directive, ct) is { } alias)
                    aliases[alias.Name] = AliasTargetIdentity(alias.Target);
            }
        }

        return aliases;
    }

    /// <summary>Whether <paramref name="type"/> is reachable without an extern alias, so a plain using binds it.</summary>
    public static bool HasGlobalReference(Compilation compilation, ITypeSymbol type)
    {
        if (SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, compilation.Assembly)) return true;
        var matching = compilation.References.Where(reference =>
            SymbolEqualityComparer.Default.Equals(compilation.GetAssemblyOrModuleSymbol(reference), type.ContainingAssembly));
        return !matching.Any() || matching.Any(reference => reference.Properties.Aliases.IsDefaultOrEmpty
            || reference.Properties.Aliases.Contains("global"));
    }

    private static CompilationUnitSyntax? CompilationUnitOf(SyntaxNode node, CancellationToken ct) =>
        node.SyntaxTree.GetRoot(ct) as CompilationUnitSyntax;

    /// <summary>Copy the nearest visible extern declaration for each alias required by emitted syntax.</summary>
    public static SyntaxList<ExternAliasDirectiveSyntax> BuildRequiredExternAliases(
        TypeDeclarationSyntax typeDeclaration, IReadOnlyCollection<MemberDeclarationSyntax> contributingDeclarations,
        IEnumerable<MemberDeclarationSyntax> emittedMembers, IEnumerable<UsingDirectiveSyntax> emittedUsings)
    {
        var required = emittedMembers.SelectMany(member => member.DescendantNodesAndSelf().OfType<AliasQualifiedNameSyntax>())
            .Concat(emittedUsings.SelectMany(directive => directive.DescendantNodesAndSelf().OfType<AliasQualifiedNameSyntax>()))
            .Select(name => name.Alias.Identifier.ValueText)
            .ToArray();
        // An extern alias name means one reference everywhere in the project, so the first declaration of it serves.
        return SyntaxFactory.List(contributingDeclarations.Prepend<SyntaxNode>(typeDeclaration)
            .SelectMany(declaration => CompilationUnitOf(declaration, CancellationToken.None) is { } root
                ? SelectVisibleExternAliases(root, declaration, required)
                : [])
            .DistinctBy(directive => directive.Identifier.ValueText, StringComparer.Ordinal)
            .Select(directive => directive.WithoutTrivia()));
    }

    /// <summary>The extern directive each alias name resolves to at a declaration; other names select nothing.</summary>
    public static IEnumerable<ExternAliasDirectiveSyntax> SelectVisibleExternAliases(
        CompilationUnitSyntax sourceRoot, SyntaxNode declaration, IEnumerable<string> aliasNames)
    {
        var visible = declaration.Ancestors().OfType<BaseNamespaceDeclarationSyntax>()
            .SelectMany(scope => scope.Externs).Concat(sourceRoot.Externs).ToArray(); // Nearest scope first.
        return aliasNames.Distinct(StringComparer.Ordinal)
            .Select(name => visible.FirstOrDefault(directive => directive.Identifier.ValueText == name))
            .OfType<ExternAliasDirectiveSyntax>();
    }

    public static async Task<IReadOnlyCollection<string>> GetProjectGlobalPlainNamespacesAsync(
        Project project, CancellationToken ct)
    {
        var compilation = await project.GetCompilationAsync(ct).ConfigureAwait(false)
            ?? throw InvalidOperationErrors.Internal("Destination project compilation is unavailable.");
        var namespaces = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tree in compilation.SyntaxTrees)
        {
            if (await tree.GetRootAsync(ct).ConfigureAwait(false) is not CompilationUnitSyntax root)
            {
                continue;
            }

            SemanticModel? model = null;
            foreach (var usingDirective in root.Usings)
            {
                if (!IsGlobalUsingDirective(usingDirective) || usingDirective.Alias is not null
                    || usingDirective.StaticKeyword.IsKind(SyntaxKind.StaticKeyword)
                    || usingDirective.Name is null)
                {
                    continue;
                }

                model ??= compilation.GetSemanticModel(tree);
                if (model.GetSymbolInfo(usingDirective.Name, ct).Symbol is INamespaceSymbol namespaceSymbol)
                {
                    namespaces.Add(namespaceSymbol.ToDisplayString());
                }
            }
        }

        return namespaces;
    }

    private static void PreserveSpecialAndRequiredSourceUsings(
        IEnumerable<UsingDirectiveSyntax> sourceUsings,
        IReadOnlyCollection<string> requiredNamespaceKeys,
        bool preserveGlobalUsings,
        SemanticModel? sourceSemanticModel,
        CancellationToken ct,
        List<UsingDirectiveSyntax> result,
        ISet<string> alreadyAddedPlainNamespaces)
    {
        // Local aliases and static usings cannot be re-synthesized from symbols. Global
        // directives are already available throughout the source project; copying them into
        // another file of that project can duplicate an alias (CS1537).
        foreach (var source in sourceUsings)
        {
            var isGlobal = IsGlobalUsingDirective(source);
            if (isGlobal && source.Alias is null
                && !source.StaticKeyword.IsKind(SyntaxKind.StaticKeyword)
                && GetGlobalUsingNamespace(source, sourceSemanticModel, ct) is { } globalNamespace
                && !alreadyAddedPlainNamespaces.Add(globalNamespace)
                && preserveGlobalUsings)
            {
                continue;
            }

            if (isGlobal && !preserveGlobalUsings)
            {
                continue;
            }

            if (IsSpecialUsingDirective(source))
            {
                result.Add(source);
                continue;
            }

            // Plain using: keep ONLY if the semantic walk identified this namespace as
            // required. This drops unrelated usings that pollute the generated file.
            var name = GetUsingNamespace(source);
            if (name is null || !requiredNamespaceKeys.Contains(name))
            {
                continue;
            }

            if (alreadyAddedPlainNamespaces.Add(name))
            {
                result.Add(source);
            }
        }
    }

    private static void AddMissingRequiredUsingDirectives(
        IReadOnlyCollection<string> requiredNamespaces,
        ISet<string> alreadyAddedPlainNamespaces,
        List<UsingDirectiveSyntax> result)
    {
        foreach (var ns in requiredNamespaces)
        {
            if (alreadyAddedPlainNamespaces.Add(NamespaceNameIdentity.Of(ns)))
            {
                result.Add(SyntaxFactory.UsingDirective(SyntaxFactory.ParseName(ns)));
            }
        }
    }

    private static SyntaxList<UsingDirectiveSyntax> SortUsingDirectives(List<UsingDirectiveSyntax> usings)
    {
        // CS8915: every global using precedes every non-global using. Order: global usings
        // (plain/alias/static, original order), System and System.* plain alphabetically,
        // other plain alphabetically, then non-global aliases/static in their original order.
        var globalUsings = usings.Where(IsGlobalUsingDirective);
        var systemUsings = usings
            .Where(IsSystemUsingDirective)
            .OrderBy(u => GetUsingNamespace(u), StringComparer.Ordinal);
        var otherPlain = usings
            .Where(u => !IsSpecialUsingDirective(u) && !IsSystemUsingDirective(u))
            .OrderBy(u => GetUsingNamespace(u), StringComparer.Ordinal);
        var localSpecials = usings.Where(u => IsSpecialUsingDirective(u) && !IsGlobalUsingDirective(u));
        return SyntaxFactory.List(globalUsings.Concat(systemUsings).Concat(otherPlain).Concat(localSpecials));
    }

    private static bool IsGlobalUsingDirective(UsingDirectiveSyntax usingDirective)
    {
        return usingDirective.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword);
    }

    private static string? GetUsingNamespace(UsingDirectiveSyntax source)
    {
        var name = NamespaceNameIdentity.Of(source.Name);
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    private static string? GetGlobalUsingNamespace(
        UsingDirectiveSyntax source, SemanticModel? sourceSemanticModel, CancellationToken ct)
    {
        if (sourceSemanticModel is null)
        {
            return GetUsingNamespace(source);
        }

        return source.Name is { } name
            && sourceSemanticModel.GetSymbolInfo(name, ct).Symbol is INamespaceSymbol namespaceSymbol
            ? NamespaceNameIdentity.Of(namespaceSymbol)
            : null;
    }

    private static bool IsSystemUsingDirective(UsingDirectiveSyntax usingDirective)
    {
        var name = GetUsingNamespace(usingDirective);
        return !IsSpecialUsingDirective(usingDirective)
            && (name == "System" || (name?.StartsWith("System.", StringComparison.Ordinal) ?? false));
    }

    private static bool IsSpecialUsingDirective(UsingDirectiveSyntax usingDirective)
    {
        return usingDirective.Alias is not null
            || usingDirective.StaticKeyword.IsKind(SyntaxKind.StaticKeyword)
            || IsGlobalUsingDirective(usingDirective);
    }
}
