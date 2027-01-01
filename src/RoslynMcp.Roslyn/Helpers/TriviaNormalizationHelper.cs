using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// Shared helpers for normalizing whitespace/trivia after syntax mutations
/// (removals, moves). Used by organize-usings and type-move paths to avoid
/// stray blank lines left behind by <see cref="SyntaxRemoveOptions.KeepExteriorTrivia"/>
/// and artifacts introduced by <see cref="SyntaxNodeExtensions.NormalizeWhitespace"/>.
/// </summary>
internal static class TriviaNormalizationHelper
{
    /// <summary>
    /// A file's extern aliases and usings for a new document that shares its namespace header:
    /// complete directive chains only, without the file header above the first directive.
    /// <c>Tail</c> is the trivia that closes (or follows) those imports and belongs before the next
    /// emitted token.
    /// </summary>
    public static (SyntaxList<ExternAliasDirectiveSyntax> Externs, SyntaxList<UsingDirectiveSyntax> Usings,
        IReadOnlyList<SyntaxTrivia> Tail) CopyFileImports(CompilationUnitSyntax root)
    {
        // Directive chains are read on the original nodes, before anything is stripped from them.
        var (copied, tail) = CopyWithCompleteDirectives(
            root.Externs.Cast<SyntaxNode>().Concat(root.Usings), GetTriviaAfterImports(root));
        var imports = copied.ToArray();
        if (imports.Length > 0)
        {
            var leading = imports[0].GetLeadingTrivia();
            imports[0] = imports[0].WithLeadingTrivia(
                leading.Skip(MovedDeclarationFileWriter.GetPrelude(leading).Count));
        }

        return (SyntaxFactory.List(imports.OfType<ExternAliasDirectiveSyntax>()),
            SyntaxFactory.List(imports.OfType<UsingDirectiveSyntax>()), tail);
    }

    /// <summary>
    /// True when a namespace around <paramref name="declaration"/> imports something in some build
    /// configuration. A new file then has to keep those usings in their scope.
    /// </summary>
    public static bool DeclaresScopeImports(SyntaxNode declaration) =>
        declaration.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Any(scope => scope.Usings.Count > 0 ||
            scope.Externs.SelectMany(directive => directive.GetLeadingTrivia())
                .Concat(GetTriviaAfterImports(scope)).Any(IsDisabledImportText));

    /// <summary>
    /// <paramref name="member"/> inside fresh copies of the namespaces around <paramref name="declaration"/>,
    /// each with its own imports. Flattening them into one namespace, or moving a using out of its scope,
    /// would change relative lookup and alias shadowing. Siblings and wrapper trivia are omitted.
    /// </summary>
    public static MemberDeclarationSyntax WrapInSourceNamespaces(
        SyntaxNode declaration, MemberDeclarationSyntax member)
    {
        foreach (var scope in declaration.Ancestors().OfType<BaseNamespaceDeclarationSyntax>()) // Nearest first.
        {
            var name = SyntaxFactory.ParseName(string.Concat(scope.Name.DescendantTokens().Select(token => token.Text)));
            BaseNamespaceDeclarationSyntax shell = scope is FileScopedNamespaceDeclarationSyntax
                ? SyntaxFactory.FileScopedNamespaceDeclaration(name)
                : SyntaxFactory.NamespaceDeclaration(name);
            var (externs, usings, tail) = CopyScopeImports(scope);
            member = shell.WithExterns(externs).WithUsings(usings)
                .WithMembers(SyntaxFactory.SingletonList(Prefix(member, tail)));
        }

        return member;
    }

    /// <summary>
    /// The imports for a new document that declares the namespaces around <paramref name="declaration"/>
    /// under one header. With scoped usings there is only one such namespace to carry over (a plain
    /// header keeps the scopes apart, and nested ones under a conditional header are refused);
    /// otherwise only the extern aliases travel.
    /// </summary>
    public static (SyntaxList<ExternAliasDirectiveSyntax> Externs, SyntaxList<UsingDirectiveSyntax> Usings,
        IReadOnlyList<SyntaxTrivia> Tail) CopyHeaderImports(SyntaxNode declaration, CompilationUnitSyntax root)
    {
        if (DeclaresScopeImports(declaration))
            return CopyScopeImports(declaration.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Single());

        var (externs, tail) = CopyNamespaceExterns(declaration, root);
        return (externs, default, tail);
    }

    private static (SyntaxList<ExternAliasDirectiveSyntax> Externs, SyntaxList<UsingDirectiveSyntax> Usings,
        IReadOnlyList<SyntaxTrivia> Tail) CopyScopeImports(BaseNamespaceDeclarationSyntax scope)
    {
        var (imports, tail) = CopyWithCompleteDirectives(
            scope.Externs.Cast<SyntaxNode>().Concat(scope.Usings), GetTriviaAfterImports(scope));
        return (SyntaxFactory.List(imports.OfType<ExternAliasDirectiveSyntax>()),
            SyntaxFactory.List(imports.OfType<UsingDirectiveSyntax>()), tail);
    }

    /// <summary>
    /// The extern aliases of every namespace around <paramref name="declaration"/>, for a new document
    /// that declares those namespaces as one. A name is emitted once: the nearest scope wins, and a
    /// name the file itself declares is left to the file level, where the usings can see it too.
    /// <c>Tail</c> holds the directive trivia that follows the last emitted alias.
    /// </summary>
    public static (SyntaxList<ExternAliasDirectiveSyntax> Externs, IReadOnlyList<SyntaxTrivia> Tail)
        CopyNamespaceExterns(SyntaxNode declaration, CompilationUnitSyntax root)
    {
        var scopes = declaration.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().ToArray(); // Nearest first.
        var fileNames = root.Externs.Select(directive => directive.Identifier.ValueText).ToHashSet(StringComparer.Ordinal);
        var winners = scopes.SelectMany(scope => scope.Externs)
            .Where(directive => !fileNames.Contains(directive.Identifier.ValueText))
            .DistinctBy(directive => directive.Identifier.ValueText, StringComparer.Ordinal)
            .Select(directive => directive.SpanStart)
            .ToHashSet();

        var externs = new List<ExternAliasDirectiveSyntax>();
        var pending = new List<SyntaxTrivia>();
        foreach (var scope in scopes.Reverse().Where(scope => scope.Externs.Count > 0))
        {
            var (copied, tail) = CopyWithCompleteDirectives(
                scope.Externs.Cast<SyntaxNode>().Concat(scope.Usings), GetTriviaAfterImports(scope));
            var depth = 0;
            for (var index = 0; index < scope.Externs.Count; index++)
            {
                var copy = (ExternAliasDirectiveSyntax)copied[index];
                var leading = copy.GetLeadingTrivia();
                depth += leading.Sum(DirectiveDepthChange);
                if (winners.Contains(scope.Externs[index].SpanStart))
                {
                    externs.Add(Prefix(copy, pending));
                    pending = [];
                }
                else
                {
                    pending.AddRange(leading.Where(IsDirectiveOrDisabledText));
                }
            }

            // The usings are not emitted: a chain opened among the aliases is closed by trivia on them.
            var following = copied.Skip(scope.Externs.Count).SelectMany(node => node.GetLeadingTrivia()).Concat(tail);
            foreach (var trivia in following)
            {
                if (depth <= 0)
                    break;
                if (IsDirectiveOrDisabledText(trivia))
                    pending.Add(trivia);
                depth += DirectiveDepthChange(trivia);
            }
        }

        return (SyntaxFactory.List(externs), pending);
    }

    private static int DirectiveDepthChange(SyntaxTrivia trivia) => trivia.Kind() switch
    {
        SyntaxKind.IfDirectiveTrivia or SyntaxKind.RegionDirectiveTrivia => 1,
        SyntaxKind.EndIfDirectiveTrivia or SyntaxKind.EndRegionDirectiveTrivia => -1,
        _ => 0
    };

    private static bool IsDirectiveOrDisabledText(SyntaxTrivia trivia) =>
        IsBlockDirective(trivia) || trivia.IsKind(SyntaxKind.DisabledTextTrivia);

    /// <summary>
    /// The trivia on the first token after a scope's imports. A directive chain around the last
    /// imports ends here, and a disabled block of imports lives here entirely.
    /// </summary>
    public static SyntaxTriviaList GetTriviaAfterImports(SyntaxNode scope) => scope switch
    {
        CompilationUnitSyntax unit => (unit.AttributeLists.FirstOrDefault()?.GetFirstToken()
            ?? unit.Members.FirstOrDefault()?.GetFirstToken() ?? unit.EndOfFileToken).LeadingTrivia,
        NamespaceDeclarationSyntax block =>
            (block.Members.FirstOrDefault()?.GetFirstToken() ?? block.CloseBraceToken).LeadingTrivia,
        FileScopedNamespaceDeclarationSyntax file => (file.Members.FirstOrDefault()?.GetFirstToken()
            ?? ((CompilationUnitSyntax)file.Parent!).EndOfFileToken).LeadingTrivia,
        _ => default
    };

    /// <summary>
    /// Copies nodes keeping only the conditional and region chains that are complete within the
    /// copied set (the nodes plus <paramref name="afterImports"/>). A directive whose partner stays
    /// behind is dropped on its own; disabled text travels only inside a kept conditional chain.
    /// A chain that ends in <paramref name="afterImports"/> is carried only when it concerns imports
    /// and disables nothing but imports and comments there. Kept trivia of that text is returned as
    /// <c>Tail</c>, still positioned in the source tree.
    /// </summary>
    public static (IReadOnlyList<T> Nodes, IReadOnlyList<SyntaxTrivia> Tail) CopyWithCompleteDirectives<T>(
        IEnumerable<T> nodes, SyntaxTriviaList afterImports = default) where T : SyntaxNode
    {
        var pieces = nodes.ToArray();
        var trivia = pieces.SelectMany(node => node.DescendantTrivia(descendIntoTrivia: true)).ToArray();
        var onPieces = trivia.ToHashSet();
        var copied = onPieces.Concat(afterImports).ToHashSet();
        var directives = trivia.Concat(afterImports).Select(item => item.GetStructure()).OfType<DirectiveTriviaSyntax>()
            .Where(directive => IsBlockDirective(directive.ParentTrivia)).ToArray();
        var retained = new HashSet<SyntaxTrivia>();
        var conditionalSpans = new List<(SyntaxTree? Tree, TextSpan Span)>();
        var tailSpans = new List<TextSpan>();
        foreach (var directive in directives)
        {
            var related = directive.GetRelatedDirectives();
            if (related.Count == 0 || !related.All(part => copied.Contains(part.ParentTrivia)))
                continue;
            var first = related[0];
            var last = related[^1];
            if (!(first.IsKind(SyntaxKind.IfDirectiveTrivia) && last.IsKind(SyntaxKind.EndIfDirectiveTrivia))
                && !(first.IsKind(SyntaxKind.RegionDirectiveTrivia) && last.IsKind(SyntaxKind.EndRegionDirectiveTrivia)))
                continue;
            var span = TextSpan.FromBounds(first.FullSpan.Start, last.FullSpan.End);
            if (related.Any(part => !onPieces.Contains(part.ParentTrivia)))
            {
                var disabled = afterImports
                    .Where(item => item.IsKind(SyntaxKind.DisabledTextTrivia) && span.Contains(item.FullSpan)).ToArray();
                if (!disabled.All(IsImportsOrComments) ||
                    !(onPieces.Contains(first.ParentTrivia) || disabled.Any(IsDisabledImportText)))
                    continue;
                tailSpans.Add(span);
            }

            foreach (var part in related)
                retained.Add(part.ParentTrivia);
            if (first.IsKind(SyntaxKind.IfDirectiveTrivia))
                conditionalSpans.Add((first.SyntaxTree, span));
        }

        var removed = directives.Select(directive => directive.ParentTrivia).Where(item => !retained.Contains(item))
            .Concat(trivia.Concat(afterImports).Where(item => item.IsKind(SyntaxKind.DisabledTextTrivia)
                && !conditionalSpans.Any(scope => scope.Tree == item.SyntaxTree && scope.Span.Contains(item.FullSpan))))
            .ToHashSet();
        var copies = pieces.Select(node => node.ReplaceTrivia(
            node.DescendantTrivia(descendIntoTrivia: true).Where(removed.Contains), (_, _) => default)).ToArray();

        var tail = new List<SyntaxTrivia>();
        for (var index = 0; index < afterImports.Count; index++)
        {
            var item = afterImports[index];
            // Indentation in front of a chain's opening directive sits just outside its span.
            var indentation = item.IsKind(SyntaxKind.WhitespaceTrivia) && index + 1 < afterImports.Count
                && retained.Contains(afterImports[index + 1]);
            if (!removed.Contains(item) && (indentation || tailSpans.Any(span => span.Contains(item.FullSpan))))
                tail.Add(item);
        }

        return (copies, tail);
    }

    /// <summary>A directive that is one part of a conditional or region chain.</summary>
    public static bool IsBlockDirective(SyntaxTrivia trivia) => trivia.Kind() is
        SyntaxKind.IfDirectiveTrivia or SyntaxKind.ElifDirectiveTrivia or SyntaxKind.ElseDirectiveTrivia
        or SyntaxKind.EndIfDirectiveTrivia or SyntaxKind.RegionDirectiveTrivia or SyntaxKind.EndRegionDirectiveTrivia;

    /// <summary>
    /// <c>#define</c> and <c>#undef</c> govern a whole file, from above its first token. A new file
    /// that carries a conditional gets the source's definitions, ahead of its first directive.
    /// </summary>
    public static CompilationUnitSyntax CarrySymbolDefinitions(
        CompilationUnitSyntax source, CompilationUnitSyntax output)
    {
        if (!output.DescendantTrivia(descendIntoTrivia: true).Any(t => t.IsKind(SyntaxKind.IfDirectiveTrivia)))
            return output;
        var definitions = GetSymbolDefinitions(source);
        if (definitions.Length == 0)
            return output;
        // A copied node may already hold some of them, possibly out of order or below a token.
        output = output.ReplaceTrivia(
            output.DescendantTrivia(descendIntoTrivia: true).Where(IsSymbolDefinition), (_, _) => default);
        var leading = output.GetLeadingTrivia();
        return output.WithLeadingTrivia(leading.InsertRange(
            MovedDeclarationFileWriter.GetPrelude(leading).Count, SyntaxFactory.ParseLeadingTrivia(definitions)));
    }

    private static bool IsSymbolDefinition(SyntaxTrivia trivia) =>
        trivia.Kind() is SyntaxKind.DefineDirectiveTrivia or SyntaxKind.UndefDirectiveTrivia;

    /// <summary>
    /// The definitions in a file's header, each inside the conditionals that enclose it, so that one
    /// which holds only under some configuration still does. Empty when the file defines nothing.
    /// </summary>
    internal static string GetSymbolDefinitions(CompilationUnitSyntax source)
    {
        var open = new Stack<(string Text, bool Defines)>();
        open.Push((string.Empty, false));
        void Append(string text, bool defines)
        {
            var block = open.Pop();
            open.Push((block.Text + text, block.Defines || defines));
        }
        void Close(string endIf)
        {
            var block = open.Pop();
            if (block.Defines)
                Append(block.Text + endIf, true);
        }

        foreach (var trivia in source.GetLeadingTrivia().Where(t => t.IsDirective))
        {
            var text = trivia.ToFullString();
            if (trivia.IsKind(SyntaxKind.IfDirectiveTrivia))
                open.Push((text, false));
            else if (trivia.IsKind(SyntaxKind.EndIfDirectiveTrivia) && open.Count > 1)
                Close(text);
            else if (trivia.Kind() is SyntaxKind.ElifDirectiveTrivia or SyntaxKind.ElseDirectiveTrivia)
                Append(text, false);
            else if (IsSymbolDefinition(trivia))
                Append(text, true);
        }

        // A conditional that stays open past the header is closed where the header ends.
        while (open.Count > 1)
            Close("#endif" + Environment.NewLine);
        return open.Peek() is (var definitions, true) ? definitions : string.Empty;
    }

    /// <summary>Emits carried trivia ahead of a node's own leading trivia.</summary>
    public static T Prefix<T>(T node, IReadOnlyList<SyntaxTrivia> trivia) where T : SyntaxNode =>
        node.WithLeadingTrivia(node.GetLeadingTrivia().InsertRange(0, trivia));

    /// <summary>
    /// The comments outside a member's tokens, split by who keeps them when the member leaves the file.
    /// Documentation is always the member's. A regular comment is the member's when it trails its last
    /// token or follows the last conditional or region directive ahead of it; an earlier one introduces
    /// what stays. Trivia inside <paramref name="travelling"/> moves with its directives and is in neither set.
    /// </summary>
    public static (HashSet<SyntaxTrivia> Owned, HashSet<SyntaxTrivia> Staying) ClassifyExteriorComments(
        MemberDeclarationSyntax member, IReadOnlyList<TextSpan> travelling)
    {
        bool Travels(SyntaxTrivia trivia) => travelling.Any(span => span.Contains(trivia.FullSpan));
        var owned = member.GetTrailingTrivia().Where(IsRegularComment).ToHashSet();
        var staying = new HashSet<SyntaxTrivia>();
        var pastDirectives = true;
        foreach (var trivia in member.GetLeadingTrivia().Reverse())
        {
            if (Travels(trivia))
                continue;
            if (IsBlockDirective(trivia))
                pastDirectives = false;
            else if (IsDocumentationComment(trivia))
                owned.Add(trivia);
            else if (IsRegularComment(trivia))
                (pastDirectives ? owned : staying).Add(trivia);
        }

        return (owned, staying);
    }

    public static bool IsDocumentationComment(SyntaxTrivia trivia) => trivia.Kind() is
        SyntaxKind.SingleLineDocumentationCommentTrivia or SyntaxKind.MultiLineDocumentationCommentTrivia;

    private static bool IsRegularComment(SyntaxTrivia trivia) =>
        trivia.Kind() is SyntaxKind.SingleLineCommentTrivia or SyntaxKind.MultiLineCommentTrivia;

    /// <summary>
    /// <paramref name="comments"/> of a member together with the indentation and line breaks that exist
    /// only for them, so that removing the result leaves no empty line where a comment stood.
    /// </summary>
    public static IEnumerable<SyntaxTrivia> WithCommentLines(
        MemberDeclarationSyntax member, IReadOnlySet<SyntaxTrivia> comments)
    {
        var leading = member.GetLeadingTrivia();
        for (var index = 0; index < leading.Count; index++)
        {
            var comment = leading[index];
            if (!comments.Contains(comment))
                continue;
            yield return comment;

            var next = index + 1;
            while (next < leading.Count && leading[next].IsKind(SyntaxKind.WhitespaceTrivia))
                next++;
            // A /// block ends its own line; any other comment may share its line with what follows.
            var endsLine = comment.ToFullString().EndsWith('\n');
            var breaksAfter = !endsLine && next < leading.Count && leading[next].IsKind(SyntaxKind.EndOfLineTrivia);
            if ((endsLine || breaksAfter) && index > 0 && leading[index - 1].IsKind(SyntaxKind.WhitespaceTrivia))
                yield return leading[index - 1];
            if (endsLine)
                continue;
            for (var rest = index + 1; rest < next; rest++)
                yield return leading[rest];
            if (breaksAfter)
                yield return leading[next];
        }

        // The line break after a trailing comment ends the member's own line and stays.
        var trailing = member.GetTrailingTrivia();
        for (var index = 0; index < trailing.Count; index++)
        {
            if (!comments.Contains(trailing[index]))
                continue;
            if (index > 0 && trailing[index - 1].IsKind(SyntaxKind.WhitespaceTrivia))
                yield return trailing[index - 1];
            yield return trailing[index];
        }
    }

    /// <summary>A disabled branch that holds imports (and comments) and no declaration or attribute.</summary>
    public static bool IsDisabledImportText(SyntaxTrivia trivia) =>
        trivia.IsKind(SyntaxKind.DisabledTextTrivia) && IsImportsOrComments(trivia) &&
        SyntaxFactory.ParseCompilationUnit(trivia.ToFullString()) is var branch &&
        (branch.Usings.Count > 0 || branch.Externs.Count > 0);

    private static bool IsImportsOrComments(SyntaxTrivia trivia)
    {
        var branch = SyntaxFactory.ParseCompilationUnit(trivia.ToFullString());
        return !branch.ContainsDiagnostics && branch.Members.Count == 0 && branch.AttributeLists.Count == 0;
    }

    /// <summary>
    /// Strips leading whitespace and end-of-line trivia from the file's first token.
    /// Use after a removal that may have left a blank line at the head of the file.
    /// </summary>
    public static CompilationUnitSyntax NormalizeLeadingTrivia(CompilationUnitSyntax root)
    {
        var firstToken = root.GetFirstToken();
        if (!firstToken.LeadingTrivia.Any()) return root;

        var cleaned = SyntaxFactory.TriviaList(
            firstToken.LeadingTrivia.SkipWhile(t =>
                t.IsKind(SyntaxKind.EndOfLineTrivia) || t.IsKind(SyntaxKind.WhitespaceTrivia)));

        return root.ReplaceToken(firstToken, firstToken.WithLeadingTrivia(cleaned));
    }

    /// <summary>
    /// Ensures exactly one blank line between the last using directive and the first
    /// member declaration. Preserves XML doc comments and regular comments attached to
    /// the first member by skipping ONLY whitespace and end-of-line trivia at the head.
    /// </summary>
    public static CompilationUnitSyntax NormalizeUsingToMemberSeparator(CompilationUnitSyntax root)
    {
        if (root.Usings.Count == 0 || root.Members.Count == 0) return root;

        var firstMember = root.Members.First();
        var firstToken = firstMember.GetFirstToken();
        var leading = firstToken.LeadingTrivia;

        // Skip ONLY whitespace/EOL trivia at the head; keep doc comments, regular comments,
        // and pragma/region directives.
        var preserved = leading.SkipWhile(t =>
            t.IsKind(SyntaxKind.WhitespaceTrivia) || t.IsKind(SyntaxKind.EndOfLineTrivia)).ToList();

        // Two newlines = one blank line between the last using and the first member.
        var rebuilt = SyntaxFactory.TriviaList(
            SyntaxFactory.CarriageReturnLineFeed,
            SyntaxFactory.CarriageReturnLineFeed)
            .AddRange(preserved);

        return root.ReplaceToken(firstToken, firstToken.WithLeadingTrivia(rebuilt));
    }

    /// <summary>
    /// Collapses runs of 2+ consecutive end-of-line trivia in each using directive's
    /// trailing trivia down to a single end-of-line. No-op when there are no usings.
    /// Use after <see cref="SyntaxNode.RemoveNodes{TNode}"/> with
    /// <see cref="SyntaxRemoveOptions.KeepExteriorTrivia"/> to flatten the blank lines
    /// left behind.
    /// </summary>
    public static CompilationUnitSyntax CollapseBlankLinesInUsingBlock(CompilationUnitSyntax root)
    {
        if (root.Usings.Count == 0) return root;

        var newUsings = root.Usings.Select(u =>
        {
            var trailing = u.GetTrailingTrivia();
            var collapsed = CollapseConsecutiveEol(trailing);
            return u.WithTrailingTrivia(collapsed);
        }).ToList();

        return root.WithUsings(SyntaxFactory.List(newUsings));
    }

    private static SyntaxTriviaList CollapseConsecutiveEol(SyntaxTriviaList input)
    {
        var result = new List<SyntaxTrivia>(input.Count);
        var consecutiveEol = 0;
        foreach (var trivia in input)
        {
            if (trivia.IsKind(SyntaxKind.EndOfLineTrivia))
            {
                consecutiveEol++;
                if (consecutiveEol <= 1) result.Add(trivia);
            }
            else
            {
                consecutiveEol = 0;
                result.Add(trivia);
            }
        }
        return SyntaxFactory.TriviaList(result);
    }

    /// <summary>
    /// Removes "orphan-indent" whitespace trivia: <see cref="SyntaxKind.WhitespaceTrivia"/>
    /// items sandwiched between two <see cref="SyntaxKind.EndOfLineTrivia"/> items, which
    /// render as a line containing only whitespace. After
    /// <see cref="SyntaxNode.RemoveNodes{TNode}"/> with
    /// <see cref="SyntaxRemoveOptions.KeepExteriorTrivia"/>, the indentation that preceded
    /// a removed member is preserved as such an orphan, leaving visible trailing-whitespace
    /// lines in the output. This rewriter walks every token in the subtree and rebuilds
    /// each token's leading and trailing trivia without those orphans. It NEVER touches
    /// whitespace that immediately precedes a token (real indentation), so intentional
    /// indentation inside preserved members is left alone.
    /// </summary>
    public static TNode RemoveOrphanIndentTrivia<TNode>(TNode node) where TNode : SyntaxNode
    {
        return (TNode)new OrphanIndentRewriter().Visit(node);
    }

    private sealed class OrphanIndentRewriter : CSharpSyntaxRewriter
    {
        public override SyntaxToken VisitToken(SyntaxToken token)
        {
            var newLeading = TryStripOrphanIndent(token.LeadingTrivia);
            var newTrailing = TryStripOrphanIndent(token.TrailingTrivia);
            if (newLeading is { } leading)
            {
                token = token.WithLeadingTrivia(leading);
            }
            if (newTrailing is { } trailing)
            {
                token = token.WithTrailingTrivia(trailing);
            }
            return base.VisitToken(token);
        }
    }

    /// <summary>
    /// Returns a trivia list with all whitespace-only lines collapsed to bare end-of-line trivia,
    /// or <c>null</c> when no orphans are present (allowing the caller to skip a token rewrite).
    /// A whitespace-only line is a <see cref="SyntaxKind.WhitespaceTrivia"/> that is followed by
    /// an <see cref="SyntaxKind.EndOfLineTrivia"/> (i.e. it is not the indentation that precedes
    /// a real token). <see cref="SyntaxTriviaList"/> is a value type, so a <c>null</c> sentinel
    /// is used instead of reference equality (CA2013).
    /// </summary>
    private static SyntaxTriviaList? TryStripOrphanIndent(SyntaxTriviaList input)
    {
        var rebuilt = (List<SyntaxTrivia>?)null;
        for (var i = 0; i < input.Count; i++)
        {
            var trivia = input[i];
            var isOrphanIndent = trivia.IsKind(SyntaxKind.WhitespaceTrivia)
                && i + 1 < input.Count
                && input[i + 1].IsKind(SyntaxKind.EndOfLineTrivia);
            if (isOrphanIndent)
            {
                rebuilt ??= new List<SyntaxTrivia>(input.Take(i));
                // Skip the orphan whitespace; the following EOL is preserved by the next iteration.
                continue;
            }
            rebuilt?.Add(trivia);
        }
        return rebuilt is null ? null : SyntaxFactory.TriviaList(rebuilt);
    }

    /// <summary>
    /// Removes unused <see cref="UsingDirectiveSyntax"/> nodes while preserving any preprocessor
    /// directives (including disabled <c>#if ... #endif</c> blocks) attached to their trivia, then
    /// normalizes leading trivia and blank lines in the using block.
    /// </summary>
    public static SyntaxNode RemoveUnusedUsings(SyntaxNode root, IReadOnlyCollection<UsingDirectiveSyntax> unusedUsings)
    {
        if (unusedUsings.Count == 0)
        {
            return root;
        }

        var withDirectives = new List<UsingDirectiveSyntax>();
        var withoutDirectives = new List<UsingDirectiveSyntax>();
        foreach (var usingDirective in unusedUsings)
        {
            if (HasDirectiveTrivia(usingDirective))
            {
                withDirectives.Add(usingDirective);
            }
            else
            {
                withoutDirectives.Add(usingDirective);
            }
        }

        if (withDirectives.Count == 0)
        {
            root = root.RemoveNodes(withoutDirectives, SyntaxRemoveOptions.KeepNoTrivia) ?? root;
        }
        else if (withoutDirectives.Count == 0)
        {
            root = root.RemoveNodes(withDirectives, SyntaxRemoveOptions.KeepExteriorTrivia) ?? root;
        }
        else
        {
            // Remove plain unused usings first so Pass 2 transfers directive trivia only onto
            // a surviving token, never onto a node that Pass 1 would strip with KeepNoTrivia.
            root = root.TrackNodes(unusedUsings);

            var trackedWithoutDirectives = withoutDirectives
                .Select(n => root.GetCurrentNode(n))
                .OfType<UsingDirectiveSyntax>()
                .ToList();
            if (trackedWithoutDirectives.Count > 0)
            {
                root = root.RemoveNodes(trackedWithoutDirectives, SyntaxRemoveOptions.KeepNoTrivia) ?? root;
            }

            var trackedWithDirectives = withDirectives
                .Select(n => root.GetCurrentNode(n))
                .OfType<UsingDirectiveSyntax>()
                .ToList();
            if (trackedWithDirectives.Count > 0)
            {
                root = root.RemoveNodes(trackedWithDirectives, SyntaxRemoveOptions.KeepExteriorTrivia) ?? root;
            }
        }

        if (root is CompilationUnitSyntax cu)
        {
            cu = NormalizeLeadingTrivia(cu);
            cu = CollapseBlankLinesInUsingBlock(cu);
            root = cu;
        }

        return root;
    }

    private static bool HasDirectiveTrivia(UsingDirectiveSyntax usingDirective) =>
        usingDirective.GetLeadingTrivia().Any(t => t.IsDirective)
        || usingDirective.GetTrailingTrivia().Any(t => t.IsDirective);
}
