using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace RoslynMcp.Roslyn.Services;

/// <param name="Refusal">Why the rename changes behaviour, or null.</param>
/// <param name="Unverified">Projects whose compiled code could not be compared.</param>
internal sealed record RenameVerdict(string? Refusal, IReadOnlyList<string> Unverified)
{
    internal string? RefusalMessage => Refusal is null ? null
        : $"The rename would change what existing code does: {Refusal}. Choose a name that is not already in use.";

    internal string? UnverifiedWarning => Unverified.Count == 0 ? null
        : $"Bindings in {string.Join(", ", Unverified)} were NOT checked: only C# projects that compile, "
          + "along with the projects they reference, are compared.";
}

/// <summary>
/// A rename may change names only: compiled declarations and method bodies, with every definition identified by its
/// source declaration instead of its name, must be identical before and after.
/// </summary>
internal static class RenameBehaviorVerification
{
    private const string NameofPlaceholder = "\u0001nameof";

    internal static async Task<RenameVerdict> CompareAsync(
        Solution original, Solution candidate, string oldName, string newName, CancellationToken ct)
    {
        var affected = candidate.GetChanges(original).GetProjectChanges()
            .Select(change => change.ProjectId).ToHashSet();
        if (affected.Count == 0) return new RenameVerdict(null, []);

        var graph = original.GetProjectDependencyGraph();
        foreach (var id in affected.ToArray())
            affected.UnionWith(graph.GetProjectsThatTransitivelyDependOnThisProject(id));
        var ordered = graph.GetTopologicallySortedProjects(ct).Where(affected.Contains).ToArray();

        var unverified = ordered.Select(id => original.GetProject(id)!)
            .Where(project => project.Language != LanguageNames.CSharp).Select(project => project.Name).ToList();
        var compared = ordered.Where(id => original.GetProject(id)!.Language == LanguageNames.CSharp).ToArray();

        var names = new RenamedNames(oldName, newName);
        var originalSide = await Side.CreateAsync(original, compared, ct).ConfigureAwait(false);
        var candidateSide = await Side.CreateAsync(candidate, compared, ct).ConfigureAwait(false);
        // Each side has its own caches, so the two are read side by side here and below.
        var declarations = await Task.WhenAll(
            Task.Run(() => compared.Select(id => originalSide.Declarations(id, ct)).ToArray(), ct),
            Task.Run(() => compared.Select(id => candidateSide.Declarations(id, ct)).ToArray(), ct))
            .ConfigureAwait(false);
        for (var index = 0; index < compared.Length; index++)
        {
            if (!names.Match(declarations[0][index], declarations[1][index]))
            {
                return new RenameVerdict(
                    $"a declaration in project {original.GetProject(compared[index])!.Name} would bind differently", []);
            }
        }

        // Most renames emit the same program from the projects as they stand, which also proves that the candidate
        // compiles. Diagnosing and re-emitting is left to the renames that do not.
        using (var originalImages = new Images(originalSide, original, ordered))
        using (var candidateImages = new Images(candidateSide, candidate, ordered))
        {
            var emitted = await Task.WhenAll(
                originalImages.EmitAsync(compared, relaxWarnings: false, ct),
                candidateImages.EmitAsync(compared, relaxWarnings: false, ct)).ConfigureAwait(false);
            if (emitted.All(failures => failures.Count == 0))
            {
                var bodies = await Task.WhenAll(
                    Task.Run(() => compared.Select(id => originalImages.Read(id, ct)).ToArray(), ct),
                    Task.Run(() => compared.Select(id => candidateImages.Read(id, ct)).ToArray(), ct))
                    .ConfigureAwait(false);
                if (bodies[0].Zip(bodies[1]).All(pair => names.Match(pair.First, pair.Second)))
                    return new RenameVerdict(null, unverified);
            }
        }

        foreach (var id in compared)
        {
            var counts = await Task.WhenAll(
                Task.Run(() => ChangeSignatureRenameVerification.ErrorCountsAsync(original.GetProject(id)!, ct), ct),
                Task.Run(() => ChangeSignatureRenameVerification.ErrorCountsAsync(candidate.GetProject(id)!, ct), ct))
                .ConfigureAwait(false);
            var known = counts[0];
            if (counts[1].FirstOrDefault(pair => pair.Value > known.GetValueOrDefault(pair.Key)) is { Key: { } error })
                return new RenameVerdict($"it introduces compiler error {error}", []);
        }

        var (originalRelaxed, candidateRelaxed) =
            await SubstituteNameofAsync(original, candidate, compared, names, ct).ConfigureAwait(false);
        using var originalFull = new Images(originalSide, originalRelaxed, ordered);
        using var candidateFull = new Images(candidateSide, candidateRelaxed, ordered);
        var failed = await Task.WhenAll(
            originalFull.EmitAsync(compared, relaxWarnings: true, ct),
            candidateFull.EmitAsync(compared, relaxWarnings: true, ct)).ConfigureAwait(false);
        var (originalFailures, candidateFailures) = (failed[0], failed[1]);
        var skipped = new HashSet<ProjectId>();
        foreach (var id in compared)
        {
            var name = original.GetProject(id)!.Name;
            // Member references into a project that was not compared could only be matched by name.
            if (originalFailures.ContainsKey(id)
                || graph.GetProjectsThatThisProjectTransitivelyDependsOn(id).Any(skipped.Contains))
            {
                skipped.Add(id);
                unverified.Add(name);
                continue;
            }

            if (candidateFailures.TryGetValue(id, out var failure))
                return new RenameVerdict($"project {name} would no longer compile ({failure})", []);
            var bodies = await Task.WhenAll(
                Task.Run(() => originalFull.Read(id, ct), ct),
                Task.Run(() => candidateFull.Read(id, ct), ct)).ConfigureAwait(false);
            if (!names.Match(bodies[0], bodies[1]))
                return new RenameVerdict($"the compiled code of project {name} would differ", []);
        }

        return new RenameVerdict(null, unverified);
    }

    // A nameof value follows the rename by design. A placeholder on both sides keeps it from changing hashed string
    // switches. Attribute arguments are compared as symbols, so they stay as written.
    private static async Task<(Solution Original, Solution Candidate)> SubstituteNameofAsync(
        Solution original, Solution candidate, IReadOnlyList<ProjectId> projects, RenamedNames names,
        CancellationToken ct)
    {
        var originalResult = original;
        var candidateResult = candidate;
        foreach (var id in projects.SelectMany(project => original.GetProject(project)!.DocumentIds))
        {
            var before = original.GetDocument(id)!;
            if (!before.SupportsSyntaxTree) continue;
            var beforeRoot = (await before.GetSyntaxRootAsync(ct).ConfigureAwait(false))!;
            var beforeNameofs = NameofExpressions(beforeRoot);
            if (beforeNameofs.Count == 0) continue;

            var after = candidate.GetDocument(id)!;
            var afterRoot = (await after.GetSyntaxRootAsync(ct).ConfigureAwait(false))!;
            var afterNameofs = NameofExpressions(afterRoot);
            if (afterNameofs.Count != beforeNameofs.Count) continue;

            var beforeModel = (await before.GetSemanticModelAsync(ct).ConfigureAwait(false))!;
            var afterModel = (await after.GetSemanticModelAsync(ct).ConfigureAwait(false))!;
            var renamed = Enumerable.Range(0, beforeNameofs.Count).Where(index =>
                    beforeModel.GetConstantValue(beforeNameofs[index], ct).Value as string == names.Old
                    && afterModel.GetConstantValue(afterNameofs[index], ct).Value as string == names.New
                    && !beforeNameofs[index].Ancestors().Any(node => node is AttributeListSyntax))
                .ToArray();
            if (renamed.Length == 0) continue;

            originalResult = originalResult.WithDocumentSyntaxRoot(id, Substitute(beforeRoot, beforeNameofs, renamed));
            candidateResult = candidateResult.WithDocumentSyntaxRoot(id, Substitute(afterRoot, afterNameofs, renamed));
        }
        return (originalResult, candidateResult);
    }

    private static List<InvocationExpressionSyntax> NameofExpressions(SyntaxNode root) => root
        .DescendantNodes().OfType<InvocationExpressionSyntax>()
        .Where(call => call.Expression is IdentifierNameSyntax { Identifier.Text: "nameof" })
        .ToList();

    private static SyntaxNode Substitute(SyntaxNode root, List<InvocationExpressionSyntax> nameofs, int[] indexes) =>
        root.ReplaceNodes(indexes.Select(index => nameofs[index]), (node, _) => SyntaxFactory
            .LiteralExpression(SyntaxKind.StringLiteralExpression, SyntaxFactory.Literal(NameofPlaceholder))
            .WithTriviaFrom(node));

    private sealed record RenamedNames(string Old, string New)
    {
        internal bool Match(List<RenameFact> before, List<RenameFact> after)
        {
            if (before.Count != after.Count) return false;
            for (var index = 0; index < before.Count; index++)
            {
                if (before[index] == after[index]) continue;
                if (!before[index].IsText || !after[index].IsText || !TextMatches(before[index].Text, after[index].Text))
                    return false;
            }
            return true;
        }

        // Compiler-supplied text (nameof, CallerArgumentExpression, record ToString) may spell the renamed name.
        private bool TextMatches(string before, string after)
        {
            var left = Split(before);
            var right = Split(after);
            return left.Count == right.Count
                && left.Zip(right).All(pair => pair.First == pair.Second || (pair.First == Old && pair.Second == New));
        }

        // Maximal identifier runs, and every other character on its own.
        private static List<string> Split(string text)
        {
            var parts = new List<string>();
            var start = 0;
            while (start < text.Length)
            {
                var end = start + 1;
                if (SyntaxFacts.IsIdentifierPartCharacter(text[start]))
                    while (end < text.Length && SyntaxFacts.IsIdentifierPartCharacter(text[end])) end++;
                parts.Add(text[start..end]);
                start = end;
            }
            return parts;
        }
    }

    private sealed class Images(Side side, Solution emitted, ProjectId[] order) : IDisposable
    {
        private readonly Dictionary<ProjectId, (RenameImageFingerprint Image, string Assembly)> _images = [];

        public void Dispose()
        {
            foreach (var entry in _images.Values) entry.Image.Dispose();
        }

        /// <returns>The first error of each project that did not emit.</returns>
        internal async Task<Dictionary<ProjectId, string>> EmitAsync(
            IReadOnlyList<ProjectId> projects, bool relaxWarnings, CancellationToken ct)
        {
            var pending = new List<Task<(ProjectId Id, RenameImageFingerprint? Image, string Assembly, string? Error)>>();
            foreach (var id in projects)
            {
                var compilation = (CSharpCompilation)(await emitted.GetProject(id)!
                    .GetCompilationAsync(ct).ConfigureAwait(false))!;
                // Warnings raised to errors do not stop the program from compiling to the same code.
                if (relaxWarnings)
                {
                    compilation = compilation.WithOptions(compilation.Options
                        .WithGeneralDiagnosticOption(ReportDiagnostic.Default)
                        .WithSpecificDiagnosticOptions(ImmutableDictionary<string, ReportDiagnostic>.Empty)
                        .WithSyntaxTreeOptionsProvider(null));
                }

                // The symbol keys are cached, so they are read before the emits start.
                var types = side.TopLevelTypes(id, ct);
                var prefix = $"P{Array.IndexOf(order, id)}";
                pending.Add(Task.Run(() => Emit(id, compilation, prefix, types, ct), ct));
            }

            var failures = new Dictionary<ProjectId, string>();
            foreach (var result in await Task.WhenAll(pending).ConfigureAwait(false))
            {
                if (result.Image is { } image) _images[result.Id] = (image, result.Assembly);
                else failures[result.Id] = result.Error!;
            }
            return failures;
        }

        private static (ProjectId Id, RenameImageFingerprint? Image, string Assembly, string? Error) Emit(
            ProjectId id, CSharpCompilation compilation, string prefix,
            IReadOnlyList<(string Namespace, string Name)> types, CancellationToken ct)
        {
            var stream = new MemoryStream();
            var result = compilation.Emit(stream, cancellationToken: ct);
            return result.Success
                ? (id, new RenameImageFingerprint(stream, prefix, types), compilation.AssemblyName!, null)
                : (id, null, compilation.AssemblyName!,
                    result.Diagnostics.First(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Id);
        }

        internal List<RenameFact> Read(ProjectId id, CancellationToken ct)
        {
            var references = new Dictionary<string, RenameImageFingerprint>(StringComparer.Ordinal);
            foreach (var dependency in emitted.GetProjectDependencyGraph().GetProjectsThatThisProjectTransitivelyDependsOn(id))
            {
                if (_images.TryGetValue(dependency, out var entry)) references[entry.Assembly] = entry.Image;
            }
            return _images[id].Image.Read(references, ct);
        }
    }

    /// <summary>One solution's symbols, identified by declaration instead of name.</summary>
    private sealed class Side
    {
        private readonly Solution _solution;
        private readonly Dictionary<ProjectId, Compilation> _compilations = [];
        private readonly Dictionary<SyntaxTree, string> _generatedTrees = [];
        private readonly Dictionary<SyntaxTree, Dictionary<SyntaxNode, int>> _declarationOrdinals = [];
        private readonly Dictionary<ISymbol, string> _keys = new(SymbolEqualityComparer.Default);

        private Side(Solution solution) => _solution = solution;

        internal static async Task<Side> CreateAsync(
            Solution solution, IReadOnlyList<ProjectId> projects, CancellationToken ct)
        {
            var side = new Side(solution);
            foreach (var id in projects)
            {
                var project = solution.GetProject(id)!;
                side._compilations[id] = (await project.GetCompilationAsync(ct).ConfigureAwait(false))!;
                // A hint name can spell the renamed name, so a generated tree is identified by its position in its
                // generator's output.
                var outputs = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var document in await project.GetSourceGeneratedDocumentsAsync(ct).ConfigureAwait(false))
                {
                    var tree = (await document.GetSyntaxTreeAsync(ct).ConfigureAwait(false))!;
                    var directory = Path.GetDirectoryName(document.FilePath) ?? string.Empty;
                    var ordinal = outputs.GetValueOrDefault(directory);
                    outputs[directory] = ordinal + 1;
                    side._generatedTrees[tree] = $"{id.Id}/{directory}/{ordinal}";
                }
            }
            return side;
        }

        private IEnumerable<INamedTypeSymbol> SourceTypes(ProjectId id) =>
            Types(_compilations[id].Assembly.GlobalNamespace);

        private static IEnumerable<INamedTypeSymbol> Types(INamespaceOrTypeSymbol container) => container
            .GetMembers().OfType<INamespaceOrTypeSymbol>()
            .SelectMany(member => member is INamedTypeSymbol type ? Types(type).Prepend(type) : Types(member));

        internal List<(string Namespace, string Name)> TopLevelTypes(ProjectId id, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return SourceTypes(id)
                .Where(type => type.ContainingType is null)
                .OrderBy(Key, StringComparer.Ordinal)
                .Select(type => (MetadataNamespace(type.ContainingNamespace), type.MetadataName))
                .ToList();
        }

        private static string MetadataNamespace(INamespaceSymbol space) =>
            space.IsGlobalNamespace ? string.Empty
            : space.ContainingNamespace.IsGlobalNamespace ? space.MetadataName
            : MetadataNamespace(space.ContainingNamespace) + "." + space.MetadataName;

        internal List<RenameFact> Declarations(ProjectId id, CancellationToken ct)
        {
            var facts = new List<RenameFact>();
            var compilation = _compilations[id];
            Attributes("assembly", compilation.Assembly.GetAttributes(), facts);
            Attributes("module", compilation.SourceModule.GetAttributes(), facts);
            foreach (var type in SourceTypes(id).OrderBy(Key, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                var interfaces = type.AllInterfaces.Select(Key).Order(StringComparer.Ordinal);
                facts.Add(new($"type {Key(type)} {type.TypeKind} base={Key(type.BaseType)} interfaces={string.Join(",", interfaces)}"));
                Attributes("type", type.GetAttributes(), facts);
                TypeParameters(type.TypeParameters, facts);
                // A captured primary-constructor parameter's field has no declaration of its own and is named after
                // the parameter; the emitted comparison covers it.
                foreach (var member in type.GetMembers().Where(member => member is not (INamedTypeSymbol
                             or IFieldSymbol { IsImplicitlyDeclared: true, AssociatedSymbol: null, CanBeReferencedByName: false }))
                             .OrderBy(Key, StringComparer.Ordinal))
                {
                    Member(member, facts);
                }
                foreach (var member in type.AllInterfaces.SelectMany(face => face.GetMembers())
                             .OrderBy(Key, StringComparer.Ordinal))
                {
                    facts.Add(new($"slot {Key(member)} -> {Key(type.FindImplementationForInterfaceMember(member))}"));
                }
            }
            return facts;
        }

        private void Member(ISymbol member, List<RenameFact> facts)
        {
            ISymbol? overridden = member switch
            {
                IMethodSymbol method => method.OverriddenMethod,
                IPropertySymbol property => property.OverriddenProperty,
                IEventSymbol @event => @event.OverriddenEvent,
                _ => null,
            };
            facts.Add(new($"member {Key(member)} overrides={Key(overridden)}"));
            Attributes("member", member.GetAttributes(), facts);
            if (member is IMethodSymbol function)
            {
                TypeParameters(function.TypeParameters, facts);
                Attributes("return", function.GetReturnTypeAttributes(), facts);
                foreach (var parameter in function.Parameters) Attributes("parameter", parameter.GetAttributes(), facts);
            }
            else if (member is IPropertySymbol indexer)
            {
                foreach (var parameter in indexer.Parameters) Attributes("parameter", parameter.GetAttributes(), facts);
            }
        }

        private void TypeParameters(ImmutableArray<ITypeParameterSymbol> parameters, List<RenameFact> facts)
        {
            foreach (var parameter in parameters)
            {
                var constraints = parameter.ConstraintTypes.Select(Key).Order(StringComparer.Ordinal);
                facts.Add(new($"constraint {parameter.Ordinal} {string.Join(",", constraints)}"));
                Attributes("type parameter", parameter.GetAttributes(), facts);
            }
        }

        private void Attributes(string target, ImmutableArray<AttributeData> attributes, List<RenameFact> facts)
        {
            foreach (var attribute in attributes)
            {
                facts.Add(new($"attribute {target} {Key(attribute.AttributeClass)} {Key(attribute.AttributeConstructor)}"));
                foreach (var argument in attribute.ConstructorArguments) Value(argument, facts);
                foreach (var (name, argument) in attribute.NamedArguments)
                {
                    ISymbol? assigned = null;
                    for (var type = attribute.AttributeClass; type is not null && assigned is null; type = type.BaseType)
                        assigned = type.GetMembers(name).FirstOrDefault();
                    facts.Add(new("named " + Key(assigned)));
                    Value(argument, facts);
                }
            }
        }

        private void Value(TypedConstant value, List<RenameFact> facts)
        {
            if (value.Kind == TypedConstantKind.Array)
            {
                facts.Add(new("array " + (value.IsNull ? "null" : value.Values.Length.ToString())));
                if (!value.IsNull)
                    foreach (var item in value.Values) Value(item, facts);
            }
            else if (value.Value is ITypeSymbol type) facts.Add(new("typeof " + Key(type)));
            else if (value.Value is string text) facts.Add(new(text, IsText: true));
            else facts.Add(new($"value {Key(value.Type)} {Convert.ToString(value.Value, System.Globalization.CultureInfo.InvariantCulture)}"));
        }

        private string Key(ISymbol? symbol)
        {
            if (symbol is null) return "-";
            if (_keys.TryGetValue(symbol, out var key)) return key;
            key = symbol switch
            {
                IArrayTypeSymbol array => $"{Key(array.ElementType)}[{array.Rank}]",
                IPointerTypeSymbol pointer => Key(pointer.PointedAtType) + "*",
                IDynamicTypeSymbol => "dynamic",
                IFunctionPointerTypeSymbol function => "fn(" + string.Join(",", function.Signature.Parameters
                    .Select(parameter => $"{parameter.RefKind} {Key(parameter.Type)}")) + ")" + Key(function.Signature.ReturnType),
                ITypeParameterSymbol { DeclaringMethod: not null } parameter => "!!" + parameter.Ordinal,
                ITypeParameterSymbol parameter => Key(parameter.DeclaringType?.OriginalDefinition) + "!" + parameter.Ordinal,
                INamedTypeSymbol { IsAnonymousType: true } anonymous => "anonymous{" + string.Join(",",
                    anonymous.GetMembers().OfType<IPropertySymbol>().Select(property => Key(property.Type))) + "}",
                IMethodSymbol { ReducedFrom: { } reduced } => Key(reduced),
                _ when !SymbolEqualityComparer.Default.Equals(symbol, symbol.OriginalDefinition) => Constructed(symbol),
                _ => Definition(symbol),
            };
            _keys[symbol] = key;
            return key;
        }

        private string Constructed(ISymbol symbol)
        {
            var arguments = symbol switch
            {
                INamedTypeSymbol type => type.TypeArguments,
                IMethodSymbol method => method.TypeArguments,
                _ => ImmutableArray<ITypeSymbol>.Empty,
            };
            return $"{Definition(symbol.OriginalDefinition)}<{string.Join(",", arguments.Select(Key))}>@{Key(symbol.ContainingType)}";
        }

        private string Definition(ISymbol symbol)
        {
            if (!symbol.Locations.Any(location => location.IsInSource))
                return $"{symbol.GetDocumentationCommentId() ?? symbol.ToDisplayString()},{symbol.ContainingAssembly?.Name}";
            switch (symbol)
            {
                case IFieldSymbol { AssociatedSymbol: { } owner }:
                    return Key(owner) + "/field";
                case IMethodSymbol { AssociatedSymbol: { } member } accessor:
                    return Key(member) + "/" + accessor.MethodKind;
            }

            var reference = symbol.DeclaringSyntaxReferences.FirstOrDefault();
            var node = reference?.GetSyntax();
            // A positional record member is declared by its parameter, so it keeps that identity across a rename.
            if (node is null || (symbol.IsImplicitlyDeclared && node is not ParameterSyntax))
            {
                var parameters = symbol is IMethodSymbol method
                    ? "(" + string.Join(",", method.Parameters.Select(parameter => Key(parameter.Type))) + ")"
                    : string.Empty;
                return $"{Key(symbol.ContainingSymbol)}/{symbol.Kind}:{symbol.MetadataName}{parameters}";
            }

            var tree = reference!.SyntaxTree;
            // Generated trees first: their document ids derive from the hint name.
            var document = _generatedTrees.GetValueOrDefault(tree)
                ?? _solution.GetDocumentId(tree)?.Id.ToString() ?? tree.FilePath;
            return $"{symbol.Kind}:{document}#{Ordinal(node):D7}";
        }

        private int Ordinal(SyntaxNode node)
        {
            if (!_declarationOrdinals.TryGetValue(node.SyntaxTree, out var ordinals))
            {
                ordinals = [];
                foreach (var declaration in node.SyntaxTree.GetRoot().DescendantNodesAndSelf().Where(candidate => candidate
                             is CompilationUnitSyntax or MemberDeclarationSyntax or VariableDeclaratorSyntax
                                 or ParameterSyntax or AccessorDeclarationSyntax or ArrowExpressionClauseSyntax))
                {
                    ordinals[declaration] = ordinals.Count;
                }
                _declarationOrdinals[node.SyntaxTree] = ordinals;
            }
            return ordinals.GetValueOrDefault(node, -1);
        }
    }
}
