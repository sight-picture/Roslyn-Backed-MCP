using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Editing;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Roslyn.Services;

/// <summary>
/// The one place that turns a public instance member of a concrete type into an interface member
/// declaration, for every interface-extraction route. The member is derived from the symbol's own
/// declaration (its declaring syntax, or <see cref="SyntaxGenerator.Declaration"/> where no member syntax
/// exists, e.g. a positional record property, whose <c>property:</c> attributes come from its parameter) and then stripped of everything an interface member
/// cannot carry: accessibility and implementation modifiers, bodies, initializers, non-public
/// accessors, and attributes that are not part of the call contract. Return kinds (ref / ref readonly),
/// indexers, generic parameters and their constraints, events, accessor kinds, escaped identifiers,
/// pointer types, parameter modifiers/defaults/attributes, type spelling and nullable annotations
/// therefore survive exactly as written, with no per-construct branch.
/// </summary>
internal sealed class InterfaceMemberProjector
{
    // Attributes that change how a caller binds or flows nullability through the member. Everything
    // else (implementation markers, ParamArray/ScopedRef the modifiers already carry) stays out of the contract.
    private static readonly HashSet<string> _contractAttributes = new(StringComparer.Ordinal)
    {
        "System.Runtime.CompilerServices.CallerMemberNameAttribute",
        "System.Runtime.CompilerServices.CallerLineNumberAttribute",
        "System.Runtime.CompilerServices.CallerFilePathAttribute",
        "System.Runtime.CompilerServices.CallerArgumentExpressionAttribute",
        "System.Runtime.CompilerServices.InterpolatedStringHandlerArgumentAttribute",
        "System.Runtime.CompilerServices.DateTimeConstantAttribute",
        "System.Runtime.CompilerServices.DecimalConstantAttribute",
        "System.Runtime.InteropServices.OptionalAttribute",
        "System.Runtime.InteropServices.DefaultParameterValueAttribute",
        "System.Diagnostics.CodeAnalysis.AllowNullAttribute",
        "System.Diagnostics.CodeAnalysis.DisallowNullAttribute",
        "System.Diagnostics.CodeAnalysis.MaybeNullAttribute",
        "System.Diagnostics.CodeAnalysis.NotNullAttribute",
        "System.Diagnostics.CodeAnalysis.MaybeNullWhenAttribute",
        "System.Diagnostics.CodeAnalysis.NotNullWhenAttribute",
        "System.Diagnostics.CodeAnalysis.NotNullIfNotNullAttribute",
        "System.Diagnostics.CodeAnalysis.DoesNotReturnAttribute",
        "System.Diagnostics.CodeAnalysis.DoesNotReturnIfAttribute",
        "System.Diagnostics.CodeAnalysis.UnscopedRefAttribute",
        "System.Diagnostics.CodeAnalysis.ConstantExpectedAttribute",
        "System.Diagnostics.CodeAnalysis.StringSyntaxAttribute",
        "System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembersAttribute",
    };

    private readonly Compilation _compilation;
    private readonly SyntaxGenerator _generator;
    private readonly InterfaceNullableProjection _nullable;
    private readonly bool _receiverIsSourceAssembly;
    private readonly bool _receiverAllowsUnsafe;
    private readonly Compilation _receivingCompilation;
    private readonly IReadOnlyDictionary<string, string> _receivingGlobalAliases;

    private InterfaceMemberProjector(
        Compilation compilation, SyntaxGenerator generator, InterfaceNullableProjection nullable, bool receiverIsSourceAssembly,
        bool receiverAllowsUnsafe, Compilation receivingCompilation, IReadOnlyDictionary<string, string> receivingGlobalAliases)
    {
        _receivingCompilation = receivingCompilation;
        _receivingGlobalAliases = receivingGlobalAliases;
        _compilation = compilation;
        _generator = generator;
        _nullable = nullable;
        _receiverIsSourceAssembly = receiverIsSourceAssembly;
        _receiverAllowsUnsafe = receiverAllowsUnsafe;
    }

    /// <param name="receivingProject">
    /// The project the interface lands in. When it is the source type's own project, source-assembly names stay
    /// spellable; otherwise a constant default naming one is written as its value. Its compilation options decide
    /// whether a pointer or function-pointer signature can be emitted (<c>AllowUnsafeBlocks</c>).
    /// </param>
    internal static async Task<InterfaceMemberProjector> CreateAsync(
        Document sourceDocument, InterfaceNullableProjection nullable, Project receivingProject, CancellationToken ct)
    {
        nullable.SetSourceDocument(sourceDocument.Id);
        var model = await sourceDocument.GetSemanticModelAsync(ct).ConfigureAwait(false)
            ?? throw InvalidOperationErrors.Internal("Semantic model for the interface source document is unavailable.");
        var options = receivingProject.CompilationOptions as CSharpCompilationOptions
            ?? throw InvalidOperationErrors.Internal("The receiving project must have C# compilation options.");
        var receiving = await receivingProject.GetCompilationAsync(ct).ConfigureAwait(false)
            ?? throw InvalidOperationErrors.Internal("The receiving project compilation is unavailable.");
        return new InterfaceMemberProjector(
            model.Compilation, SyntaxGenerator.GetGenerator(sourceDocument), nullable,
            receivingProject.Id == sourceDocument.Project.Id, options.AllowUnsafe,
            receiving, UsingDirectiveSynthesizer.GetGlobalAliases(receiving, ct));
    }

    /// <summary>The members of a type that an extracted interface can carry.</summary>
    internal static bool IsProjectable(ISymbol member) =>
        !member.IsStatic && !member.IsImplicitlyDeclared && member.DeclaredAccessibility == Accessibility.Public &&
        member is IMethodSymbol { MethodKind: MethodKind.Ordinary } or IPropertySymbol or IEventSymbol;

    /// <summary>
    /// Projects one interface: the whole member set and the type parameters of the source type and its containing types that
    /// the contract uses. The result carries the declarations together with every type, alias and unqualified type they
    /// spell, so the interface file's imports cannot be read before the interface is projected.
    /// </summary>
    internal InterfaceProjection Project(IReadOnlyList<ISymbol> members)
    {
        var references = new References(_receivingGlobalAliases, [_compilation, _receivingCompilation]);
        var projectedNames = members.Select(member => member.Name).ToHashSet(StringComparer.Ordinal);
        var declarations = members.Select(member => ProjectMember(member, projectedNames, references)).ToArray();

        return new InterfaceProjection(
            _compilation, _nullable, declarations, ProjectTypeParameters(members, projectedNames, references), references);
    }

    /// <summary>
    /// The type parameters of the members' declaring type and its containing types that the projected contract uses, closed
    /// over their constraints: a constraint may name a further parameter. Unused ones stay undeclared.
    /// </summary>
    private InterfaceTypeParameterDeclarations ProjectTypeParameters(
        IReadOnlyList<ISymbol> members, IReadOnlySet<string> projectedNames, References references)
    {
        var header = new Dictionary<ITypeParameterSymbol, (TypeParameterSyntax Parameter, TypeParameterConstraintClauseSyntax? Clause)>(
            SymbolEqualityComparer.Default);
        if (members.Count == 0) return new InterfaceTypeParameterDeclarations(null, header);

        var type = members[0].ContainingType;
        var chain = InterfaceTypeParameters.Chain(type);
        while (references.Types.SelectMany(TypeNamespaceWalker.Enumerate).OfType<ITypeParameterSymbol>().FirstOrDefault(used =>
                   !header.ContainsKey(used) && chain.Contains(used.DeclaringType, SymbolEqualityComparer.Default)) is { } next)
        {
            references.Types.AddRange(next.ConstraintTypes);
            header.Add(next, ProjectTypeParameter(next, projectedNames, references));
        }

        return new InterfaceTypeParameterDeclarations(InterfaceTypeParameters.From(type, header.Keys), header);
    }

    /// <summary>
    /// One interface type parameter, from the source declarations: its contract attributes from every partial part, and its
    /// constraint clause from the first part that writes one, whose order is the compiler's constraint order.
    /// </summary>
    private (TypeParameterSyntax Parameter, TypeParameterConstraintClauseSyntax? Clause) ProjectTypeParameter(
        ITypeParameterSymbol parameter, IReadOnlySet<string> projectedNames, References references)
    {
        SyntaxToken? identifier = null;
        var attributes = new List<AttributeListSyntax>();
        TypeParameterConstraintClauseSyntax? clause = null;
        foreach (var part in parameter.DeclaringType!.DeclaringSyntaxReferences
                     .Select(reference => reference.GetSyntax()).OfType<TypeDeclarationSyntax>())
        {
            var written = part.TypeParameterList!.Parameters[parameter.Ordinal];
            identifier ??= written.Identifier;
            var constraint = clause is null
                ? part.ConstraintClauses.FirstOrDefault(candidate => candidate.Name.Identifier.ValueText == parameter.Name)
                : null;
            if (written.AttributeLists.Count == 0 && constraint is null) continue;

            var source = PartOf(part, projectedNames, references);
            KeepContractAttributes(source, written.AttributeLists, implementing: false, references, attributes);
            if (constraint is not null) clause = (TypeParameterConstraintClauseSyntax)source.Qualifier.Visit(constraint)!;
        }

        return (
            WithoutTokenTrivia(SyntaxFactory.TypeParameter(SyntaxFactory.List(attributes), default,
                identifier ?? throw InvalidOperationErrors.Internal("Interface type parameter has no source declaration."))),
            clause is null ? null : WithoutTokenTrivia(clause));
    }

    private static T WithoutTokenTrivia<T>(T node) where T : SyntaxNode =>
        node.ReplaceTokens(node.DescendantTokens(), (token, _) => token.WithoutTrivia());

    private Part PartOf(MemberDeclarationSyntax syntax, IReadOnlySet<string> projectedNames, References references)
    {
        var model = _compilation.ContainsSyntaxTree(syntax.SyntaxTree) ? _compilation.GetSemanticModel(syntax.SyntaxTree) : null;
        if (model is not null) references.Declarations.Add(syntax);
        return new Part(syntax, model, new ScopeQualifier(model, _generator, references, projectedNames, _receiverIsSourceAssembly));
    }

    private MemberDeclarationSyntax ProjectMember(ISymbol member, IReadOnlySet<string> projectedNames, References references)
    {
        var source = DeclaringSyntax(member)
            ?? _generator.Declaration(member) as MemberDeclarationSyntax
            ?? throw InvalidOperationErrors.Internal("Interface member symbol has no projectable declaration.");
        ISymbol? implementation = member switch
        {
            IMethodSymbol method => method.PartialImplementationPart,
            IPropertySymbol property => property.PartialImplementationPart,
            IEventSymbol evt => evt.PartialImplementationPart,
            _ => null,
        };
        var sources = new MemberSources(
            PartOf(source, projectedNames, references),
            implementation is not null && DeclaringSyntax(implementation) is { } implementationSource
                ? PartOf(implementationSource, projectedNames, references)
                : null,
            references);

        var declaration = Strip(member, sources);
        var positional = PositionalPropertyAttributes(member, projectedNames, references);
        if (positional.Count > 0) declaration = declaration.WithAttributeLists(declaration.AttributeLists.AddRange(positional));
        if (declaration.DescendantNodes().Any(n => n is PointerTypeSyntax or FunctionPointerTypeSyntax))
        {
            // CS0227: a pointer signature compiles only where unsafe code is allowed. Refuse here, before any caller
            // stores a preview or adds a document; the receiving project's policy is never changed implicitly.
            if (!_receiverAllowsUnsafe)
            {
                throw new PublicInvalidOperationException(
                    $"Interface member '{member.Name}' requires unsafe signatures; receiving project does not enable AllowUnsafeBlocks. " +
                    "Enable AllowUnsafeBlocks in the receiving project.");
            }

            declaration = declaration.WithModifiers(SyntaxFactory.TokenList(SyntaxFactory.Token(SyntaxKind.UnsafeKeyword)));
        }

        declaration = WithoutTokenTrivia(declaration);
        references.Types.AddRange(InterfaceNullableProjection.TypeRoles(declaration, member).Select(role => role.Type));
        return _nullable.Capture(declaration, member);
    }

    private static MemberDeclarationSyntax? DeclaringSyntax(ISymbol member)
    {
        foreach (var reference in member.DeclaringSyntaxReferences)
        {
            switch (reference.GetSyntax())
            {
                case MethodDeclarationSyntax or PropertyDeclarationSyntax or IndexerDeclarationSyntax or EventDeclarationSyntax:
                    return (MemberDeclarationSyntax)reference.GetSyntax();
                case VariableDeclaratorSyntax { Parent.Parent: EventFieldDeclarationSyntax field }:
                    return field;
            }
        }

        return null;
    }

    /// <summary>
    /// A positional record property has no member syntax: the attributes it carries are the <c>property:</c> lists of
    /// its primary-constructor parameter, filtered and qualified like any other. The target is removed afterwards,
    /// because the lists sit on a property declaration in the interface.
    /// </summary>
    private IReadOnlyList<AttributeListSyntax> PositionalPropertyAttributes(
        ISymbol member, IReadOnlySet<string> projectedNames, References references)
    {
        var kept = new List<AttributeListSyntax>();
        foreach (var parameter in member.DeclaringSyntaxReferences
                     .Select(reference => reference.GetSyntax()).OfType<ParameterSyntax>())
        {
            var lists = parameter.AttributeLists
                .Where(list => list.Target?.Identifier.IsKind(SyntaxKind.PropertyKeyword) == true).ToArray();
            if (lists.Length == 0 || parameter.Parent?.Parent is not TypeDeclarationSyntax record) continue;
            KeepContractAttributes(PartOf(record, projectedNames, references), lists, implementing: false, references, kept);
        }

        return kept.Select(list => list.WithTarget(null)).ToArray();
    }

    private static MemberDeclarationSyntax Strip(ISymbol member, MemberSources sources)
    {
        T Qualified<T>(T node) where T : SyntaxNode => (T)sources.Definition.Qualifier.Visit(node)!;
        var attributes = sources.ContractAttributes(part => part.AttributeLists);

        switch (sources.Definition.Syntax, member)
        {
            case (MethodDeclarationSyntax method, IMethodSymbol methodSymbol):
                var parameters = Qualified(method.ParameterList);
                return SyntaxFactory.MethodDeclaration(
                    attributes,
                    default,
                    Qualified(method.ReturnType),
                    explicitInterfaceSpecifier: null,
                    method.Identifier,
                    TypeParameters(method.TypeParameterList, sources),
                    parameters.WithParameters(ContractParameters(parameters.Parameters, sources)),
                    methodSymbol.IsOverride
                        ? InheritedConstraints(methodSymbol)
                        : SyntaxFactory.List(method.ConstraintClauses.Select(clause => Qualified(clause))),
                    body: null,
                    expressionBody: null,
                    SyntaxFactory.Token(SyntaxKind.SemicolonToken));
            case (PropertyDeclarationSyntax property, IPropertySymbol symbol):
                return SyntaxFactory.PropertyDeclaration(
                    attributes,
                    default,
                    Qualified(property.Type),
                    explicitInterfaceSpecifier: null,
                    property.Identifier,
                    Accessors(symbol, sources),
                    expressionBody: null,
                    initializer: null,
                    default);
            case (IndexerDeclarationSyntax indexer, IPropertySymbol symbol):
                var bracketed = Qualified(indexer.ParameterList);
                return SyntaxFactory.IndexerDeclaration(
                    attributes,
                    default,
                    Qualified(indexer.Type),
                    explicitInterfaceSpecifier: null,
                    indexer.ThisKeyword,
                    bracketed.WithParameters(ContractParameters(bracketed.Parameters, sources)),
                    Accessors(symbol, sources),
                    expressionBody: null,
                    default);
            case (EventDeclarationSyntax evt, IEventSymbol):
                return EventField(attributes, Qualified(evt.Type), evt.Identifier);
            case (EventFieldDeclarationSyntax field, IEventSymbol symbol):
                var declarator = field.Declaration.Variables.Single(v => v.Identifier.ValueText == symbol.Name);
                return EventField(attributes, Qualified(field.Declaration.Type), declarator.Identifier);
            default:
                throw InvalidOperationErrors.Internal("Interface member declaration does not match its symbol kind.");
        }
    }

    /// <summary>An override inherits its constraints from the base method, so its syntax has none: rebuild them from the symbol.</summary>
    private static SyntaxList<TypeParameterConstraintClauseSyntax> InheritedConstraints(IMethodSymbol method)
    {
        var clauses = new List<TypeParameterConstraintClauseSyntax>();
        foreach (var parameter in method.TypeParameters)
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
                SyntaxFactory.TypeConstraint(SyntaxFactory.ParseTypeName(type.ToDisplayString(_containingTypeFormat)))));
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

    private static EventFieldDeclarationSyntax EventField(SyntaxList<AttributeListSyntax> attributes, TypeSyntax type, SyntaxToken identifier) =>
        SyntaxFactory.EventFieldDeclaration(
            attributes,
            default,
            SyntaxFactory.Token(SyntaxKind.EventKeyword),
            SyntaxFactory.VariableDeclaration(type, SyntaxFactory.SingletonSeparatedList(SyntaxFactory.VariableDeclarator(identifier))),
            SyntaxFactory.Token(SyntaxKind.SemicolonToken));

    /// <summary>Public accessors only; <c>init</c> stays <c>init</c>; accessor attributes are filtered like any other.</summary>
    private static AccessorListSyntax Accessors(IPropertySymbol property, MemberSources sources)
    {
        var accessors = new List<AccessorDeclarationSyntax>();
        void Add(IMethodSymbol? method, SyntaxKind kind)
        {
            if (method is not { DeclaredAccessibility: Accessibility.Public }) return;
            var attributes = sources.ContractAttributes(part => (part as BasePropertyDeclarationSyntax)?.AccessorList?.Accessors
                .FirstOrDefault(accessor => accessor.IsKind(kind))?.AttributeLists ?? default);
            accessors.Add(SyntaxFactory.AccessorDeclaration(kind)
                .WithAttributeLists(attributes)
                .WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken)));
        }

        Add(property.GetMethod, SyntaxKind.GetAccessorDeclaration);
        Add(property.SetMethod, property.SetMethod is { IsInitOnly: true } ? SyntaxKind.InitAccessorDeclaration : SyntaxKind.SetAccessorDeclaration);
        return SyntaxFactory.AccessorList(SyntaxFactory.List(accessors));
    }

    /// <summary>
    /// <paramref name="rewritten"/> is the declaration's parameter list after <see cref="ScopeQualifier"/> and supplies the
    /// parameter text that is emitted. Attribute lists are never taken from it (the semantic model no longer knows its
    /// nodes): they are filtered and qualified from the declaring parts.
    /// </summary>
    private static SeparatedSyntaxList<ParameterSyntax> ContractParameters(
        SeparatedSyntaxList<ParameterSyntax> rewritten, MemberSources sources) =>
        SyntaxFactory.SeparatedList(rewritten.Select((parameter, i) => parameter.WithAttributeLists(sources.ContractAttributes(part => part switch
        {
            BaseMethodDeclarationSyntax method => method.ParameterList.Parameters[i].AttributeLists,
            IndexerDeclarationSyntax indexer => indexer.ParameterList.Parameters[i].AttributeLists,
            _ => default,
        }))));

    /// <summary>Method type parameters: their attribute lists take the same contract filter and qualifier as every other list.</summary>
    private static TypeParameterListSyntax? TypeParameters(TypeParameterListSyntax? source, MemberSources sources) =>
        source?.WithParameters(SyntaxFactory.SeparatedList(source.Parameters.Select((parameter, i) => parameter.WithAttributeLists(
            sources.ContractAttributes(part => (part as MethodDeclarationSyntax)?.TypeParameterList?.Parameters[i].AttributeLists ?? default)))));

    private static bool IsContractAttribute(INamedTypeSymbol? attributeClass) =>
        attributeClass is not null && _contractAttributes.Contains(attributeClass.ToDisplayString());

    /// <summary>
    /// The one place every attribute list (member, accessor, parameter, type parameter) is filtered and qualified:
    /// only contract attributes are kept, decided on the original attribute (bound by the model), and each kept
    /// attribute is emitted through its part's qualifier, which qualifies or inlines the names its arguments use and
    /// records the types it spells. A dropped attribute is never visited, so it records nothing. Without a semantic
    /// model (generator-built declarations) the attribute classes cannot be identified, so none are kept.
    /// </summary>
    private static void KeepContractAttributes(
        Part part, IEnumerable<AttributeListSyntax> lists, bool implementing, References references, List<AttributeListSyntax> kept)
    {
        if (part.Model is null) return;
        foreach (var list in lists)
        {
            // `field:` targets address a backing field the interface member does not have.
            if (list.Target?.Identifier.IsKind(SyntaxKind.FieldKeyword) == true) continue;
            var attributes = new List<AttributeSyntax>();
            foreach (var attribute in list.Attributes)
            {
                var attributeClass = part.Model.GetSymbolInfo(attribute).Symbol?.ContainingType;
                if (!IsContractAttribute(attributeClass) || implementing && IsCallerInfo(attributeClass!)) continue;
                references.Types.Add(attributeClass!);
                attributes.Add((AttributeSyntax)part.Qualifier.Visit(attribute)!);
            }

            if (attributes.Count > 0) kept.Add(list.WithAttributes(SyntaxFactory.SeparatedList(attributes)));
        }
    }

    private static bool IsCallerInfo(INamedTypeSymbol attributeClass) =>
        attributeClass.ToDisplayString().StartsWith("System.Runtime.CompilerServices.Caller", StringComparison.Ordinal);

    /// <summary>What the emitted declarations spell, recorded where each piece is emitted.</summary>
    internal sealed class References
    {
        /// <summary>Every name the interface file has taken. A null directive is one the receiving project declares globally.</summary>
        private readonly Dictionary<string, (string Target, ISymbol? Symbol, UsingDirectiveSyntax? Directive)> _aliases =
            new(StringComparer.Ordinal);
        private readonly IReadOnlyList<Compilation> _compilations;

        internal References(IReadOnlyDictionary<string, string> receivingGlobalAliases, IReadOnlyList<Compilation> compilations)
        {
            foreach (var (name, target) in receivingGlobalAliases) _aliases.Add(name, (target, null, null));
            ReceivingAliasNames = receivingGlobalAliases.Keys.ToArray();
            _compilations = compilations;
        }

        /// <summary>The names the receiving project already declares as global aliases.</summary>
        internal IReadOnlyCollection<string> ReceivingAliasNames { get; }

        /// <summary>The source declarations (every contributing part) whose syntax is emitted.</summary>
        internal List<MemberDeclarationSyntax> Declarations { get; } = [];
        internal List<ITypeSymbol> Types { get; } = [];
        internal IReadOnlyCollection<UsingDirectiveSyntax> UsingAliases =>
            _aliases.Values.Select(alias => alias.Directive).OfType<UsingDirectiveSyntax>().ToArray();
        internal HashSet<ITypeSymbol> UnqualifiedTypes { get; } = new(SymbolEqualityComparer.Default);

        /// <summary>
        /// The name the interface file spells <paramref name="alias"/> by. An alias belongs to one file, and two parts, or a
        /// part and the receiving project, may bind one name to different targets; each further target takes a name that no
        /// alias, type or namespace has. An extern alias has no using directive and keeps its name.
        /// </summary>
        internal string Spelling(IAliasSymbol alias)
        {
            if (DirectiveOf(alias) is null) return alias.Name;
            var target = UsingDirectiveSynthesizer.AliasTargetIdentity(alias.Target);
            var name = alias.Name;
            for (var suffix = 2; ; suffix++)
            {
                if (_aliases.TryGetValue(name, out var taken))
                {
                    if (taken.Target == target && (taken.Symbol is null || SymbolEqualityComparer.Default.Equals(taken.Symbol, alias.Target)))
                        return name;
                }
                else if (name == alias.Name || !_compilations.Any(compilation => Declares(compilation.GlobalNamespace, name)))
                {
                    return name;
                }

                name = $"{alias.Name}_{suffix}";
            }
        }

        /// <summary>
        /// <see cref="Spelling"/>, and keeps the using directive the compiler resolved <paramref name="alias"/> to, for the
        /// file that wrote the name, unless the receiving project already declares it.
        /// </summary>
        internal string RecordAlias(IAliasSymbol alias)
        {
            var name = Spelling(alias);
            if (DirectiveOf(alias) is not { } directive || _aliases.ContainsKey(name)) return name;
            var lifted = UsingDirectiveSynthesizer.WithoutGlobalKeyword(directive);
            _aliases.Add(name, (UsingDirectiveSynthesizer.AliasTargetIdentity(alias.Target), alias.Target, name == alias.Name
                ? lifted
                : lifted.WithAlias(lifted.Alias!.WithName(SyntaxFactory.IdentifierName(name)))));
            return name;
        }

        private static UsingDirectiveSyntax? DirectiveOf(IAliasSymbol alias) =>
            alias.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() as UsingDirectiveSyntax;

        private static bool Declares(INamespaceSymbol scope, string name) =>
            scope.GetMembers(name).Any() || scope.GetNamespaceMembers().Any(child => Declares(child, name));
    }

    /// <summary>One declaring part of a member, with the model and qualifier that understand its syntax tree.</summary>
    private sealed record Part(MemberDeclarationSyntax Syntax, SemanticModel? Model, ScopeQualifier Qualifier);

    /// <summary>
    /// A member's definition and, for a partial member, its implementing part. The signature comes from the definition;
    /// contract attributes written on either part apply to callers, except caller-info attributes, which the compiler
    /// ignores on an implementing part.
    /// </summary>
    private sealed record MemberSources(Part Definition, Part? Implementation, References References)
    {
        /// <summary>The contract attributes of the lists <paramref name="select"/> picks from both parts.</summary>
        public SyntaxList<AttributeListSyntax> ContractAttributes(Func<MemberDeclarationSyntax, SyntaxList<AttributeListSyntax>> select)
        {
            var kept = new List<AttributeListSyntax>();
            KeepContractAttributes(Definition, select(Definition.Syntax), implementing: false, References, kept);
            if (Implementation is not null)
                KeepContractAttributes(Implementation, select(Implementation.Syntax), implementing: true, References, kept);
            return SyntaxFactory.List(kept);
        }
    }

    // MinimallyQualifiedFormat is NameOnly: it would print a nested type as `Inner<U>` and lose its containing type.
    private static readonly SymbolDisplayFormat _containingTypeFormat = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypes,
        genericsOptions: SymbolDisplayFormat.MinimallyQualifiedFormat.GenericsOptions,
        miscellaneousOptions: SymbolDisplayFormat.MinimallyQualifiedFormat.MiscellaneousOptions);

    /// <summary>
    /// Rewrites names that only mean something inside the declaring type (a nested type spelled by its
    /// simple name, a constant of the type or a base type used as a default) into names that bind from
    /// the interface's own scope, and records the types it qualifies with. A constant default value or
    /// attribute argument that names something the interface cannot spell (a <c>nameof</c>, or a member of
    /// the source assembly or a non-public member: the receiving project is usually another assembly) is
    /// written as its value instead: a compile-time constant is the same contract either way.
    /// </summary>
    private sealed class ScopeQualifier(SemanticModel? model, SyntaxGenerator generator, References references,
        IReadOnlySet<string> projectedNames, bool receiverIsSourceAssembly) : CSharpSyntaxRewriter
    {
        /// <summary>Public all the way up, and declared outside the source assembly unless the interface lands in it.</summary>
        private bool IsNameableFromInterface(ISymbol symbol)
        {
            if (!receiverIsSourceAssembly && SymbolEqualityComparer.Default.Equals(symbol.ContainingAssembly, model!.Compilation.Assembly)) return false;
            for (var current = symbol; current is not null; current = current.ContainingType)
            {
                if (current.DeclaredAccessibility != Accessibility.Public) return false;
            }

            return true;
        }

        private bool NamesUnnameableSymbol(ExpressionSyntax expression) =>
            expression.DescendantNodesAndSelf().OfType<SimpleNameSyntax>().Any(name =>
            {
                // A method group under `nameof` binds to no single symbol, only to candidates.
                // `nameof` of an alias the interface file renames would change its string.
                if (IsNameOfOperand(name) && model!.GetAliasInfo(name) is { } alias && references.Spelling(alias) != alias.Name) return true;
                var info = model!.GetSymbolInfo(name);
                return (info.Symbol ?? info.CandidateSymbols.FirstOrDefault()) is { } symbol && !ResolvesFromInterface(name, symbol);
            });

        /// <summary>Whether <paramref name="name"/> still means <paramref name="symbol"/> once written in the interface.</summary>
        private bool ResolvesFromInterface(SimpleNameSyntax name, ISymbol symbol) => symbol switch
        {
            // An instance field only appears under `nameof`, and an interface has no fields to name.
            IFieldSymbol { IsStatic: false } => false,
            IFieldSymbol or INamedTypeSymbol => IsNameableFromInterface(symbol),
            IPropertySymbol or IMethodSymbol or IEventSymbol when IsQualified(name) => IsNameableFromInterface(symbol),
            // Unqualified, an instance member resolves only when the interface itself declares it.
            IPropertySymbol or IMethodSymbol or IEventSymbol when !symbol.IsStatic => projectedNames.Contains(symbol.Name),
            // `Qualify` writes a static property as `Type.Member`; it has no rewrite for a method or an event.
            IPropertySymbol => IsNameableFromInterface(symbol),
            IMethodSymbol or IEventSymbol => false,
            _ => true,
        };

        private static bool IsNameOfOperand(SimpleNameSyntax name) =>
            name.Parent is ArgumentSyntax
            {
                Parent.Parent: InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" } },
            };

        private static bool IsQualified(SimpleNameSyntax name) =>
            name.Parent is QualifiedNameSyntax qualified && qualified.Right == name ||
            name.Parent is MemberAccessExpressionSyntax access && access.Name == name;

        private ExpressionSyntax? InlineUnnameableConstant(ExpressionSyntax expression)
        {
            if (expression is LiteralExpressionSyntax) return null;
            var constant = model!.GetConstantValue(expression);
            if (!constant.HasValue || constant.Value is null || !NamesUnnameableSymbol(expression)) return null;

            var literal = (ExpressionSyntax)generator.LiteralExpression(constant.Value);
            if (model.GetTypeInfo(expression).Type is not { TypeKind: TypeKind.Enum } enumType) return literal.WithTriviaFrom(expression);

            references.Types.Add(enumType);
            // `(E)-1` parses as a subtraction, so a negative value needs its own parentheses.
            if (literal.ToString().StartsWith('-')) literal = SyntaxFactory.ParenthesizedExpression(literal);
            return SyntaxFactory.CastExpression(SyntaxFactory.ParseTypeName(enumType.ToDisplayString(_containingTypeFormat)), literal)
                .WithTriviaFrom(expression);
        }

        public override SyntaxNode? Visit(SyntaxNode? node)
        {
            if (model is null) return node;
            return node is ExpressionSyntax { Parent: EqualsValueClauseSyntax or AttributeArgumentSyntax } expression &&
                InlineUnnameableConstant(expression) is { } inlined
                ? inlined
                : base.Visit(node);
        }

        /// <summary>
        /// Attribute lists are filtered and qualified attribute by attribute by <see cref="MemberSources.ContractAttributes"/>;
        /// walking them here (as part of a parameter) would visit attributes the interface drops.
        /// </summary>
        public override SyntaxNode? VisitAttributeList(AttributeListSyntax node) => node;

        public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node) => Qualify(node) ?? base.VisitIdentifierName(node);

        public override SyntaxNode? VisitGenericName(GenericNameSyntax node) => Qualify(node) ?? base.VisitGenericName(node);

        /// <summary>
        /// A default value or an attribute argument. Only attributes the interface keeps ever reach this rewriter
        /// (<see cref="MemberSources.ContractAttributes"/> filters first), so a dropped attribute's names are never visited.
        /// </summary>
        private static bool InDefaultOrAttributeArgument(SyntaxNode node) =>
            node.Ancestors().Any(ancestor => ancestor is EqualsValueClauseSyntax or AttributeArgumentSyntax);

        /// <summary>
        /// A name written qualified keeps its text, but the type that owns it still has to be referenced by the
        /// receiving project (and imported when the qualification is partial). <c>int.MaxValue</c> and its
        /// predefined-type siblings need neither.
        /// </summary>
        private void RecordQualifiedName(SimpleNameSyntax node)
        {
            if (!InDefaultOrAttributeArgument(node) ||
                node.Parent is MemberAccessExpressionSyntax { Expression: PredefinedTypeSyntax }) return;
            switch (model!.GetSymbolInfo(node).Symbol)
            {
                case ITypeSymbol type:
                    references.Types.Add(type);
                    break;
                case ISymbol { ContainingType: not null } member when member is IFieldSymbol or IPropertySymbol or IMethodSymbol:
                    references.Types.Add(member.ContainingType);
                    break;
            }
        }

        private SyntaxNode? Qualify(SimpleNameSyntax node)
        {
            if (IsQualified(node))
            {
                RecordQualifiedName(node);
                return null;
            }

            // The `N` of `N::Type` is itself a use of the alias.
            if (node.Parent is AliasQualifiedNameSyntax aliasQualified && aliasQualified.Alias == node)
                return model!.GetAliasInfo(node) is { } qualifier ? SpellAlias(node, qualifier) : null;
            if (node.Parent is AliasQualifiedNameSyntax or NameColonSyntax or NameEqualsSyntax or MemberBindingExpressionSyntax) return null;

            switch (model!.GetSymbolInfo(node).Symbol)
            {
                case INamedTypeSymbol { ContainingType: not null } nested:
                    if (HasAliasQualifiedStaticImport(node, nested.ContainingType))
                    {
                        references.UnqualifiedTypes.Add(nested);
                        return null;
                    }
                    references.Types.Add(nested);
                    return SyntaxFactory.ParseTypeName(nested.ToDisplayString(_containingTypeFormat)).WithTriviaFrom(node);
                case INamedTypeSymbol type when InDefaultOrAttributeArgument(node):
                    // A default such as `Limits.Cap` keeps its type name, so the interface file must import the type's namespace.
                    references.Types.Add(type);
                    if (model!.GetAliasInfo(node) is { } typeAlias) return SpellAlias(node, typeAlias);
                    references.UnqualifiedTypes.Add(type);
                    return null;
                case IFieldSymbol { ContainingType: not null, IsStatic: true } or IPropertySymbol { ContainingType: not null, IsStatic: true }:
                    var member = model.GetSymbolInfo(node).Symbol!;
                    references.Types.Add(member.ContainingType);
                    return SyntaxFactory.MemberAccessExpression(
                        SyntaxKind.SimpleMemberAccessExpression,
                        SyntaxFactory.ParseName(member.ContainingType.ToDisplayString(_containingTypeFormat)),
                        SyntaxFactory.IdentifierName(IdentifierValidation.EscapeVariableName(member.Name))).WithTriviaFrom(node);
                default:
                    if (model!.GetAliasInfo(node) is { } emittedAlias) return SpellAlias(node, emittedAlias);
                    if (model.GetSymbolInfo(node).Symbol is INamedTypeSymbol unaliased) references.UnqualifiedTypes.Add(unaliased);
                    // `nameof(T)` spells a type parameter no signature may use.
                    if (model.GetSymbolInfo(node).Symbol is ITypeParameterSymbol parameter) references.Types.Add(parameter);
                    return null;
            }
        }

        /// <summary>The replacement for an alias use the interface file has to rename; <c>null</c> keeps the written name.</summary>
        private SyntaxNode? SpellAlias(SimpleNameSyntax node, IAliasSymbol alias)
        {
            var name = references.RecordAlias(alias);
            return name == alias.Name ? null : SyntaxFactory.IdentifierName(name).WithTriviaFrom(node);
        }

        private bool HasAliasQualifiedStaticImport(SimpleNameSyntax node, INamedTypeSymbol containingType)
        {
            var root = node.SyntaxTree.GetRoot() as CompilationUnitSyntax;
            if (root is null) return false;
            return node.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().SelectMany(scope => scope.Usings)
                .Concat(root.Usings)
                .Any(directive => directive.StaticKeyword.IsKind(SyntaxKind.StaticKeyword)
                    && directive.Name is { } name
                    && name.DescendantNodesAndSelf().OfType<AliasQualifiedNameSyntax>().Any()
                    && SymbolEqualityComparer.Default.Equals(model!.GetSymbolInfo(name).Symbol, containingType));
        }
    }
}

/// <summary>
/// The interface's type parameters and their syntax. A null record is an interface with no member, which declares none.
/// </summary>
internal sealed record InterfaceTypeParameterDeclarations(
    InterfaceTypeParameters? TypeParameters,
    IReadOnlyDictionary<ITypeParameterSymbol, (TypeParameterSyntax Parameter, TypeParameterConstraintClauseSyntax? Clause)> Syntax);

/// <summary>One interface's projected members and type parameters, and what their declarations spell.</summary>
internal sealed class InterfaceProjection(
    Compilation compilation, InterfaceNullableProjection nullable, IReadOnlyList<MemberDeclarationSyntax> members,
    InterfaceTypeParameterDeclarations header, InterfaceMemberProjector.References references)
{
    internal IReadOnlyList<MemberDeclarationSyntax> Members { get; } = members;

    /// <summary>Defined only for an interface with members.</summary>
    internal InterfaceTypeParameters TypeParameters => header.TypeParameters
        ?? throw InvalidOperationErrors.Internal("An interface without members declares no type parameters.");

    /// <summary>The whole interface declaration. Call once: it records the nullable slots of the constraint clauses.</summary>
    internal InterfaceDeclarationSyntax Declare(string interfaceName, SyntaxToken accessibility)
    {
        var declaration = SyntaxFactory.InterfaceDeclaration(interfaceName)
            .WithModifiers(SyntaxFactory.TokenList(accessibility))
            .WithMembers(SyntaxFactory.List(Members));
        if (TypeParameters.Arity == 0) return declaration;

        declaration = declaration
            .WithTypeParameterList(SyntaxFactory.TypeParameterList(SyntaxFactory.SeparatedList(
                TypeParameters.Symbols.Select(parameter => header.Syntax[parameter].Parameter))))
            .WithConstraintClauses(SyntaxFactory.List(TypeParameters.Symbols
                .Select(parameter => header.Syntax[parameter].Clause).OfType<TypeParameterConstraintClauseSyntax>()));
        return nullable.CaptureHeader(declaration, TypeParameters.Symbols);
    }

    internal IReadOnlyCollection<ITypeSymbol> ReferencedTypes { get; } = references.Types
        .SelectMany(TypeNamespaceWalker.Enumerate)
        .Where(type => type is not ITypeParameterSymbol)
        .Distinct<ITypeSymbol>(SymbolEqualityComparer.Default)
        .ToArray();

    internal IReadOnlyCollection<UsingDirectiveSyntax> ReferencedUsingAliases { get; } = references.UsingAliases;

    internal IReadOnlyCollection<string> ReceivingAliasNames { get; } = references.ReceivingAliasNames;

    /// <summary>The declarations whose files supply the usings and extern aliases the emitted syntax relies on.</summary>
    internal IReadOnlyCollection<MemberDeclarationSyntax> SourceDeclarations { get; } = references.Declarations;

    internal IReadOnlyCollection<ITypeSymbol> ReferencedUnqualifiedTypes { get; } = references.UnqualifiedTypes.ToArray();

    /// <summary>
    /// The namespaces of every type the projected members refer to, excluding the interface's own
    /// namespace (a self-referential using would be invalid).
    /// </summary>
    internal IReadOnlyCollection<string> RequiredNamespaces(string? ownNamespace)
    {
        var namespaces = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in ReferencedTypes) TypeNamespaceWalker.Collect(namespaces, type, ownNamespace);
        // A namespace reachable only through an extern alias cannot be imported as a plain
        // `using Namespace;` in the receiving project. Keep imports needed by a global reference.
        var aliasOnly = new HashSet<string>(StringComparer.Ordinal);
        var globallyAvailable = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in ReferencedTypes)
        {
            if (type.ContainingNamespace is not { IsGlobalNamespace: false } typeNamespace) continue;
            var name = typeNamespace.ToDisplayString();
            (UsingDirectiveSynthesizer.HasGlobalReference(compilation, type) ? globallyAvailable : aliasOnly).Add(name);
        }

        aliasOnly.ExceptWith(globallyAvailable);
        namespaces.ExceptWith(aliasOnly);
        namespaces.Remove(ownNamespace ?? string.Empty);
        return namespaces;
    }
}
