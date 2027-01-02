using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Roslyn.Services;

/// <summary>
/// Holds an extracted type's new file to one invariant: in every build configuration of the conditionals
/// around the source type, the file declares the type only where the source does, in the same namespace and
/// under the same externs and usings. The loaded configuration's syntax alone cannot show this, because a
/// directive chain can switch the whole namespace layout and close after the type.
/// <para>
/// The emitter's own file is kept whenever it holds. Otherwise the new file is the source file itself with
/// the type replaced and every other declaration deleted, so the directives and disabled text stay where
/// they are. This never throws for a caller's input: it keeps, replaces or refuses.
/// </para>
/// </summary>
internal static class TypeExtractionNamespace
{
    private const int MaxSymbols = 8;

    private const string LayoutRefusal =
        "Cannot extract: the new file cannot repeat the conditional compilation around the source type so that " +
        "every build configuration keeps the same namespace and usings. Make the namespace declarations, their " +
        "usings and any enclosing #if the same in every configuration, then preview again.";

    private const string SymbolLimitRefusal =
        "Cannot extract: more than 8 preprocessor symbols control conditionals around the source type, which is " +
        "too many build configurations to verify. Reduce the symbols used outside the type's body, then preview again.";

    private sealed record Configuration(CSharpParseOptions Options, bool DeclaresType, IReadOnlyList<string> Scopes);

    /// <returns>
    /// <paramref name="pending"/> itself when the emitted file holds, a solution with a replaced file, or a
    /// refusal message and no solution.
    /// </returns>
    public static async Task<(Solution? Solution, string? Refusal)> ReconcileAsync(
        Solution baseline,
        Solution pending,
        DocumentId newDocumentId,
        CompilationUnitSyntax sourceRoot,
        TypeDeclarationSyntax typeDecl,
        CompilationUnitSyntax emitted,
        string newTypeName,
        CancellationToken ct)
    {
        var symbols = FrameSymbols(sourceRoot, typeDecl);
        if (symbols.Length == 0)
            return (pending, null);
        if (symbols.Length > MaxSymbols)
            return (null, SymbolLimitRefusal);

        var source = sourceRoot.SyntaxTree.GetText(ct);
        var configurations = Configurations(sourceRoot, typeDecl, symbols, ct);
        if (Holds(emitted.ToFullString(), newTypeName, configurations, ct))
            return (pending, null);

        // A nested type's frame would repeat its outer type's header and members around the new type.
        if (typeDecl.Parent is TypeDeclarationSyntax)
            return (null, LayoutRefusal);

        var projected = ProjectSourceFrame(source, sourceRoot, typeDecl, emitted);
        if (!Holds(projected, newTypeName, configurations, ct))
            return (null, LayoutRefusal);

        var replaced = pending.WithDocumentText(newDocumentId, SourceText.From(projected));
        var introduced = await PreviewCompilationDelta.IntroducedErrorsAsync(
            baseline, replaced, [newDocumentId.ProjectId], PreviewCompilationDelta.DocumentKey, ct).ConfigureAwait(false);
        return introduced.Count == 0 ? (replaced, null) : (null, LayoutRefusal);
    }

    /// <summary>
    /// The symbols of every conditional chain that can change what surrounds the type. A chain inside the
    /// type's braces, or inside one sibling declaration with balanced braces in each disabled branch, cannot.
    /// </summary>
    private static string[] FrameSymbols(CompilationUnitSyntax root, TypeDeclarationSyntax typeDecl)
    {
        var siblings = Siblings(typeDecl);
        var body = TextSpan.FromBounds(typeDecl.OpenBraceToken.Span.End, typeDecl.CloseBraceToken.SpanStart);
        var trivia = root.DescendantTrivia(descendIntoTrivia: true).ToArray();

        var symbols = new HashSet<string>(StringComparer.Ordinal);
        foreach (var opening in trivia.Where(item => item.IsKind(SyntaxKind.IfDirectiveTrivia)))
        {
            var chain = ((DirectiveTriviaSyntax)opening.GetStructure()!).GetRelatedDirectives();
            var span = TextSpan.FromBounds(chain[0].SpanStart, chain[^1].Span.End);
            if (body.Contains(span))
                continue;
            if (siblings.Any(sibling => sibling.Span.Contains(span))
                && trivia.Where(item => item.IsKind(SyntaxKind.DisabledTextTrivia) && span.Contains(item.Span))
                    .All(HasBalancedBraces))
                continue;

            symbols.UnionWith(chain.OfType<ConditionalDirectiveTriviaSyntax>()
                .SelectMany(directive => directive.Condition.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
                .Select(name => name.Identifier.ValueText));
        }

        return [.. symbols.Order(StringComparer.Ordinal)];
    }

    /// <summary>The declarations beside the type or beside a declaration that encloses it.</summary>
    private static MemberDeclarationSyntax[] Siblings(TypeDeclarationSyntax typeDecl)
    {
        var path = typeDecl.AncestorsAndSelf().ToHashSet();
        return typeDecl.Ancestors()
            .SelectMany(container => container.ChildNodes().OfType<MemberDeclarationSyntax>())
            .Where(member => !path.Contains(member))
            .ToArray();
    }

    private static bool HasBalancedBraces(SyntaxTrivia disabled)
    {
        var depth = 0;
        foreach (var token in SyntaxFactory.ParseTokens(disabled.ToFullString()))
        {
            if (token.IsKind(SyntaxKind.OpenBraceToken))
                depth++;
            else if (token.IsKind(SyntaxKind.CloseBraceToken) && --depth < 0)
                return false;
        }

        return depth == 0;
    }

    /// <summary>Every on/off setting of <paramref name="symbols"/> under which the source parses.</summary>
    private static List<Configuration> Configurations(
        CompilationUnitSyntax sourceRoot, TypeDeclarationSyntax typeDecl, string[] symbols, CancellationToken ct)
    {
        var loaded = (CSharpParseOptions)sourceRoot.SyntaxTree.Options;
        var held = loaded.PreprocessorSymbolNames.Except(symbols, StringComparer.Ordinal).ToArray();
        var text = sourceRoot.SyntaxTree.GetText(ct).ToString();
        var configurations = new List<Configuration>();
        for (var mask = 0; mask < 1 << symbols.Length; mask++)
        {
            ct.ThrowIfCancellationRequested();
            var options = loaded.WithPreprocessorSymbols(
                held.Concat(symbols.Where((_, index) => (mask & (1 << index)) != 0)));
            if (Parse(text, options, ct) is not { } root)
                continue;

            var type = Counterpart(root, sourceRoot, typeDecl);
            configurations.Add(new Configuration(options, type is not null, type is null ? [] : Scopes(type, root)));
        }

        return configurations;
    }

    /// <summary>
    /// The declaration of the loaded type in another setting's tree of the same text. A switched header keeps
    /// the closing brace of the shared body, and switched braces keep the name. An alternate whole declaration
    /// keeps neither: it is the same name and arity in the same namespace, written where the loaded setting
    /// reads disabled text.
    /// </summary>
    private static TypeDeclarationSyntax? Counterpart(
        CompilationUnitSyntax root, CompilationUnitSyntax loadedRoot, TypeDeclarationSyntax typeDecl)
    {
        var types = root.DescendantNodes().OfType<TypeDeclarationSyntax>().ToArray();
        var identity = Scopes(typeDecl, loadedRoot)[0];
        return types.FirstOrDefault(type => type.CloseBraceToken.SpanStart == typeDecl.CloseBraceToken.SpanStart
                || type.Identifier.SpanStart == typeDecl.Identifier.SpanStart)
            ?? types.FirstOrDefault(type => type.Identifier.ValueText == typeDecl.Identifier.ValueText
                && type.Arity == typeDecl.Arity
                && Scopes(type, root)[0] == identity
                && loadedRoot.FindTrivia(type.Identifier.SpanStart).IsKind(SyntaxKind.DisabledTextTrivia));
    }

    private static CompilationUnitSyntax? Parse(string text, CSharpParseOptions options, CancellationToken ct)
    {
        var tree = CSharpSyntaxTree.ParseText(text, options, cancellationToken: ct);
        return tree.GetDiagnostics(ct).Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            ? null
            : (CompilationUnitSyntax)tree.GetRoot(ct);
    }

    private static bool Holds(
        string candidate, string newTypeName, IReadOnlyList<Configuration> configurations, CancellationToken ct)
    {
        foreach (var configuration in configurations)
        {
            if (Parse(candidate, configuration.Options, ct) is not { } root
                || root.AttributeLists.Count > 0
                || root.Usings.Any(directive => directive.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword)))
                return false;

            var types = root.DescendantNodes()
                .Where(node => node is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax
                    && node.Parent is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
                .ToArray();
            if (!configuration.DeclaresType)
            {
                if (types.Length != 0)
                    return false;
                continue;
            }

            if (types is not [TypeDeclarationSyntax type]
                || type.Identifier.Text != newTypeName
                || !Scopes(type, root).SequenceEqual(configuration.Scopes, StringComparer.Ordinal))
                return false;
        }

        return true;
    }

    /// <summary>
    /// The namespace identity around <paramref name="declaration"/>, then each level that imports something
    /// (the file level first) with its externs and usings in order.
    /// </summary>
    private static List<string> Scopes(SyntaxNode declaration, CompilationUnitSyntax root)
    {
        var levels = new List<string>();
        var identity = string.Empty;
        void Add(IEnumerable<SyntaxNode> imports)
        {
            var texts = imports
                .Select(node => string.Join(' ', node.DescendantTokens().Select(token => token.Text)))
                .ToArray();
            if (texts.Length > 0)
                levels.Add(identity + "|" + string.Join('|', texts));
        }

        Add(root.Externs.Cast<SyntaxNode>().Concat(
            root.Usings.Where(directive => !directive.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword))));
        foreach (var scope in declaration.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse())
        {
            var name = NamespaceNameIdentity.Of(scope.Name);
            identity = identity.Length == 0 ? name : identity + "." + name;
            Add(scope.Externs.Cast<SyntaxNode>().Concat(scope.Usings));
        }

        levels.Insert(0, identity);
        return levels;
    }

    /// <summary>
    /// The source file with the type replaced by the emitted one, and without its other declarations,
    /// global usings, assembly attributes and the comments that belong to what left.
    /// </summary>
    private static string ProjectSourceFrame(
        SourceText source, CompilationUnitSyntax root, TypeDeclarationSyntax typeDecl, CompilationUnitSyntax emitted)
    {
        var lineBreak = source.ToString().Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var departing = Siblings(typeDecl);

        var changes = departing.Cast<SyntaxNode>()
            .Concat(root.Usings.Where(directive => directive.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword)))
            .Concat(root.AttributeLists)
            .Select(node => new TextChange(node.Span, RetainedDirectives(source, node, lineBreak)))
            .ToList();
        foreach (var member in departing.Append(typeDecl))
        {
            var owned = TriviaNormalizationHelper.ClassifyExteriorComments(member, []).Owned;
            // Comments sharing a line can name the whitespace between them twice; text changes may not overlap.
            changes.AddRange(TriviaNormalizationHelper.WithCommentLines(member, owned)
                .Select(trivia => trivia.FullSpan)
                .Distinct()
                .Select(span => new TextChange(span, string.Empty)));
        }

        // The emitted type keeps the indentation the emitter gave it at the loaded namespace depth. Shifting it
        // to the source's own indentation would rewrite the lines inside multi-line literals.
        var type = emitted.DescendantNodes().OfType<TypeDeclarationSyntax>().First();
        var indentation = type.GetLeadingTrivia().LastOrDefault() is var last
            && last.IsKind(SyntaxKind.WhitespaceTrivia) ? last.ToString() : string.Empty;
        type = type.ReplaceTrivia(
            type.DescendantTrivia(descendIntoTrivia: true).Where(trivia => trivia.IsKind(SyntaxKind.EndOfLineTrivia)),
            (_, _) => SyntaxFactory.EndOfLine(lineBreak));
        var lineStart = source.Lines.GetLineFromPosition(typeDecl.SpanStart).Start;
        var start = string.IsNullOrWhiteSpace(source.ToString(TextSpan.FromBounds(lineStart, typeDecl.SpanStart)))
            ? lineStart
            : typeDecl.SpanStart;
        changes.Add(new TextChange(TextSpan.FromBounds(start, typeDecl.Span.End), indentation + type.ToString()));

        return source.WithChanges(changes.OrderBy(change => change.Span.Start)).ToString();
    }

    /// <summary>
    /// What outlives a deleted declaration: the directives inside it whose partners are outside it, with the
    /// disabled text of those chains. A chain wholly inside the declaration leaves with it.
    /// </summary>
    private static string RetainedDirectives(SourceText source, SyntaxNode node, string lineBreak)
    {
        var inside = node.DescendantTrivia()
            .Where(trivia => node.Span.Contains(trivia.FullSpan.Start)
                && (trivia.IsDirective || trivia.IsKind(SyntaxKind.DisabledTextTrivia)))
            .ToArray();
        var leaving = new List<TextSpan>();
        foreach (var trivia in inside.Where(TriviaNormalizationHelper.IsBlockDirective))
        {
            var chain = ((DirectiveTriviaSyntax)trivia.GetStructure()!).GetRelatedDirectives();
            if (chain.All(part => node.Span.Contains(part.SpanStart)))
                leaving.Add(TextSpan.FromBounds(chain[0].SpanStart, chain[^1].Span.End));
        }

        var retained = string.Concat(inside
            .Where(trivia => !leaving.Any(span => span.Contains(trivia.Span.Start)))
            .Select(trivia => source.ToString(trivia.FullSpan)));
        return retained.Length == 0 ? string.Empty : lineBreak + retained;
    }
}
