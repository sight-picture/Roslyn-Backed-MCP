using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using RoslynMcp.Core.Services;

namespace RoslynMcp.Roslyn.Services;

/// <summary>
/// Finds where the compiler calls a declaration without an explicit call: enumerator, awaiter, disposal,
/// deconstruction, collection, query, handler, operator, implicit constructor and method-group uses, among others.
/// The compiler itself names the uses: a throwaway copy of the solution marks each declaration as an obsolete
/// error, and the resulting diagnostics are the uses. After a signature change, each must stay at the same site,
/// and none may exist when a surviving parameter changes position.
/// </summary>
internal sealed class ChangeSignatureImplicitUses
{
    internal const string Tag = "signature-implicit-use";
    private const string Marker = "__signatureImplicitUse|";

    private readonly string _declarationTag;
    private readonly HashSet<ProjectId> _projects;
    private readonly List<Use> _original;
    private readonly Dictionary<SyntaxNode, SyntaxAnnotation> _sites = [];
    private readonly ILookup<DocumentId, SyntaxNode> _siteDocuments;

    private sealed record Use(DocumentId? Document, SyntaxNode Node, string Key, bool IsAttribute);

    // The text of one probe document, and which source position each piece of it was copied from.
    private sealed class ProbeText
    {
        private readonly StringBuilder _text = new();
        private readonly List<(int Start, int Length, int Source)> _copies = [];

        internal void Copy(string source, TextSpan span)
        {
            _copies.Add((_text.Length, span.Length, span.Start));
            _text.Append(source, span.Start, span.Length);
        }

        internal void Insert(string text) => _text.Append(text);

        // Null for a span that lies wholly in inserted text.
        internal TextSpan? Source(TextSpan span)
        {
            int? start = null, end = null;
            foreach (var (probe, length, source) in _copies)
            {
                if (probe + length <= span.Start || probe >= Math.Max(span.End, span.Start + 1)) continue;
                start ??= source + Math.Max(0, span.Start - probe);
                end = source + Math.Min(length, span.End - probe);
            }

            return start is { } from && end is { } to ? TextSpan.FromBounds(from, Math.Max(from, to)) : null;
        }

        public override string ToString() => _text.ToString();
    }

    private ChangeSignatureImplicitUses(string declarationTag, HashSet<ProjectId> projects, List<Use> original)
    {
        _declarationTag = declarationTag;
        _projects = projects;
        _original = original;
        foreach (var use in original.Where(use => use.Document is not null))
            _sites.TryAdd(use.Node, new SyntaxAnnotation(Tag));
        _siteDocuments = original.Where(use => use.Document is not null)
            .DistinctBy(use => use.Node).ToLookup(use => use.Document!, use => use.Node);
    }

    /// <summary>The projects that can use a declaration: those declaring it and their transitive dependents.</summary>
    internal static HashSet<ProjectId> AffectedProjects(Solution solution, IEnumerable<DocumentId> declaring)
    {
        var projects = declaring.Select(id => id.ProjectId).ToHashSet();
        foreach (var id in projects.ToArray())
            projects.UnionWith(solution.GetProjectDependencyGraph().GetProjectsThatTransitivelyDependOnThisProject(id));
        return projects;
    }

    /// <summary>The compiler-chosen uses of the keyed declarations, without recording them for a later edit.</summary>
    internal static async Task<IReadOnlyList<(string Key, SyntaxNode Site)>> FindUsesAsync(
        Solution solution, IReadOnlyDictionary<DocumentId, List<(SyntaxNode Node, string Key)>> declarations,
        HashSet<ProjectId> projects, CancellationToken ct) =>
        (await FindAsync(solution, declarations, projects, ct).ConfigureAwait(false))
            .Select(use => (use.Key, use.Node)).ToList();

    /// <summary>Records the compiler-chosen uses of the declarations before the edit.</summary>
    internal static async Task<ChangeSignatureImplicitUses> CollectAsync(
        Solution solution, IReadOnlyDictionary<DocumentId, Dictionary<SyntaxNode, SyntaxAnnotation>> declarations,
        HashSet<ProjectId> projects, string declarationTag, CancellationToken ct)
    {
        var marked = declarations.ToDictionary(
            pair => pair.Key, pair => pair.Value.Select(entry => (entry.Key, Key: entry.Value.Data!)).ToList());
        var original = await FindAsync(solution, marked, projects, ct).ConfigureAwait(false);
        return new ChangeSignatureImplicitUses(declarationTag, projects, original);
    }

    /// <summary>The sites of one original document to annotate before it is rewritten. Safe to call concurrently.</summary>
    internal IEnumerable<(SyntaxNode Node, SyntaxAnnotation Annotation)> Sites(DocumentId document) =>
        _siteDocuments[document].Select(node => (node, _sites[node]));

    /// <param name="slotsShift">Whether a surviving parameter changes position, which moves what an implicit use supplies.</param>
    /// <param name="memberName">The display name of the declaration with a given key.</param>
    internal async Task VerifyAsync(
        Solution candidate, IEnumerable<DocumentId> editedDocuments, bool slotsShift,
        Func<string, string> memberName, CancellationToken ct)
    {
        if (slotsShift && _original.FirstOrDefault(use => !use.IsAttribute) is { } shifted)
            throw Refuse(memberName(shifted.Key), shifted.Node);

        var marked = new Dictionary<DocumentId, List<(SyntaxNode, string)>>();
        foreach (var id in editedDocuments.Distinct())
        {
            var root = await candidate.GetDocument(id)!.GetSyntaxRootAsync(ct).ConfigureAwait(false);
            var nodes = root!.GetAnnotatedNodes(_declarationTag)
                .Select(node => (node, node.GetAnnotations(_declarationTag).First().Data!)).ToList();
            if (nodes.Count > 0) marked[id] = nodes;
        }

        var current = await FindAsync(candidate, marked, _projects, ct).ConfigureAwait(false);
        if (slotsShift && current.FirstOrDefault(use => !use.IsAttribute) is { } appeared)
            throw Refuse(memberName(appeared.Key), appeared.Node);

        var remaining = new Dictionary<(object Site, string Key), (int Count, SyntaxNode Node)>();
        foreach (var use in _original)
        {
            var site = (use.Document is null ? (object)GeneratedSite(use.Node) : _sites[use.Node], use.Key);
            remaining[site] = (remaining.GetValueOrDefault(site).Count + 1, use.Node);
        }

        foreach (var use in current)
        {
            // An unchanged document keeps its original tree; a rewritten one keeps the annotation.
            object? site = use.Document is null ? GeneratedSite(use.Node)
                : _sites.GetValueOrDefault(use.Node) ?? use.Node.GetAnnotations(Tag).FirstOrDefault();
            if (site is null || !remaining.TryGetValue((site, use.Key), out var expected) || expected.Count == 0)
                throw Refuse(memberName(use.Key), use.Node);
            remaining[(site, use.Key)] = (expected.Count - 1, expected.Node);
        }

        foreach (var (site, expected) in remaining)
            if (expected.Count > 0) throw Refuse(memberName(site.Key), expected.Node);
    }

    // Generated trees are rebuilt by their generator and cannot carry an annotation.
    private static string GeneratedSite(SyntaxNode node) =>
        node.SyntaxTree.FilePath + "|" + node.Span + "|" + node.RawKind.ToString(CultureInfo.InvariantCulture);

    private static PublicInvalidOperationException Refuse(string member, SyntaxNode node) => new(
        $"The requested signature change alters where, or with which parameter order, the compiler calls '{member}' " +
        $"without an explicit call ({Path.GetFileName(node.SyntaxTree.FilePath)}:" +
        $"{node.SyntaxTree.GetLineSpan(node.Span).StartLinePosition.Line + 1}). Rewrite that site as an explicit call first.");

    private static async Task<List<Use>> FindAsync(
        Solution solution, IReadOnlyDictionary<DocumentId, List<(SyntaxNode Node, string Key)>> declarations,
        HashSet<ProjectId> projects, CancellationToken ct)
    {
        var probe = solution;
        var texts = new Dictionary<DocumentId, ProbeText>();
        var spreadMatters = false;
        foreach (var document in solution.Projects.Where(p => projects.Contains(p.Id)).SelectMany(p => p.Documents))
        {
            ct.ThrowIfCancellationRequested();
            var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
            var model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
            if (root is null || model is null) throw new PublicInvalidOperationException("A semantic model is unavailable.");
            var own = declarations.GetValueOrDefault(document.Id) ?? [];
            spreadMatters |= own.Any(entry => entry.Node is MethodDeclarationSyntax
            { Identifier.ValueText: "GetEnumerator" or "MoveNext" or "Dispose" });
            var suppressors = root.DescendantNodes().OfType<AttributeSyntax>()
                .Where(attribute => HidesObsoleteUses(model.GetSymbolInfo(attribute, ct).Symbol?.ContainingType))
                .ToArray();
            if (own.Count == 0 && suppressors.Length == 0) continue;

            var text = await document.GetTextAsync(ct).ConfigureAwait(false);
            var rewritten = BuildProbeText(text.ToString(), suppressors, own);
            texts[document.Id] = rewritten;
            probe = probe.WithDocumentText(document.Id, SourceText.From(rewritten.ToString(), text.Encoding ?? Encoding.UTF8));
        }

        var uses = new List<Use>();
        foreach (var project in probe.Projects.Where(p => projects.Contains(p.Id)))
        {
            var compilation = await project.GetCompilationAsync(ct).ConfigureAwait(false)
                ?? throw new PublicInvalidOperationException("A dependent project cannot be compiled for verification.");
            var found = new List<(SyntaxNode Node, TextSpan Span, string Key, bool IsAttribute)>();
            foreach (var diagnostic in compilation.GetDiagnostics(ct))
            {
                // The ID varies by construct (CS0619, CS1064 for a collection initializer), so match the message.
                if (diagnostic.Location.SourceTree is not { } tree) continue;
                if (KeyIn(diagnostic.GetMessage(CultureInfo.InvariantCulture)) is not { } key) continue;
                var node = (await tree.GetRootAsync(ct).ConfigureAwait(false))
                    .FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true);
                var model = compilation.GetSemanticModel(tree);
                if (node.FirstAncestorOrSelf<AttributeSyntax>() is { } attribute
                    && (node == attribute || node == attribute.Name))
                    found.Add((attribute, attribute.Span, key, true));
                else if (!IsExplicitUse(node, model, ct))
                    found.Add((node, node.Span, key, false));
            }

            if (spreadMatters) await AddSpreadUsesAsync(compilation, found, ct).ConfigureAwait(false);

            foreach (var (node, span, key, isAttribute) in found)
            {
                var document = probe.GetDocument(node.SyntaxTree);
                if (document is null or SourceGeneratedDocument)
                {
                    uses.Add(new Use(null, node, key, isAttribute));
                    continue;
                }

                var sourceSpan = texts.TryGetValue(document.Id, out var probeText) ? probeText.Source(span) : span;
                if (sourceSpan is null) continue;
                var root = await solution.GetDocument(document.Id)!.GetSyntaxRootAsync(ct).ConfigureAwait(false);
                uses.Add(new Use(document.Id, root!.FindNode(sourceSpan.Value, getInnermostNodeForTie: true), key, isAttribute));
            }
        }

        return uses;
    }

    // A written call or creation of the member is rewritten and verified as a call binding. A method group is
    // not: the delegate it becomes passes arguments by position.
    private static bool IsExplicitUse(SyntaxNode node, SemanticModel model, CancellationToken ct)
    {
        var callee = node.Parent switch
        {
            MemberAccessExpressionSyntax access when access.Name == node => access,
            MemberBindingExpressionSyntax binding when binding.Name == node => binding,
            _ => node,
        };
        var written = node is InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax
            or ConstructorInitializerSyntax or PrimaryConstructorBaseTypeSyntax
            || callee.Parent is InvocationExpressionSyntax invocation && invocation.Expression == callee;
        return written && MarkedKey(model.GetSymbolInfo(node, ct).Symbol) is not null;
    }

    // The key of the marked declaration behind a symbol, read from the marker the probe wrote on it.
    private static string? MarkedKey(ISymbol? symbol) => symbol is IMethodSymbol method
        ? (method.ReducedFrom ?? method).OriginalDefinition.GetAttributes()
            .Select(attribute => attribute.ConstructorArguments is [{ Value: string text }, ..] ? KeyIn(text) : null)
            .FirstOrDefault(key => key is not null)
        : null;

    private static string? KeyIn(string text)
    {
        var start = text.IndexOf(Marker, StringComparison.Ordinal);
        if (start < 0) return null;
        var key = text[(start + Marker.Length)..];
        return key[..key.IndexOf('|')];
    }

    // The compiler reports no obsolete use for a spread element, so ask what a foreach over its operand binds.
    private static async Task AddSpreadUsesAsync(
        Compilation compilation, List<(SyntaxNode Node, TextSpan Span, string Key, bool IsAttribute)> found, CancellationToken ct)
    {
        foreach (var tree in compilation.SyntaxTrees)
        {
            var root = await tree.GetRootAsync(ct).ConfigureAwait(false);
            foreach (var spread in root.DescendantNodes().OfType<SpreadElementSyntax>())
            {
                var model = compilation.GetSemanticModel(tree);
                var info = SpreadLoop(model, spread) ?? throw new PublicInvalidOperationException(
                    "A spread element cannot be checked for implicit calls to the edited member " +
                    $"({Path.GetFileName(tree.FilePath)}:{tree.GetLineSpan(spread.Span).StartLinePosition.Line + 1}). " +
                    "Rewrite it as an explicit loop first.");
                foreach (var method in new[] { info.GetEnumeratorMethod, info.MoveNextMethod, info.DisposeMethod })
                {
                    if (MarkedKey(method) is { } key) found.Add((spread, spread.Span, key, false));
                }
            }
        }
    }

    private static ForEachStatementInfo? SpreadLoop(SemanticModel model, SpreadElementSyntax spread)
    {
        var loop = SyntaxFactory.ForEachStatement(SyntaxFactory.IdentifierName("var"), "__signatureSpread",
            spread.Expression.WithoutTrivia(), SyntaxFactory.Block()).NormalizeWhitespace();
        if (model.TryGetSpeculativeSemanticModel(spread.Expression.SpanStart, loop, out var statement))
            return statement.GetForEachStatementInfo(loop);
        // A field or property initializer takes no statement, but it takes a lambda that does.
        var clause = SyntaxFactory.EqualsValueClause(SyntaxFactory.ParenthesizedLambdaExpression(SyntaxFactory.Block(loop)));
        if (spread.Ancestors().OfType<EqualsValueClauseSyntax>().FirstOrDefault() is { } initializer
            && model.TryGetSpeculativeSemanticModel(initializer.SpanStart, clause, out var value))
            return value.GetForEachStatementInfo(clause.DescendantNodes().OfType<ForEachStatementSyntax>().Single());
        return null;
    }

    // The compiler reports no obsolete use from code that is itself obsolete or experimental.
    private static bool HidesObsoleteUses(INamedTypeSymbol? attribute) => attribute?.ToDisplayString()
        is "System.ObsoleteAttribute" or "System.Diagnostics.CodeAnalysis.ExperimentalAttribute"
            or "Windows.Foundation.Metadata.DeprecatedAttribute" or "Windows.Foundation.Metadata.ExperimentalAttribute";

    private static ProbeText BuildProbeText(
        string source, IReadOnlyList<AttributeSyntax> suppressors, IReadOnlyList<(SyntaxNode Node, string Key)> declarations)
    {
        var blanked = source.ToCharArray();
        foreach (var list in suppressors.GroupBy(attribute => (AttributeListSyntax)attribute.Parent!))
        {
            // Blank in place, so every other position stays where it was.
            var tokens = list.Count() == list.Key.Attributes.Count
                ? list.Key.DescendantTokens()
                : list.SelectMany(attribute =>
                {
                    var index = list.Key.Attributes.IndexOf(attribute);
                    var retainedAfter = list.Key.Attributes.Skip(index + 1).Any(other => !list.Contains(other));
                    return attribute.DescendantTokens().Append(list.Key.Attributes.GetSeparator(retainedAfter ? index : index - 1));
                });
            foreach (var token in tokens)
                for (var i = token.SpanStart; i < token.Span.End; i++) blanked[i] = ' ';
        }

        var text = new string(blanked);
        var insertions = new List<(int Position, Action<ProbeText> Write)>();
        foreach (var (node, key) in declarations)
        {
            var method = node as BaseMethodDeclarationSyntax;
            var hasBody = method is not null && (method.Body is not null || method.ExpressionBody is not null);
            // Only one part of a partial member may carry the attribute: the one without the body.
            if (method is null || !method.Modifiers.Any(SyntaxKind.PartialKeyword)
                || !(hasBody || method.Modifiers.Any(SyntaxKind.ExternKeyword)))
                insertions.Add((node.SpanStart, probe => probe.Insert(
                    (method is null ? "[method: " : "[") + "global::System.ObsoleteAttribute(\"" + Marker + key + "|\", true)] ")));
            // A member's own body reports no use of it, so an unmarked, renamed copy of the body does.
            if (hasBody)
                insertions.Add((node.Span.End, probe => CopyBody(probe, text, method!, "__signatureBody" + node.SpanStart)));
        }

        var result = new ProbeText();
        var position = 0;
        foreach (var (at, write) in insertions.OrderBy(insertion => insertion.Position))
        {
            result.Copy(text, TextSpan.FromBounds(position, at));
            write(result);
            position = at;
        }

        result.Copy(text, TextSpan.FromBounds(position, text.Length));
        return result;
    }

    private static void CopyBody(ProbeText probe, string source, BaseMethodDeclarationSyntax member, string name)
    {
        probe.Insert(" ");
        foreach (var modifier in member.Modifiers.Where(modifier => modifier.Kind() is SyntaxKind.StaticKeyword
            or SyntaxKind.UnsafeKeyword or SyntaxKind.AsyncKeyword or SyntaxKind.ReadOnlyKeyword))
            probe.Insert(modifier.Text + " ");
        var returnType = member switch
        {
            MethodDeclarationSyntax method => method.ReturnType,
            OperatorDeclarationSyntax operation => operation.ReturnType,
            ConversionOperatorDeclarationSyntax conversion => conversion.Type,
            _ => null,
        };
        if (returnType is null) probe.Insert("void");
        else probe.Copy(source, returnType.Span);
        probe.Insert(" " + name);
        var generic = member as MethodDeclarationSyntax;
        if (generic?.TypeParameterList is { } typeParameters) probe.Copy(source, typeParameters.Span);
        probe.Copy(source, member.ParameterList.Span);
        foreach (var constraint in generic?.ConstraintClauses ?? default)
        {
            probe.Insert(" ");
            probe.Copy(source, constraint.Span);
        }

        probe.Insert(" ");
        if (member.Body is { } body)
        {
            probe.Copy(source, body.Span);
            return;
        }

        probe.Copy(source, member.ExpressionBody!.Span);
        probe.Insert(";");
    }
}
