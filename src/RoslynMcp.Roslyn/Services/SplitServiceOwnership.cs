using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Roslyn.Services;

/// <summary>What each partition of a service split receives and what the facade stops declaring.</summary>
/// <param name="PartitionMembers">Per partition, the source members it declares, in source order.</param>
/// <param name="Dropped">Private source members only partitions own.</param>
/// <param name="CopiedReadonlyFields">Readonly fields each owning partition declares as its own <c>private readonly</c> copy.</param>
internal sealed record SplitServiceAllocation(
    IReadOnlyList<IReadOnlyList<MemberDeclarationSyntax>> PartitionMembers,
    IReadOnlySet<MemberDeclarationSyntax> Dropped,
    IReadOnlySet<MemberDeclarationSyntax> CopiedReadonlyFields);

/// <summary>
/// Decides from bound symbols which members of a split service travel with the listed methods, and
/// refuses a split whose groups are coupled or whose output would not behave like the source. Member
/// bodies are never rewritten.
/// </summary>
internal static partial class SplitServiceOwnership
{
    private const string ToolName = "split_service_with_di_preview";

    public static async Task<SplitServiceAllocation> AnalyzeAsync(
        Solution solution,
        SemanticModel model,
        TypeDeclarationSyntax declaration,
        IReadOnlyList<SplitServicePartition> partitions,
        IReadOnlyList<(SyntaxToken Field, ExpressionSyntax Value)> constructorCopies,
        CancellationToken ct)
    {
        var type = model.GetDeclaredSymbol(declaration, ct)
            ?? throw InvalidOperationErrors.Internal("The split-service source type has no symbol.");
        RefuseUnsupportedSource(declaration, type);
        var clones = await CallsMemberwiseCloneAsync(solution, model, type, ct).ConfigureAwait(false);
        return new Analysis(model, declaration, type, partitions, constructorCopies, ct).Run(clones);
    }

    private static void RefuseUnsupportedSource(TypeDeclarationSyntax declaration, INamedTypeSymbol type)
    {
        var kind = type switch
        {
            { IsRecord: true } => "a record",
            { TypeKind: TypeKind.Interface } => "an interface",
            { IsStatic: true } => "a static class",
            { IsGenericType: true } => "generic",
            _ => null,
        };
        if (kind is not null)
        {
            throw new PublicInvalidOperationException($"'{type.Name}' is {kind}, which {ToolName} does not support.");
        }

        RefuseUnreadableDisabledCode(declaration, type);
    }

    // Disabled code is never bound. It is accepted only where it travels with one member's body and
    // cannot name anything whose place the split decides.
    private static void RefuseUnreadableDisabledCode(TypeDeclarationSyntax declaration, INamedTypeSymbol type)
    {
        var disabled = declaration.DescendantTrivia()
            .Where(trivia => trivia.IsKind(SyntaxKind.DisabledTextTrivia) && trivia.SpanStart >= declaration.SpanStart)
            .ToArray();
        if (disabled.Length == 0)
        {
            return;
        }

        var names = new HashSet<string>(StringComparer.Ordinal) { "this", "base" };
        for (var current = type; current is not null; current = current.BaseType)
        {
            names.UnionWith(current.GetMembers().Select(member => member.Name));
        }

        for (var outer = type.ContainingType; outer is not null; outer = outer.ContainingType)
        {
            names.UnionWith(outer.GetMembers().Select(member => member.Name));
        }

        var escapesBody = declaration.SyntaxTree.GetRoot().DescendantTrivia()
            .Select(trivia => trivia.GetStructure())
            .OfType<IfDirectiveTriviaSyntax>()
            .Select(directive => directive.GetRelatedDirectives())
            // A chain with no directive in the type wraps all of it, so it travels with the file.
            .Any(chain => chain.Any(directive => declaration.Span.Contains(directive.Span)) &&
                disabled.Any(text => text.SpanStart > chain[0].SpanStart && text.SpanStart < chain[^1].SpanStart) &&
                !IsInsideOneBody(chain, declaration));
        if (escapesBody || disabled.Any(text => Word().Matches(text.ToString()).Any(word => names.Contains(word.Value))))
        {
            throw new PublicInvalidOperationException(
                $"'{type.Name}' contains disabled '#if' code that {ToolName} cannot analyze: it reaches outside one method body, " +
                "or names a member, 'this' or 'base'. Remove the disabled code, then split.");
        }
    }

    /// <summary>
    /// Whether every directive of a conditional chain sits between the braces of one method,
    /// constructor or accessor body, or inside one arrow expression, within <paramref name="scope"/>.
    /// </summary>
    public static bool IsInsideOneBody(IReadOnlyList<DirectiveTriviaSyntax> chain, SyntaxNode scope) =>
        scope.DescendantNodesAndSelf().Any(node => node switch
        {
            BlockSyntax { Parent: BaseMethodDeclarationSyntax or AccessorDeclarationSyntax } block =>
                chain.All(directive => directive.SpanStart >= block.OpenBraceToken.Span.End &&
                    directive.Span.End <= block.CloseBraceToken.SpanStart),
            ArrowExpressionClauseSyntax arrow => chain.All(directive => arrow.Span.Contains(directive.Span)),
            _ => false,
        });

    [GeneratedRegex(@"\w+")]
    private static partial Regex Word();

    // A shallow copy shares a moved partition between the original and the clone.
    private static async Task<bool> CallsMemberwiseCloneAsync(
        Solution solution, SemanticModel model, INamedTypeSymbol type, CancellationToken ct)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            foreach (var reference in current.DeclaringSyntaxReferences)
            {
                var node = await reference.GetSyntaxAsync(ct).ConfigureAwait(false);
                var owner = node.SyntaxTree == model.SyntaxTree
                    ? model
                    : solution.GetDocument(node.SyntaxTree) is { } document
                        ? await document.GetSemanticModelAsync(ct).ConfigureAwait(false)
                        : null;

                // A declaration that cannot be bound may clone.
                if (owner is null || node.DescendantNodes().OfType<SimpleNameSyntax>().Any(name =>
                        Symbols(owner, name, ct).Any(symbol => symbol is IMethodSymbol
                        {
                            Name: "MemberwiseClone",
                            ContainingType.SpecialType: SpecialType.System_Object,
                        })))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Refuses the preview when the pending files add a compiler error, or when a name in a moved member
    /// no longer binds to what it bound to in the source type.
    /// </summary>
    public static async Task RefuseBrokenOutputAsync(
        Document source,
        TypeDeclarationSyntax declaration,
        IReadOnlyList<SplitServicePartition> partitions,
        SplitServiceAllocation allocation,
        IReadOnlyList<CompositeFileMutation> mutations,
        CancellationToken ct)
    {
        var baseline = source.Project.Solution;
        var sourceIds = baseline.GetDocumentIdsWithFilePath(source.FilePath);
        var projectIds = sourceIds.Select(id => id.ProjectId).Distinct().ToArray();
        var pending = baseline;
        var partitionDocuments = new List<(DocumentId Source, DocumentId Partition, int Index)>();

        // Partition files precede the facade edit, in partition order.
        for (var index = 0; index < mutations.Count; index++)
        {
            var mutation = mutations[index];
            var text = SourceText.From(mutation.UpdatedContent!, Encoding.UTF8);
            if (mutation.Mode != CompositeFileMutationMode.Create)
            {
                foreach (var id in sourceIds)
                {
                    pending = pending.WithDocumentText(id, text);
                }

                continue;
            }

            foreach (var sourceId in sourceIds)
            {
                var id = DocumentId.CreateNewId(sourceId.ProjectId);
                pending = pending.AddDocument(
                    id, Path.GetFileName(mutation.FilePath), text, source.Folders, mutation.FilePath);
                partitionDocuments.Add((sourceId, id, index));
            }
        }

        var errors = await PreviewCompilationDelta.IntroducedErrorsAsync(
            baseline, pending, projectIds, PreviewCompilationDelta.DocumentKey, ct).ConfigureAwait(false);
        if (errors.Count > 0)
        {
            var ids = InterfaceNullableProjection.FormatIds(errors.Select(error => error.Diagnostic));
            throw new PublicInvalidOperationException(
                $"{ToolName} would produce code that does not compile ({ids}). Choose members whose split compiles.");
        }

        foreach (var (sourceId, partitionId, index) in partitionDocuments)
        {
            var before = baseline.GetDocument(sourceId)!;
            var after = pending.GetDocument(partitionId)!;
            var beforeRoot = (await before.GetSyntaxRootAsync(ct).ConfigureAwait(false))!;
            var afterRoot = (await after.GetSyntaxRootAsync(ct).ConfigureAwait(false))!;
            var beforeModel = (await before.GetSemanticModelAsync(ct).ConfigureAwait(false))!;
            var afterModel = (await after.GetSemanticModelAsync(ct).ConfigureAwait(false))!;

            var sourceType = beforeModel.GetDeclaredSymbol((TypeDeclarationSyntax)beforeRoot.FindNode(declaration.Span), ct)!;
            var partitionDeclaration = afterRoot.DescendantNodes().OfType<ClassDeclarationSyntax>()
                .First(candidate => candidate.Identifier.ValueText == partitions[index].TypeName);
            var partitionType = afterModel.GetDeclaredSymbol(partitionDeclaration, ct)!;

            // The only constructor a partition declares directly is the synthesized one.
            var copies = partitionDeclaration.Members.Where(member => member is not ConstructorDeclarationSyntax);
            foreach (var (original, copy) in allocation.PartitionMembers[index].Zip(copies))
            {
                var originalMember = (MemberDeclarationSyntax)beforeRoot.FindNode(original.Span);
                var stripped = originalMember is MethodDeclarationSyntax method &&
                    partitions[index].MemberNames.Contains(method.Identifier.ValueText, StringComparer.Ordinal);
                var originalNames = Names(originalMember, stripped).ToArray();
                var copiedNames = Names(copy, stripped).ToArray();
                for (var i = 0; i < Math.Max(originalNames.Length, copiedNames.Length); i++)
                {
                    if (i < originalNames.Length && i < copiedNames.Length &&
                        BindingKey(beforeModel, originalNames[i], sourceType, ct) ==
                        BindingKey(afterModel, copiedNames[i], partitionType, ct))
                    {
                        continue;
                    }

                    var name = originalNames.ElementAtOrDefault(i)?.Identifier.ValueText;
                    throw new PublicInvalidOperationException(
                        $"{ToolName} would change what '{name}' binds to in a member moving to partitions[{index}], " +
                        "for example through a namespace-scoped using the partition file does not carry. " +
                        "Qualify the name in the source, then split.");
                }
            }
        }
    }

    private static IEnumerable<SimpleNameSyntax> Names(MemberDeclarationSyntax member, bool skipAttributes) =>
        (skipAttributes ? member.ChildNodes().Where(node => node is not AttributeListSyntax) : [member])
        .SelectMany(node => node.DescendantNodesAndSelf().OfType<SimpleNameSyntax>());

    private static string BindingKey(SemanticModel model, SimpleNameSyntax name, INamedTypeSymbol self, CancellationToken ct) =>
        string.Join("|", Symbols(model, name, ct).Select(symbol => SymbolKey(symbol, self)).Order(StringComparer.Ordinal));

    // A member declared in `self` is keyed relative to it, so a source member and its partition copy match.
    private static string SymbolKey(ISymbol symbol, INamedTypeSymbol self)
    {
        switch (symbol)
        {
            case ILocalSymbol or IParameterSymbol or IRangeVariableSymbol or ILabelSymbol or ITypeParameterSymbol
                or IMethodSymbol { MethodKind: MethodKind.LocalFunction }:
                return $"{symbol.Kind}:{symbol.Name}";
            case IArrayTypeSymbol array:
                return SymbolKey(array.ElementType, self) + "[]";
            case IPointerTypeSymbol pointer:
                return SymbolKey(pointer.PointedAtType, self) + "*";
            case INamespaceSymbol or IDynamicTypeSymbol:
                return symbol.ToDisplayString();
        }

        if (symbol is IMethodSymbol { ReducedFrom: { } extension })
        {
            symbol = extension;
        }

        var container = symbol.ContainingType is { } outer
            ? SymbolEqualityComparer.Default.Equals(outer.OriginalDefinition, self)
                ? "<self>"
                : SymbolKey(outer, self)
            : $"{symbol.ContainingAssembly?.Name}:{symbol.ContainingNamespace?.ToDisplayString()}";
        var arguments = symbol switch
        {
            INamedTypeSymbol named => string.Join(",", named.TypeArguments.Select(argument => SymbolKey(argument, self))),
            IMethodSymbol method => string.Join(",", method.TypeArguments.Select(argument => SymbolKey(argument, self))) +
                "(" + string.Join(",", method.Parameters.Select(parameter => SymbolKey(parameter.Type, self))) + ")",
            _ => string.Empty,
        };
        return $"{container}.{symbol.MetadataName}<{arguments}>";
    }

    private static IEnumerable<ISymbol> Symbols(SemanticModel model, SimpleNameSyntax name, CancellationToken ct)
    {
        var info = model.GetSymbolInfo(name, ct);
        return info.Symbol is { } symbol ? [symbol] : info.CandidateSymbols;
    }

    /// <summary>One direct member declaration of the source type: the smallest thing that can move.</summary>
    private sealed record Unit(MemberDeclarationSyntax Node, IReadOnlyList<ISymbol> Declared, int? Group)
    {
        public ISymbol Symbol => Declared[0];
        public string Name => string.Join("', '", Declared.Select(symbol => symbol.Name));

        public bool IsPrivate => Symbol.DeclaredAccessibility == Accessibility.Private && !IsExplicitImplementation;

        private bool IsExplicitImplementation => Symbol switch
        {
            IMethodSymbol method => method.ExplicitInterfaceImplementations.Length > 0,
            IPropertySymbol property => property.ExplicitInterfaceImplementations.Length > 0,
            IEventSymbol @event => @event.ExplicitInterfaceImplementations.Length > 0,
            _ => false,
        };

        public bool IsReadonlyUninitializedField => Node is FieldDeclarationSyntax member &&
            member.Modifiers.Any(SyntaxKind.ReadOnlyKeyword) && !member.Modifiers.Any(SyntaxKind.StaticKeyword) &&
            member.Declaration.Variables.All(variable => variable.Initializer is null);

        // Each owner can declare its own copy without splitting state.
        public bool IsCopyable => IsReadonlyUninitializedField || Symbol is IFieldSymbol { IsConst: true };

        public bool IsMutableInstanceState => !Symbol.IsStatic && Symbol switch
        {
            IFieldSymbol state => !state.IsReadOnly && !state.IsConst,
            IEventSymbol => Node is EventFieldDeclarationSyntax,
            // A `field` backing store can be written by any accessor; an auto-property only through `set`.
            IPropertySymbol value => Node is PropertyDeclarationSyntax property &&
                (property.DescendantNodes().OfType<FieldExpressionSyntax>().Any() ||
                 value.SetMethod is { IsInitOnly: false } && property.AccessorList!.Accessors.Any(accessor =>
                     accessor.Body is null && accessor.ExpressionBody is null)),
            _ => false,
        };
    }

    private sealed class Analysis
    {
        private const int Retained = -1;

        private readonly SemanticModel _model;
        private readonly TypeDeclarationSyntax _declaration;
        private readonly INamedTypeSymbol _type;
        private readonly int _partitionCount;
        private readonly IReadOnlyList<(SyntaxToken Field, ExpressionSyntax Value)> _copies;
        private readonly CancellationToken _ct;
        private readonly List<Unit> _units = [];
        private readonly Dictionary<ISymbol, Unit> _declared = new(SymbolEqualityComparer.Default);
        private readonly SortedSet<string> _refusals = new(StringComparer.Ordinal);
        // Listed methods taken as a delegate, by the side (partition index or Retained) that takes them.
        private readonly HashSet<(Unit Method, int Side)> _delegates = [];

        public Analysis(
            SemanticModel model,
            TypeDeclarationSyntax declaration,
            INamedTypeSymbol type,
            IReadOnlyList<SplitServicePartition> partitions,
            IReadOnlyList<(SyntaxToken Field, ExpressionSyntax Value)> copies,
            CancellationToken ct)
        {
            (_model, _declaration, _type, _copies, _ct) = (model, declaration, type, copies, ct);
            _partitionCount = partitions.Count;
            foreach (var member in declaration.Members)
            {
                ISymbol[] symbols = member is BaseFieldDeclarationSyntax field
                    ? field.Declaration.Variables.Select(variable => model.GetDeclaredSymbol(variable, ct)!).ToArray()
                    : model.GetDeclaredSymbol(member, ct) is { } symbol ? [symbol] : [];
                if (symbols.Length == 0)
                {
                    continue;
                }

                int? group = null;
                if (member is MethodDeclarationSyntax method)
                {
                    for (var index = 0; index < partitions.Count; index++)
                    {
                        if (partitions[index].MemberNames.Contains(method.Identifier.ValueText, StringComparer.Ordinal))
                        {
                            group = index;
                        }
                    }
                }

                var unit = new Unit(member, symbols, group);
                _units.Add(unit);
                foreach (var declared in symbols)
                {
                    _declared[declared] = unit;
                }
            }
        }

        private void RefuseUnforwardableMethod(Unit unit)
        {
            var method = (IMethodSymbol)unit.Symbol;
            if (method.IsVirtual || method.IsOverride || method.IsAbstract)
            {
                Refuse("is virtual, abstract or override, and the partition would not take part in dispatch");
            }

            if (method.ExplicitInterfaceImplementations.Length > 0)
            {
                Refuse("is an explicit interface implementation, which a partition cannot declare");
            }

            // Only a non-private listed method gets a forwarding stub.
            if (!unit.IsPrivate)
            {
                if (method.IsStatic)
                {
                    Refuse("is static, and the stub would call it through an instance partition field; remove it from memberNames");
                }

                if (method.IsVararg)
                {
                    Refuse("takes '__arglist', which a stub cannot pass on");
                }
            }

            void Refuse(string reason) => _refusals.Add($"listed method '{unit.Name}' {reason}");
        }

        public SplitServiceAllocation Run(bool clones)
        {
            var moved = Enumerable.Range(0, _partitionCount).Select(MovedReach).ToArray();
            var retained = RetainedReach(moved);
            var owned = moved.SelectMany(reach => reach).ToHashSet();
            var dropped = owned.Where(unit => unit.IsPrivate && !retained.Contains(unit)).ToHashSet();

            RefuseSharedUnits(moved, retained);
            RefuseSplitDelegates();
            RefuseUnconstructedPartitionUses(dropped, retained);
            foreach (var unit in _units.Where(unit => unit.Group is not null))
            {
                RefuseUnforwardableMethod(unit);
            }

            if (_type.TypeKind == TypeKind.Struct || clones)
            {
                foreach (var unit in owned.Where(unit => unit.IsMutableInstanceState))
                {
                    _refusals.Add($"moved mutable state '{unit.Name}' would be shared by copies of the source instance");
                }
            }

            if (_refusals.Count > 0)
            {
                throw new PublicInvalidOperationException(
                    $"{ToolName} cannot split '{_type.Name}' without changing its behavior: {string.Join("; ", _refusals)}. " +
                    "Move coupled members into one partition or remove the coupling, then split.");
            }

            return new SplitServiceAllocation(
                moved.Select(reach => (IReadOnlyList<MemberDeclarationSyntax>)_units
                    .Where(reach.Contains).Select(unit => unit.Node).ToArray()).ToArray(),
                dropped.Select(unit => unit.Node).ToHashSet(),
                owned.Where(unit => unit.IsReadonlyUninitializedField).Select(unit => unit.Node).ToHashSet());
        }

        // A partition's listed methods plus everything they use that can move with them.
        private HashSet<Unit> MovedReach(int group)
        {
            var reach = _units.Where(unit => unit.Group == group).ToHashSet();
            var queue = new Queue<Unit>(reach);
            var side = $"partitions[{group}]";
            while (queue.TryDequeue(out var unit))
            {
                foreach (var node in MovedNodes(unit).SelectMany(node => node.DescendantNodesAndSelf()))
                {
                    if (node is ThisExpressionSyntax or BaseExpressionSyntax)
                    {
                        RefuseEscapingInstance(unit, (ExpressionSyntax)node, group);
                    }

                    if (node is not SimpleNameSyntax name)
                    {
                        continue;
                    }

                    foreach (var symbol in Symbols(_model, name, _ct))
                    {
                        RefuseUnreachableMember(unit, name, symbol);
                        if (UnitOf(symbol) is not { } target)
                        {
                            continue;
                        }

                        if (target.Group is { } owner)
                        {
                            if (owner != group)
                            {
                                _refusals.Add($"{side} uses '{symbol.Name}', which moves to partitions[{owner}]");
                            }
                            else if (IsDelegateUse(name, symbol))
                            {
                                _delegates.Add((target, group));
                            }
                        }
                        else if (!target.IsPrivate && !target.IsCopyable)
                        {
                            _refusals.Add($"{side} uses '{symbol.Name}', which stays on the facade");
                        }
                        else if (reach.Add(target))
                        {
                            queue.Enqueue(target);
                        }
                    }
                }
            }

            return reach;
        }

        private HashSet<Unit> RetainedReach(IReadOnlyList<HashSet<Unit>> moved)
        {
            var reach = new HashSet<Unit>();
            var queue = new Queue<Unit>();
            var roots = new List<SyntaxNode>(_declaration.ChildNodes().Where(node => node is not MemberDeclarationSyntax));
            // The facade constructor declares a local of each moved field's type.
            roots.AddRange(_copies
                .Where(copy => moved.Any(set => set.Any(unit => unit.Declared.Any(symbol => symbol.Name == copy.Field.ValueText))))
                .Select(copy => ((VariableDeclarationSyntax)copy.Field.Parent!.Parent!).Type));

            foreach (var unit in _units)
            {
                if (unit.Group is not null)
                {
                    roots.AddRange(StubNodes(unit));
                }
                else if (!unit.IsPrivate || unit.Node is ConstructorDeclarationSyntax || !moved.Any(set => set.Contains(unit)))
                {
                    reach.Add(unit);
                    queue.Enqueue(unit);
                }
            }

            foreach (var root in roots)
            {
                Visit(root);
            }

            while (queue.TryDequeue(out var unit))
            {
                Visit(unit.Node);
            }

            return reach;

            void Visit(SyntaxNode root)
            {
                foreach (var name in root.DescendantNodesAndSelf().OfType<SimpleNameSyntax>())
                {
                    if (IsCopyTarget(name))
                    {
                        continue;
                    }

                    foreach (var symbol in Symbols(_model, name, _ct))
                    {
                        if (UnitOf(symbol) is not { } target)
                        {
                            continue;
                        }

                        if (target.Group is { } owner)
                        {
                            if (target.IsPrivate)
                            {
                                _refusals.Add($"private method '{target.Name}' moves to partitions[{owner}] and is also used by the facade");
                            }
                            else if (IsDelegateUse(name, symbol))
                            {
                                _delegates.Add((target, Retained));
                            }
                        }
                        else if (reach.Add(target))
                        {
                            queue.Enqueue(target);
                        }
                    }
                }
            }
        }

        private void RefuseSharedUnits(IReadOnlyList<HashSet<Unit>> moved, HashSet<Unit> retained)
        {
            foreach (var unit in _units.Where(unit => unit.Group is null && unit.IsPrivate && !unit.IsCopyable))
            {
                var users = moved.Select((set, index) => set.Contains(unit) ? $"partitions[{index}]" : null)
                    .Append(retained.Contains(unit) ? "the facade" : null)
                    .OfType<string>()
                    .ToArray();
                if (users.Length > 1)
                {
                    _refusals.Add($"'{unit.Name}' is used by {string.Join(" and ", users)}");
                }
            }
        }

        // The facade's delegate targets the facade and the partition's targets the partition.
        private void RefuseSplitDelegates()
        {
            foreach (var (method, side) in _delegates)
            {
                if (side != Retained && !method.IsPrivate && _delegates.Contains((method, Retained)))
                {
                    _refusals.Add($"'{method.Name}' is taken as a delegate by both partitions[{side}] and the facade");
                }
            }
        }

        // Code that runs before the facade constructor creates the partitions must not need one.
        private void RefuseUnconstructedPartitionUses(HashSet<Unit> dropped, HashSet<Unit> retained)
        {
            foreach (var (field, value) in _copies)
            {
                foreach (var unit in AllReach([value]).Where(unit => unit.Group is not null || dropped.Contains(unit)))
                {
                    _refusals.Add(
                        $"the constructor copy into '{field.ValueText}' reaches '{unit.Name}', which the split moves off the facade");
                }
            }

            var hasConstructor = _units.Any(unit => unit.Symbol is IMethodSymbol { MethodKind: MethodKind.Constructor });
            if (!hasConstructor || _type.TypeKind != TypeKind.Class ||
                _type.BaseType is not { SpecialType: not SpecialType.System_Object })
            {
                return;
            }

            foreach (var unit in retained.Where(unit => unit.Symbol.IsOverride))
            {
                foreach (var listed in AllReach([unit.Node]).Where(target => target.Group is not null))
                {
                    _refusals.Add(
                        $"override '{unit.Name}' reaches '{listed.Name}' and can run from the base constructor before the partitions exist");
                }
            }
        }

        private HashSet<Unit> AllReach(IEnumerable<SyntaxNode> roots)
        {
            var reach = new HashSet<Unit>();
            var queue = new Queue<SyntaxNode>(roots);
            while (queue.TryDequeue(out var root))
            {
                foreach (var name in root.DescendantNodesAndSelf().OfType<SimpleNameSyntax>())
                {
                    foreach (var symbol in Symbols(_model, name, _ct))
                    {
                        if (UnitOf(symbol) is { } target && reach.Add(target))
                        {
                            queue.Enqueue(target.Node);
                        }
                    }
                }
            }

            return reach;
        }

        // The unit declaring a member. A local or parameter is not a use of the member around it.
        private Unit? UnitOf(ISymbol symbol)
        {
            if (symbol is ILocalSymbol or IParameterSymbol or IRangeVariableSymbol or ILabelSymbol
                or ITypeParameterSymbol or IMethodSymbol { MethodKind: MethodKind.LocalFunction })
            {
                return null;
            }

            for (ISymbol? current = symbol.OriginalDefinition; current is not null; current = current.ContainingSymbol)
            {
                if (_declared.TryGetValue(current, out var unit))
                {
                    return unit;
                }
            }

            return null;
        }

        // A listed method's attributes stay on its stub; the rest of it moves.
        private static IEnumerable<SyntaxNode> MovedNodes(Unit unit) =>
            unit.Group is null ? [unit.Node] : unit.Node.ChildNodes().Where(node => node is not AttributeListSyntax);

        private static IEnumerable<SyntaxNode> StubNodes(Unit unit)
        {
            var method = (MethodDeclarationSyntax)unit.Node;
            if (unit.IsPrivate)
            {
                return method.AttributeLists;
            }

            return method.ChildNodes().Where(node => node is not (BlockSyntax or ArrowExpressionClauseSyntax));
        }

        private bool IsCopyTarget(SimpleNameSyntax name) => _copies.Any(copy =>
            copy.Value.Parent is AssignmentExpressionSyntax assignment && assignment.Left.Span.Contains(name.Span));

        private bool IsDelegateUse(SimpleNameSyntax name, ISymbol symbol)
        {
            if (symbol is not IMethodSymbol)
            {
                return false;
            }

            ExpressionSyntax expression = name.Parent is MemberAccessExpressionSyntax access && access.Name == name
                ? access
                : name;
            if (expression.Parent is InvocationExpressionSyntax invocation && invocation.Expression == expression)
            {
                return false;
            }

            return !name.Ancestors().OfType<InvocationExpressionSyntax>().Any(call =>
                call.Expression is IdentifierNameSyntax { Identifier.ValueText: "nameof" } &&
                _model.GetSymbolInfo(call, _ct).Symbol is null);
        }

        private bool IsDirectlyInSource(SyntaxNode node) =>
            node.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault() == _declaration;

        // `this.<owned member>` reads the same on a partition; any other `this` or `base` does not.
        private void RefuseEscapingInstance(Unit unit, ExpressionSyntax instance, int group)
        {
            if (!IsDirectlyInSource(instance))
            {
                return;
            }

            if (instance is ThisExpressionSyntax && instance.Parent is MemberAccessExpressionSyntax access &&
                access.Expression == instance &&
                Symbols(_model, access.Name, _ct).Any(symbol =>
                    SymbolEqualityComparer.Default.Equals(symbol.ContainingType?.OriginalDefinition, _type) &&
                    UnitOf(symbol) is { } target &&
                    (target.Group == group || target.Group is null && (target.IsPrivate || target.IsCopyable))))
            {
                return;
            }

            _refusals.Add($"'{unit.Name}' (partitions[{group}]) uses 'this' or 'base' for something other than a member moving with it");
        }

        private void RefuseUnreachableMember(Unit unit, SimpleNameSyntax name, ISymbol symbol)
        {
            if (symbol is not (IFieldSymbol or IPropertySymbol or IEventSymbol or INamedTypeSymbol
                or IMethodSymbol { MethodKind: not MethodKind.LocalFunction }) ||
                symbol.ContainingType?.OriginalDefinition is not { } container)
            {
                return;
            }

            var receiver = name.Parent switch
            {
                MemberAccessExpressionSyntax access when access.Name == name => access.Expression,
                MemberBindingExpressionSyntax binding => binding,
                QualifiedNameSyntax qualified when qualified.Right == name => qualified.Left,
                AliasQualifiedNameSyntax alias when alias.Name == name => alias.Alias,
                AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax } initializer when initializer.Left == name => initializer,
                BaseExpressionColonSyntax colon => colon,
                _ => (SyntaxNode?)null,
            };

            if (SymbolEqualityComparer.Default.Equals(container, _type))
            {
                if (receiver is not (null or ThisExpressionSyntax))
                {
                    _refusals.Add($"'{unit.Name}' accesses '{symbol.Name}' through the source type or another instance");
                }

                return;
            }

            if (receiver is not null)
            {
                return;
            }

            var inherited = IsDirectlyInSource(name) && BaseTypes().Contains(container, SymbolEqualityComparer.Default) &&
                !(container.SpecialType == SpecialType.System_Object && symbol.IsStatic);
            if (inherited || OuterTypes().Contains(container, SymbolEqualityComparer.Default))
            {
                _refusals.Add($"'{unit.Name}' uses inherited or outer-type member '{symbol.Name}'");
            }
        }

        private IEnumerable<ISymbol> BaseTypes()
        {
            for (var current = _type.BaseType; current is not null; current = current.BaseType)
            {
                yield return current.OriginalDefinition;
            }
        }

        private IEnumerable<ISymbol> OuterTypes()
        {
            for (var current = _type.ContainingType; current is not null; current = current.ContainingType)
            {
                yield return current.OriginalDefinition;
            }
        }
    }
}
