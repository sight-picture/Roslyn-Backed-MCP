using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// Single definition of what occupies a C# namespace and of when a source file still has content.
/// "Type-like" means <see cref="BaseTypeDeclarationSyntax"/> (class, struct, interface, record,
/// enum) or <see cref="DelegateDeclarationSyntax"/>. All introduce a named type, while
/// <c>OfType&lt;TypeDeclarationSyntax&gt;()</c> excludes enums and delegates.
/// </summary>
/// <remarks>
/// <c>NamespaceDependencyService</c> counts nested type-like declarations as well; it has
/// different semantics and keeps its own walk.
/// </remarks>
internal static class NamespaceMemberClassifier
{
    /// <summary>True for a class, struct, interface, record, enum or delegate declaration.</summary>
    internal static bool IsTypeLike(SyntaxNode node) =>
        node is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax;

    /// <summary>True for a type-like declaration whose parent is the compilation unit or a namespace.</summary>
    internal static bool IsDirectNamespaceMember(SyntaxNode node) =>
        IsTypeLike(node) && node.Parent is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax;

    /// <summary>The declared identifier of a type-like node, or <see langword="null"/> for any other node.</summary>
    internal static string? GetTypeLikeName(SyntaxNode node) => node switch
    {
        BaseTypeDeclarationSyntax type => type.Identifier.ValueText,
        DelegateDeclarationSyntax @delegate => @delegate.Identifier.ValueText,
        _ => null,
    };

    /// <summary>The identifier token of a type-like node, or <see langword="default"/> for any other node.</summary>
    internal static SyntaxToken GetTypeLikeIdentifier(SyntaxNode node) => node switch
    {
        BaseTypeDeclarationSyntax type => type.Identifier,
        DelegateDeclarationSyntax @delegate => @delegate.Identifier,
        _ => default,
    };

    /// <summary>Finds a namespace by its successive names within the supplied namespace tree.</summary>
    internal static INamespaceSymbol? FindNamespaceSymbol(INamespaceSymbol global, IEnumerable<string> segments)
    {
        var current = global;
        foreach (var segment in segments)
        {
            var child = current.GetNamespaceMembers().FirstOrDefault(member =>
                string.Equals(member.Name, segment, StringComparison.Ordinal));
            if (child is null)
                return null;
            current = child;
        }
        return current;
    }

    /// <summary>
    /// Fully-qualified source spelling of the namespace containing <paramref name="node"/>,
    /// or the empty string for the global namespace. Active tokens preserve identifier escapes
    /// without copying trivia such as conditional directives into the generated namespace.
    /// </summary>
    internal static string GetContainingNamespaceName(SyntaxNode node) =>
        GetContainingNamespaceName(node, static token => token.Text);

    /// <summary>
    /// The namespace header a new file needs to declare the same identity as the namespaces around
    /// <paramref name="node"/> in every build configuration, not only the loaded one.
    /// </summary>
    internal static NamespaceHeader ReadContainingNamespaceHeader(SyntaxNode node)
    {
        var name = GetContainingNamespaceName(node);
        var plain = new NamespaceHeader(name, null, false, false);
        var refused = plain with { Refusal = NamespaceHeader.UnrepeatableMessage };
        var root = node.SyntaxTree.GetRoot();
        var scopes = node.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().ToArray();
        var text = root.ToFullString();
        var interior = false;
        (int Start, int End, bool Complete, bool Braces)? outer = null;

        foreach (var opening in root.DescendantTrivia(descendIntoTrivia: true)
                     .Select(trivia => trivia.GetStructure()).OfType<IfDirectiveTriviaSyntax>())
        {
            var chain = opening.GetRelatedDirectives();
            if (chain.Count < 2 || !chain[^1].IsKind(SyntaxKind.EndIfDirectiveTrivia))
                continue;

            var first = chain[0].SpanStart;
            var last = chain[^1].SpanStart;
            bool Inside(int start, int end) => chain.Any(part => part.SpanStart > start && part.SpanStart < end);
            var touched = scopes.Where(scope => Inside(scope.NamespaceKeyword.FullSpan.Start - 1,
                Delimiter(scope).GetNextToken(includeZeroWidth: true).SpanStart)).ToArray();
            var enclosed = scopes.Where(scope =>
                first < scope.NamespaceKeyword.SpanStart && last > scope.NamespaceKeyword.SpanStart).ToArray();
            var surroundsDeclaration = scopes.Length == 0 && first < node.SpanStart;
            if (touched.Length == 0 && enclosed.Length == 0 && !surroundsDeclaration)
                continue;

            var branches = Enumerable.Range(0, chain.Count - 1).Select(index => ReadBranch(
                text[chain[index].FullSpan.End..chain[index + 1].FullSpan.Start])).ToList();
            if (!chain.Any(part => part.IsKind(SyntaxKind.ElseDirectiveTrivia)))
                branches.Add(ReadBranch(string.Empty));

            // A guard around the whole declaration, with nothing declared in its other branches, decides
            // only whether the type exists. It does not move the type to another namespace.
            var wrapsDeclaration = first < (scopes.FirstOrDefault()?.NamespaceKeyword ?? node.GetFirstToken()).SpanStart &&
                last > node.Span.End;
            if (wrapsDeclaration && branches.Count(branch => branch.DeclaresNamespace) == 1 &&
                branches.Count(branch => branch.DeclaresNamespace || branch.DeclaresType) == 1)
                continue;

            var inHeader = scopes.Any(scope => first > scope.NamespaceKeyword.SpanStart && last < Delimiter(scope).SpanStart);
            var reshapesScope = branches.Any(branch => branch.Dangling.Count > 0);
            var wrapsAlternative = enclosed.Length > 0 && branches.Any(branch => branch.DeclaresNamespace) &&
                chain.Any(part => part.IsKind(SyntaxKind.ElseDirectiveTrivia) || part.IsKind(SyntaxKind.ElifDirectiveTrivia));
            if (!inHeader && !reshapesScope && !wrapsAlternative)
                continue;

            if (inHeader)
            {
                if (branches.Any(branch => branch.Braces || branch.Semicolons || branch.DeclaresNamespace))
                    return refused;
                interior = true;
                continue;
            }

            // Every alternative declaring the same namespaces gives one identity in every build.
            if (branches[0].Dangling.Count > 0 &&
                branches.All(branch => branch.Dangling.SequenceEqual(branches[0].Dangling, StringComparer.Ordinal)))
                continue;

            // Alternative headers: the chain must hold the whole of the only scope's header.
            if (scopes.Length != 1 || outer is not null || enclosed.Length != 1)
                return refused;
            var scope = scopes[0];
            if (last < Delimiter(scope).SpanStart)
            {
                if (branches.Any(branch => !branch.IsHeaderOnly || branch.Braces || branch.Semicolons))
                    return refused;
                outer = (chain[0].FullSpan.Start, Delimiter(scope).SpanStart, false, false);
            }
            else if (branches.All(branch => branch.IsHeaderOnly && branch.Semicolons) ||
                     branches.All(branch => branch.IsHeaderOnly && branch.Braces))
            {
                outer = (chain[0].FullSpan.Start, chain[^1].FullSpan.End, true, branches[0].Braces);
            }
            else if (branches.All(branch => branch.IsHeaderOnly && !branch.Braces && !branch.Semicolons))
            {
                outer = (chain[0].FullSpan.Start, Delimiter(scope).SpanStart, false, false);
            }
            else
            {
                return refused;
            }
        }

        if (outer is { } region)
        {
            if (interior)
                return refused;
            return plain with
            {
                Text = text[region.Start..region.End],
                HasDelimiter = region.Complete,
                OpensBlock = region.Braces
            };
        }

        if (!interior)
            return plain;

        if (scopes.Length > 1 && TriviaNormalizationHelper.DeclaresScopeImports(node))
            return plain with { Refusal = NamespaceHeader.NestedImportsMessage };

        var names = scopes.Select(scope =>
        {
            var part = text[scope.NamespaceKeyword.Span.End..Delimiter(scope).SpanStart].Trim();
            // A directive owns its line and a line comment ends one, so what follows starts on the next.
            var lastLine = part[(part.LastIndexOf('\n') + 1)..].TrimStart();
            return lastLine.StartsWith('#') || lastLine.Contains("//", StringComparison.Ordinal)
                ? part + Environment.NewLine
                : part;
        }).ToArray();
        var joined = string.Join(".", names);
        return plain with
        {
            Text = "namespace" + (joined.StartsWith('#') ? Environment.NewLine : " ") + joined
        };
    }

    private static SyntaxToken Delimiter(BaseNamespaceDeclarationSyntax scope) => scope switch
    {
        NamespaceDeclarationSyntax block => block.OpenBraceToken,
        _ => ((FileScopedNamespaceDeclarationSyntax)scope).SemicolonToken
    };

    /// <summary>
    /// What one branch of a conditional holds. <c>Dangling</c> names the namespaces it declares and
    /// does not close; <c>IsHeaderOnly</c> is true for exactly one namespace header and nothing else.
    /// </summary>
    private static NamespaceBranch ReadBranch(string branch)
    {
        var tokens = SyntaxFactory.ParseTokens(branch).Where(token => !token.IsKind(SyntaxKind.EndOfFileToken)).ToArray();
        var open = new Stack<string?>();
        var dangling = new List<string>();
        var declares = false;
        string? pending = null;
        var headerOnly = tokens.Length > 1 && tokens[0].IsKind(SyntaxKind.NamespaceKeyword);
        for (var index = 0; index < tokens.Length; index++)
        {
            var token = tokens[index];
            if (token.IsKind(SyntaxKind.NamespaceKeyword))
            {
                declares = true;
                var name = string.Empty;
                while (index + 1 < tokens.Length && (tokens[index + 1].IsKind(SyntaxKind.IdentifierToken) ||
                           tokens[index + 1].IsKind(SyntaxKind.DotToken)))
                    name += tokens[++index].ValueText;
                pending = name;
                if (index + 1 < tokens.Length && tokens[index + 1].IsKind(SyntaxKind.SemicolonToken))
                {
                    dangling.Add(name);
                    pending = null;
                    index++;
                }

                headerOnly &= index >= tokens.Length - 1 || index == tokens.Length - 2 &&
                    tokens[^1].IsKind(SyntaxKind.OpenBraceToken);
            }
            else if (token.IsKind(SyntaxKind.OpenBraceToken))
            {
                open.Push(pending);
                pending = null;
            }
            else if (token.IsKind(SyntaxKind.CloseBraceToken) && open.Count > 0)
            {
                open.Pop();
            }
        }

        dangling.AddRange(open.Reverse().OfType<string>());
        if (pending is not null)
            dangling.Add(pending);
        var declaresType = tokens.Any(token => token.Kind() is SyntaxKind.ClassKeyword or SyntaxKind.StructKeyword
            or SyntaxKind.InterfaceKeyword or SyntaxKind.EnumKeyword or SyntaxKind.DelegateKeyword ||
            token.ValueText == "record");
        return new NamespaceBranch(dangling, declares, declaresType, headerOnly,
            tokens.Any(token => token.IsKind(SyntaxKind.OpenBraceToken) || token.IsKind(SyntaxKind.CloseBraceToken)),
            tokens.Any(token => token.IsKind(SyntaxKind.SemicolonToken)));
    }

    private sealed record NamespaceBranch(
        IReadOnlyList<string> Dangling, bool DeclaresNamespace, bool DeclaresType, bool IsHeaderOnly,
        bool Braces, bool Semicolons);

    /// <summary>
    /// True when <paramref name="root"/> still declares a type-like member directly inside the
    /// namespace named <paramref name="namespaceName"/>, in any namespace block of the file.
    /// Compares identifier values so source spelling differences do not hide a sibling type.
    /// </summary>
    internal static bool DeclaresTypeLikeMemberIn(SyntaxNode root, string namespaceName)
    {
        var namespaceValue = NamespaceNameIdentity.Of(namespaceName);
        return root.DescendantNodes().Any(n => IsDirectNamespaceMember(n) &&
            string.Equals(
                string.Join(".", n.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse()
                    .Select(declaration => NamespaceNameIdentity.Of(declaration.Name))),
                namespaceValue, StringComparison.Ordinal));
    }

    private static string GetContainingNamespaceName(SyntaxNode node, Func<SyntaxToken, string> getTokenText) =>
        string.Join(".", node.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse()
            .Select(n => string.Concat(n.Name.DescendantTokens().Select(getTokenText))));

    /// <summary>
    /// True when a source file whose declaration was just removed must still be kept, i.e. it holds
    /// anything beyond namespace shells, file-local <c>using</c> and <c>extern alias</c> directives
    /// and ordinary trivia: any non-namespace member (type, enum, delegate, global statement, ...),
    /// an assembly or module attribute list, a <c>global using</c> directive (it applies to every
    /// file of the project), or text disabled by conditional compilation, which parses as trivia and
    /// is therefore invisible to a member walk.
    /// </summary>
    internal static bool HasRemainingContent(SyntaxNode root)
    {
        if (root is CompilationUnitSyntax unit && (unit.AttributeLists.Count > 0 ||
                unit.Usings.Any(import => import.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword))))
            return true;
        if (root.DescendantNodes().OfType<MemberDeclarationSyntax>().Any(m => m is not BaseNamespaceDeclarationSyntax))
            return true;
        return root.DescendantTrivia().Any(t => t.IsKind(SyntaxKind.DisabledTextTrivia));
    }
}

/// <summary>
/// The namespace around a declaration. <c>Name</c> is its spelling in the loaded configuration.
/// <c>Text</c> is null unless other configurations spell it differently; then it is the source header,
/// directives and disabled branches included. <c>HasDelimiter</c> marks text that already holds its
/// <c>;</c> or <c>{</c> (<c>OpensBlock</c>). <c>Refusal</c> says why no new file can repeat the header.
/// </summary>
internal sealed record NamespaceHeader(
    string Name, string? Text, bool HasDelimiter, bool OpensBlock, string? Refusal = null)
{
    internal const string NestedImportsMessage =
        "Nested namespaces with their own usings under a conditional namespace header cannot be repeated. " +
        "Make the header unconditional or merge the namespaces, then split.";

    internal const string UnrepeatableMessage =
        "The namespace around this type differs between build configurations in a way a new file cannot repeat " +
        "(its nesting or braces depend on a conditional). Make the namespace declarations the same in every " +
        "configuration, then split.";
}
