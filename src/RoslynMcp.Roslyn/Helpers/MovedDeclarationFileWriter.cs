using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using RoslynMcp.Core.Services;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>Preserves physical file roles when an existing declaration moves into a new document.</summary>
internal static class MovedDeclarationFileWriter
{
    internal static void EnsureTopLevelDeclaration(MemberDeclarationSyntax declaration)
    {
        if (!NamespaceMemberClassifier.IsDirectNamespaceMember(declaration))
        {
            throw new PublicInvalidOperationException(
                "Moving a nested type would change its containing type. Select a top-level type.");
        }
    }

    internal static BaseNamespaceDeclarationSyntax? FrameNamespace(
        BaseNamespaceDeclarationSyntax? destinationNamespace, SyntaxTriviaList bodySeparator) =>
        destinationNamespace switch
        {
            FileScopedNamespaceDeclarationSyntax fileScoped => fileScoped
                .WithNamespaceKeyword(SyntaxFactory.Token(SyntaxKind.NamespaceKeyword).WithTrailingTrivia(SyntaxFactory.Space))
                .WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken).WithTrailingTrivia(bodySeparator)),
            NamespaceDeclarationSyntax block => block
                .WithNamespaceKeyword(SyntaxFactory.Token(SyntaxKind.NamespaceKeyword).WithTrailingTrivia(SyntaxFactory.Space))
                .WithOpenBraceToken(SyntaxFactory.Token(SyntaxKind.OpenBraceToken).WithTrailingTrivia(bodySeparator)),
            _ => destinationNamespace
        };

    internal static (CompilationUnitSyntax Root, TextSpan TypeIdentifier) CreateCompilationUnit(
        CompilationUnitSyntax sourceRoot,
        MemberDeclarationSyntax member,
        SyntaxList<UsingDirectiveSyntax> copiedUsings,
        BaseNamespaceDeclarationSyntax? destinationNamespace,
        SemanticModel semanticModel,
        IReadOnlySet<string> globalizedExternAliases,
        CancellationToken ct)
    {
        var prelude = GetFilePrelude(sourceRoot);
        var (movedMember, externs, localUsings) = PrepareMovedMember(
            sourceRoot, member, copiedUsings, prelude, endOfFileTravelsWithMember: true, semanticModel,
            globalizedExternAliases, ct);
        var usings = SyntaxFactory.List(copiedUsings.Select(u =>
            GlobalizeImport(StripPrelude(sourceRoot, u, prelude), globalizedExternAliases)));
        var afterImports = GetFileImportsTail(sourceRoot, copiedUsings);
        var stranded = GetStrandedDirectives(sourceRoot.Externs, Names(externs), member);
        if (usings.Count > 0)
            usings = usings.Replace(usings[0], TriviaNormalizationHelper.Prefix(usings[0], stranded));
        else
            afterImports = [.. stranded, .. afterImports];

        MemberDeclarationSyntax outputMember;
        if (destinationNamespace is null)
        {
            // Namespace aliases shadow file aliases. Moving them to the compilation unit must
            // retain the effective alias rather than emit two aliases with the same name.
            var localAliases = localUsings.Where(u => u.Alias is not null)
                .Select(u => u.Alias!.Name.Identifier.ValueText).ToHashSet(StringComparer.Ordinal);
            // The file's trailing directives stay between its own imports and the flattened local ones.
            if (localUsings.Count > 0)
                localUsings = localUsings.Replace(localUsings[0], TriviaNormalizationHelper.Prefix(localUsings[0], afterImports));
            else
                movedMember = TriviaNormalizationHelper.Prefix(movedMember, afterImports);
            usings = SyntaxFactory.List(usings.Where(u => u.Alias is null ||
                !localAliases.Contains(u.Alias.Name.Identifier.ValueText)).Concat(localUsings));
            outputMember = movedMember;
        }
        else
        {
            outputMember = TriviaNormalizationHelper.Prefix<MemberDeclarationSyntax>(destinationNamespace.WithUsings(localUsings)
                .WithMembers(SyntaxFactory.SingletonList<MemberDeclarationSyntax>(movedMember)), afterImports);
        }

        var root = SyntaxFactory.CompilationUnit().WithExterns(externs).WithUsings(usings)
            .WithMembers(SyntaxFactory.SingletonList(outputMember))
            .WithEndOfFileToken(sourceRoot.EndOfFileToken);
        // Set the prefix after the first real token exists; a prefix set on an empty factory
        // unit belongs to its EOF token and can disappear when members are subsequently added.
        root = TriviaNormalizationHelper.CarrySymbolDefinitions(
            sourceRoot, root.WithLeadingTrivia(prelude.AddRange(root.GetLeadingTrivia())));
        if (root.Members.Single() is NamespaceDeclarationSyntax block &&
            !block.Members.Last().ToFullString().EndsWith('\n'))
        {
            // A final line comment must end before the new namespace's closing brace.
            root = root.ReplaceNode(block, block.WithCloseBraceToken(block.CloseBraceToken
                .WithLeadingTrivia(SyntaxFactory.CarriageReturnLineFeed)));
        }
        var output = root.Members.Single();
        var type = output is BaseNamespaceDeclarationSyntax ns ? ns.Members.Single() : output;
        return (root, NamespaceMemberClassifier.GetTypeLikeIdentifier(type).Span);
    }

    /// <summary>
    /// Builds the moved declaration and the namespace-scoped imports that must govern it at its
    /// destination: the declaration with every conditional / policy directive boundary it needs
    /// to stay balanced and conditional exactly as before, plus the enclosing namespace scopes'
    /// imports with their bindings made explicit. Shared by the new-file projection (where the end-of-file
    /// trivia is copied into the new file, so <paramref name="endOfFileTravelsWithMember"/> is true)
    /// and the same-file projection (where it stays in the retained file, so a directive pair that
    /// closes there must be duplicated around the moved copy).
    /// </summary>
    internal static (MemberDeclarationSyntax Member, SyntaxList<ExternAliasDirectiveSyntax> Externs,
        SyntaxList<UsingDirectiveSyntax> NamespaceUsings) PrepareMovedMember(
        CompilationUnitSyntax sourceRoot,
        MemberDeclarationSyntax member,
        SyntaxList<UsingDirectiveSyntax> copiedUsings,
        SyntaxTriviaList prelude,
        bool endOfFileTravelsWithMember,
        SemanticModel semanticModel,
        IReadOnlySet<string> globalizedExternAliases,
        CancellationToken ct)
    {
        var externQualifiers = GetExternQualifiers(member, semanticModel, ct).ToArray();
        var movedMember = Globalize(member, externQualifiers
            .Where(name => globalizedExternAliases.Contains(name.Identifier.ValueText)));
        // Which extern aliases are emitted depends on these imports; what the others leave behind
        // depends on that, so the imports are read again once the aliases are known.
        var (namespaceUsings, afterNamespaceImports, carriedByScopes) =
            GetNamespaceUsings(member, semanticModel, emittedExterns: null, ct);
        // File-level directives are shared by a same-file copy, so only a new file repeats them.
        var afterFileImports = endOfFileTravelsWithMember
            ? GetFileImportsTail(sourceRoot, copiedUsings)
            : [];
        // The member's own leading trivia holds the carried directives when it follows the imports;
        // they are emitted there, ahead of it, so they must not stay on it as well.
        var carried = afterFileImports.Concat(carriedByScopes).Select(t => t.FullSpan).ToHashSet();
        var skipped = member.GetFirstToken() == sourceRoot.GetFirstToken() ? prelude.Count : 0;
        var written = member.GetLeadingTrivia();
        movedMember = movedMember.WithLeadingTrivia(movedMember.GetLeadingTrivia()
            .Where((_, index) => index >= skipped && !carried.Contains(written[index].FullSpan)));
        var localUsings = SyntaxFactory.List(namespaceUsings
            .Select(u => GlobalizeImport(u, globalizedExternAliases)));

        // Imports are projected, so their aliases are read from the text that is actually emitted.
        var importAliases = copiedUsings.Select(u => GlobalizeImport(u, globalizedExternAliases)).Concat(localUsings)
            .SelectMany(GetImportQualifiers).Select(name => name.Identifier.ValueText);
        var externs = UsingDirectiveSynthesizer.SelectVisibleExternAliases(sourceRoot, member,
                externQualifiers.Select(name => name.Identifier.ValueText).Concat(importAliases)
                    .Where(name => !globalizedExternAliases.Contains(name)))
            // A same-file copy still shares the file-level directives; only scoped ones are repeated.
            .Where(directive => endOfFileTravelsWithMember || directive.Parent is BaseNamespaceDeclarationSyntax)
            .OrderBy(directive => directive.SpanStart).ToArray();

        var externNames = Names(externs);
        (namespaceUsings, afterNamespaceImports, carriedByScopes) =
            GetNamespaceUsings(member, semanticModel, externNames, ct);
        localUsings = SyntaxFactory.List(namespaceUsings.Select(u => GlobalizeImport(u, globalizedExternAliases)));
        var emittedScopes = member.Ancestors().OfType<BaseNamespaceDeclarationSyntax>()
            .Select(scope => scope.Externs);
        if (endOfFileTravelsWithMember)
            emittedScopes = emittedScopes.Append(sourceRoot.Externs);
        var relocated = emittedScopes.SelectMany(declared => declared)
            .Where(directive => !externNames.Contains(directive.Identifier.ValueText))
            .SelectMany(directive => directive.GetLeadingTrivia())
            .Where(trivia => IsStrandable(trivia, member));

        var retained = copiedUsings.Select(u => u.FullSpan)
            .Concat(member.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().SelectMany(n => n.Usings).Select(u => u.FullSpan))
            .Concat(externs.Select(e => e.FullSpan))
            .Concat(carried)
            .Concat(relocated.Select(trivia => trivia.FullSpan))
            .Append(member.FullSpan);
        if (endOfFileTravelsWithMember)
            retained = retained.Append(sourceRoot.EndOfFileToken.FullSpan);
        var (before, after) = GetSurroundingDirectives(sourceRoot, member, retained.ToArray(), prelude);
        movedMember = TriviaNormalizationHelper.Prefix(
            movedMember.WithLeadingTrivia(before.AddRange(movedMember.GetLeadingTrivia())), afterNamespaceImports);
        movedMember = movedMember.WithTrailingTrivia(movedMember.GetTrailingTrivia().AddRange(after));
        var emittedExterns = SyntaxFactory.List(externs.Select(directive =>
            TriviaNormalizationHelper.Prefix(
                directive.Parent is BaseNamespaceDeclarationSyntax
                    ? directive.WithLeadingTrivia(directive.GetLeadingTrivia().SkipWhile(trivia =>
                        trivia.IsKind(SyntaxKind.WhitespaceTrivia) || trivia.IsKind(SyntaxKind.EndOfLineTrivia)))
                    : StripPrelude(sourceRoot, directive, prelude),
                GetStrandedDirectives(directive.Parent is BaseNamespaceDeclarationSyntax owner
                    ? owner.Externs
                    : sourceRoot.Externs, externNames, member, directive))));
        return (movedMember, emittedExterns, localUsings);
    }

    /// <summary>
    /// Whether <paramref name="root"/> parses a type declaration whose identifier is at <paramref name="identifier"/>:
    /// false when that text is compiled out or an older language version reads it as something else.
    /// </summary>
    internal static bool DeclaresTypeAt(SyntaxNode root, TextSpan identifier)
    {
        if (!root.FullSpan.Contains(identifier))
            return false;
        var token = root.FindToken(identifier.Start);
        return token.Span == identifier && token.Parent is { } parent &&
            NamespaceMemberClassifier.GetTypeLikeIdentifier(parent) == token;
    }

    /// <summary>
    /// The extern aliases that the previewed declaration cannot resolve, in its receiving project,
    /// to the symbols it was written against: a directive with no matching reference, or an
    /// extern-qualified name or import that binds differently there. When the receiver reads no type
    /// declaration at <paramref name="movedIdentifier"/>, only the directives are reported and the
    /// compile gate names the errors.
    /// </summary>
    internal static async Task<IReadOnlySet<string>> FindUnresolvedExternAliasesAsync(
        CompilationUnitSyntax sourceRoot, MemberDeclarationSyntax member, SemanticModel sourceModel,
        Document moved, TextSpan movedIdentifier, CancellationToken ct)
    {
        var unresolved = new HashSet<string>(StringComparer.Ordinal);
        var model = await moved.GetSemanticModelAsync(ct).ConfigureAwait(false)
            ?? throw InvalidOperationErrors.Internal("The moved document has no semantic model.");
        var root = (CompilationUnitSyntax)await model.SyntaxTree.GetRootAsync(ct).ConfigureAwait(false);
        var referenceAliases = model.Compilation.References.SelectMany(reference => reference.Properties.Aliases)
            .ToHashSet(StringComparer.Ordinal);
        unresolved.UnionWith(root.Externs.Select(directive => directive.Identifier.ValueText)
            .Where(name => !referenceAliases.Contains(name)));

        static string? Key(ISymbol? symbol) => symbol switch
        {
            null => null,
            // A namespace seen through an alias belongs to one assembly; through global:: it is merged.
            INamespaceSymbol => symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat),
            _ => symbol.ContainingAssembly?.Name + "|" + symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)
        };

        if (!DeclaresTypeAt(root, movedIdentifier))
            return unresolved;

        // An older parser leaves stray `record` members beside `class` or `struct`, so only types and namespaces count.
        // A second one means the receiver switched on a disabled neighbour, which must not pass.
        var members = root.Members is [BaseNamespaceDeclarationSyntax scope] ? scope.Members : root.Members;
        var movedMember = members.Single(candidate =>
            NamespaceMemberClassifier.IsTypeLike(candidate) || candidate is BaseNamespaceDeclarationSyntax);
        var sourceNames = member.DescendantNodes().OfType<SimpleNameSyntax>().ToList();
        var movedNames = movedMember.DescendantNodes().OfType<SimpleNameSyntax>().ToArray();
        foreach (var qualifier in GetExternQualifiers(member, sourceModel, ct))
        {
            // Every step of the qualified chain must still bind to the same symbol.
            for (SyntaxNode node = qualifier; GetQualifiedName(node) is { } name; node = node.Parent!)
            {
                var index = sourceNames.IndexOf(name);
                if (index >= 0 && Key(sourceModel.GetSymbolInfo(name, ct).Symbol) !=
                    Key(model.GetSymbolInfo(movedNames[index], ct).Symbol))
                    unresolved.Add(qualifier.Identifier.ValueText);
            }
        }

        var movedImports = root.DescendantNodes().OfType<UsingDirectiveSyntax>()
            .Select(import => Key(model.GetSymbolInfo(import.NamespaceOrType, ct).Symbol))
            .ToHashSet(StringComparer.Ordinal);
        var sourceImports = sourceRoot.Usings.Concat(member.Ancestors().OfType<BaseNamespaceDeclarationSyntax>()
            .Reverse().SelectMany(n => n.Usings));
        // A nearer alias declaration replaces an outer one of the same name in the projection.
        foreach (var import in sourceImports.GroupBy(u => u.Alias?.Name.Identifier.ValueText ?? u.ToString()).Select(g => g.Last()))
        {
            var aliases = import.NamespaceOrType.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
                .Where(name => IsExternQualifier(name, sourceModel, ct)).ToArray();
            if (aliases.Length > 0 && !movedImports.Contains(Key(sourceModel.GetSymbolInfo(import.NamespaceOrType, ct).Symbol)))
                unresolved.UnionWith(aliases.Select(name => name.Identifier.ValueText));
        }

        return unresolved;
    }

    private static SimpleNameSyntax? GetQualifiedName(SyntaxNode qualifier) => qualifier.Parent switch
    {
        AliasQualifiedNameSyntax alias when alias.Alias == qualifier => alias.Name,
        QualifiedNameSyntax qualified when qualified.Left == qualifier => qualified.Right,
        MemberAccessExpressionSyntax access when access.Expression == qualifier => access.Name,
        _ => null
    };

    private static bool IsExternQualifier(IdentifierNameSyntax name, SemanticModel model, CancellationToken ct) =>
        GetQualifiedName(name) is not null && model.GetAliasInfo(name, ct) is { } alias &&
        alias.DeclaringSyntaxReferences.Any(reference => reference.GetSyntax(ct) is ExternAliasDirectiveSyntax);

    private static IEnumerable<IdentifierNameSyntax> GetExternQualifiers(
        MemberDeclarationSyntax member, SemanticModel model, CancellationToken ct) =>
        member.DescendantNodes(descendIntoTrivia: true).OfType<IdentifierNameSyntax>()
            .Where(name => IsExternQualifier(name, model, ct));

    /// <summary>The names an import is rooted at. Projected imports have no semantic model.</summary>
    private static IEnumerable<IdentifierNameSyntax> GetImportQualifiers(UsingDirectiveSyntax import) =>
        import.NamespaceOrType.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
            .Where(name => GetQualifiedName(name) is not null);

    private static UsingDirectiveSyntax GlobalizeImport(UsingDirectiveSyntax import, IReadOnlySet<string> aliases) =>
        Globalize(import, GetImportQualifiers(import).Where(name => aliases.Contains(name.Identifier.ValueText)));

    /// <summary>Re-roots each name qualified by one of the given aliases at <c>global::</c>.</summary>
    private static T Globalize<T>(T node, IEnumerable<IdentifierNameSyntax> qualifiers) where T : SyntaxNode
    {
        static AliasQualifiedNameSyntax Global(SimpleNameSyntax name) => SyntaxFactory.AliasQualifiedName(
            SyntaxFactory.IdentifierName(SyntaxFactory.Token(SyntaxKind.GlobalKeyword)), name);

        return node.ReplaceNodes(qualifiers.Select(name => name.Parent!).ToArray(), (_, parent) => (parent switch
        {
            AliasQualifiedNameSyntax alias => Global(alias.Name),
            QualifiedNameSyntax qualified => Global(qualified.Right),
            MemberAccessExpressionSyntax access => Global(access.Name),
            _ => parent
        }).WithTriviaFrom(parent));
    }

    internal static CompilationUnitSyntax RemoveDeclaration(CompilationUnitSyntax sourceRoot, MemberDeclarationSyntax member)
    {
        var ownsPrelude = member.GetFirstToken() == sourceRoot.GetFirstToken();
        var prelude = GetFilePrelude(sourceRoot);
        var removalRoot = sourceRoot;
        var removalMember = member;
        // Policy directives inside a removed declaration still govern following declarations.
        var options = SyntaxRemoveOptions.KeepDirectives;
        var keepsDisabledImports = member.GetLeadingTrivia().Any(TriviaNormalizationHelper.IsDisabledImportText);
        var skipped = ownsPrelude ? prelude.Count : 0;
        // Removal discards disabled text, so the retained file's guarded imports must be kept as
        // leading trivia, together with the other directives of the removed declaration.
        var leading = SyntaxFactory.TriviaList(member.GetLeadingTrivia().Where((trivia, index) => index >= skipped &&
            (!keepsDisabledImports || trivia.IsDirective || TriviaNormalizationHelper.IsDisabledImportText(trivia))));
        if (keepsDisabledImports)
            options |= SyntaxRemoveOptions.KeepLeadingTrivia;
        // Remove the physical prelude before retaining directives, then reattach it once
        // to the remaining file. Documentation continues to belong to the removed node.
        if (keepsDisabledImports || (ownsPrelude && prelude.Count > 0))
        {
            var annotation = new SyntaxAnnotation();
            removalRoot = sourceRoot.ReplaceNode(member, member
                .WithLeadingTrivia(leading)
                .WithAdditionalAnnotations(annotation));
            removalMember = (MemberDeclarationSyntax)removalRoot.GetAnnotatedNodes(annotation).Single();
        }
        var remaining = removalRoot.RemoveNode(removalMember, options)
            ?? throw InvalidOperationErrors.Internal("Failed to remove the moved declaration from its source document.");
        remaining = StripEmptyConditionalDirectivePairs(remaining);
        return ownsPrelude ? remaining.WithLeadingTrivia(prelude.AddRange(remaining.GetLeadingTrivia())) : remaining;
    }

    /// <summary>
    /// <c>SyntaxRemoveOptions.KeepDirectives</c> can leave an <c>#if</c>/<c>#endif</c> pair around
    /// nothing when the conditional only wrapped the removed declaration. A pair is dropped only when
    /// whitespace is all it encloses: anything else (imports, statements, disabled text, comments,
    /// other directives) would change meaning or be lost without its guard.
    /// </summary>
    private static CompilationUnitSyntax StripEmptyConditionalDirectivePairs(CompilationUnitSyntax root)
    {
        var text = root.ToFullString();
        var removals = new HashSet<SyntaxTrivia>();
        foreach (var ifDirective in root.DescendantTrivia(descendIntoTrivia: true)
                     .Select(trivia => trivia.GetStructure())
                     .OfType<IfDirectiveTriviaSyntax>())
        {
            var related = ifDirective.GetRelatedDirectives();
            // Only collapse simple #if/#endif shells; if/else/elif chains may retain an empty
            // branch while another branch still owns declarations (NamespaceRelocationTests).
            if (related.Count != 2)
            {
                continue;
            }

            var innerStart = related[0].FullSpan.End;
            var innerEnd = related[^1].FullSpan.Start;
            if (!text.AsSpan(innerStart, innerEnd - innerStart).IsWhiteSpace())
            {
                continue;
            }

            foreach (var boundary in related)
            {
                removals.Add(boundary.ParentTrivia);
            }
        }

        // Removing an inner pair can leave the pair around it empty.
        return removals.Count == 0
            ? root
            : StripEmptyConditionalDirectivePairs(root.ReplaceTrivia(removals, static (_, _) => default));
    }

    internal static SyntaxTriviaList GetFilePrelude(CompilationUnitSyntax root) =>
        GetPrelude(root.GetLeadingTrivia());

    /// <summary>The header part of some leading trivia: what precedes its first directive or doc comment.</summary>
    internal static SyntaxTriviaList GetPrelude(SyntaxTriviaList leading) =>
        SyntaxFactory.TriviaList(leading.TakeWhile(t =>
            !t.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) &&
            !t.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia) &&
            t.GetStructure() is not (IfDirectiveTriviaSyntax or ElifDirectiveTriviaSyntax or ElseDirectiveTriviaSyntax or
                EndIfDirectiveTriviaSyntax or RegionDirectiveTriviaSyntax or EndRegionDirectiveTriviaSyntax)));

    private static T StripPrelude<T>(CompilationUnitSyntax sourceRoot, T node, SyntaxTriviaList prelude)
        where T : SyntaxNode =>
        node.GetFirstToken() == sourceRoot.GetFirstToken()
            ? node.WithLeadingTrivia(node.GetLeadingTrivia().Skip(prelude.Count))
            : node;

    private static IReadOnlySet<string> Names(IEnumerable<ExternAliasDirectiveSyntax> externs) =>
        externs.Select(directive => directive.Identifier.ValueText).ToHashSet(StringComparer.Ordinal);

    /// <summary>A directive of a chain that is over before the moved declaration begins.</summary>
    private static bool IsStrandable(SyntaxTrivia trivia, MemberDeclarationSyntax member) =>
        TriviaNormalizationHelper.IsBlockDirective(trivia) &&
        ((DirectiveTriviaSyntax)trivia.GetStructure()!).GetRelatedDirectives() is { Count: > 0 } chain &&
        chain[^1].SpanStart < member.SpanStart;

    /// <summary>
    /// The directives written on the extern aliases that are not emitted, for the run of them just
    /// ahead of <paramref name="next"/> (<c>null</c>: the run that ends the list). Left behind, they
    /// would put the other half of their chain on an emitted import with nothing to open it.
    /// </summary>
    private static IReadOnlyList<SyntaxTrivia> GetStrandedDirectives(
        SyntaxList<ExternAliasDirectiveSyntax> declared, IReadOnlySet<string> emitted,
        MemberDeclarationSyntax member, ExternAliasDirectiveSyntax? next = null)
    {
        var end = next is null ? declared.Count : declared.IndexOf(next);
        var start = end;
        while (start > 0 && !emitted.Contains(declared[start - 1].Identifier.ValueText))
            start--;
        return [.. declared.Skip(start).Take(end - start)
            .SelectMany(directive => directive.GetLeadingTrivia())
            .Where(trivia => IsStrandable(trivia, member))];
    }

    /// <summary>The carried directives that follow the file-level imports of a new document.</summary>
    private static IReadOnlyList<SyntaxTrivia> GetFileImportsTail(
        CompilationUnitSyntax sourceRoot, SyntaxList<UsingDirectiveSyntax> copiedUsings) =>
        TriviaNormalizationHelper.CopyWithCompleteDirectives(
            sourceRoot.Externs.Cast<SyntaxNode>().Concat(copiedUsings),
            TriviaNormalizationHelper.GetTriviaAfterImports(sourceRoot)).Tail;

    /// <summary>
    /// The enclosing namespace scopes' imports, outermost first, each scope's carried directives
    /// ahead of the next scope's imports; <c>Tail</c> holds those no import follows. <c>Carried</c> is
    /// every one of them, still positioned in the source tree.
    /// </summary>
    private static (SyntaxList<UsingDirectiveSyntax> Usings, IReadOnlyList<SyntaxTrivia> Tail,
        IReadOnlyList<SyntaxTrivia> Carried) GetNamespaceUsings(
        MemberDeclarationSyntax member, SemanticModel semanticModel, IReadOnlySet<string>? emittedExterns,
        CancellationToken ct)
    {
        var result = new List<UsingDirectiveSyntax>();
        var pending = new List<SyntaxTrivia>();
        var carried = new List<SyntaxTrivia>();
        foreach (var scope in member.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse())
        {
            if (emittedExterns is not null)
                pending.AddRange(GetStrandedDirectives(scope.Externs, emittedExterns, member));
            foreach (var import in scope.Usings)
            {
                if (import.Alias is { } alias)
                {
                    for (var index = result.Count - 1; index >= 0; index--)
                    {
                        if (result[index].Alias?.Name.Identifier.ValueText != alias.Name.Identifier.ValueText)
                            continue;
                        // Only the alias is replaced: directives written ahead of it still pair with later ones.
                        var leading = result[index].GetLeadingTrivia();
                        result.RemoveAt(index);
                        if (index < result.Count)
                            result[index] = TriviaNormalizationHelper.Prefix(result[index], leading);
                        else
                            pending.InsertRange(0, leading);
                    }
                }

                // Namespace-local imports bind relative to their old namespace. Make that
                // binding explicit before placing them in the destination namespace.
                result.Add(TriviaNormalizationHelper.Prefix(QualifyImport(import, semanticModel, ct, onlyWhenRelative: false), pending));
                pending = [];
            }

            var tail = TriviaNormalizationHelper.CopyWithCompleteDirectives(
                scope.Externs.Cast<SyntaxNode>().Concat(scope.Usings),
                TriviaNormalizationHelper.GetTriviaAfterImports(scope)).Tail;
            carried.AddRange(tail);
            pending.AddRange(tail);
        }
        return (SyntaxFactory.List(result), pending, carried);
    }

    /// <summary>
    /// Makes the namespace-scoped imports of a declaration whose namespace NAME is about to change
    /// keep their meaning: an import written relative to the old namespace (<c>using Sub;</c>
    /// meaning <c>Old.Sub</c>) would otherwise rebind to the new one. Only names written relative to a
    /// namespace or through a using alias are rewritten, so ordinary imports keep their text.
    /// </summary>
    internal static SyntaxList<UsingDirectiveSyntax> PreserveImportBindings(
        SyntaxList<UsingDirectiveSyntax> imports, SemanticModel semanticModel, CancellationToken ct) =>
        SyntaxFactory.List(imports.Select(import => QualifyImport(import, semanticModel, ct, onlyWhenRelative: true)));

    private static UsingDirectiveSyntax QualifyImport(
        UsingDirectiveSyntax import, SemanticModel semanticModel, CancellationToken ct, bool onlyWhenRelative) =>
        import.WithNamespaceOrType(QualifyOperand(import.NamespaceOrType, semanticModel, ct, onlyWhenRelative));

    /// <summary>
    /// Re-roots each name of an import operand that depends on where it is written. The operand is
    /// edited from its written syntax, so <c>global::</c> and extern-alias qualifiers, which mean
    /// the same everywhere in the file, survive; a symbol's display text would lose them.
    /// </summary>
    private static TypeSyntax QualifyOperand(
        TypeSyntax operand, SemanticModel semanticModel, CancellationToken ct, bool onlyWhenRelative)
    {
        var replacements = new Dictionary<SyntaxNode, Func<SyntaxNode, SyntaxNode>>();
        foreach (var name in operand.DescendantNodesAndSelf().OfType<SimpleNameSyntax>())
        {
            // Only the leftmost name of a chain decides how the chain binds.
            if (name.Parent is QualifiedNameSyntax qualified && qualified.Right == name ||
                name.Parent is AliasQualifiedNameSyntax aliasMember && aliasMember.Name == name)
                continue;
            var aliasQualifier = name.Parent is AliasQualifiedNameSyntax aliased && aliased.Alias == name
                ? aliased
                : null;

            if (name is IdentifierNameSyntax identifier &&
                semanticModel.GetAliasInfo(identifier, ct)?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(ct)
                    is { } declaration)
            {
                // A using alias is invisible to its siblings once scopes are flattened: expand it.
                if (declaration.FirstAncestorOrSelf<UsingDirectiveSyntax>() is not { } aliasImport)
                    continue;
                var expansion = QualifyOperand(aliasImport.NamespaceOrType,
                    semanticModel.Compilation.GetSemanticModel(aliasImport.SyntaxTree), ct, onlyWhenRelative: false);
                // A global alias stays visible; its expansion could need an extern alias this file lacks.
                if (aliasImport.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword) &&
                    expansion.DescendantNodesAndSelf().OfType<AliasQualifiedNameSyntax>()
                        .Any(part => !part.Alias.Identifier.IsKind(SyntaxKind.GlobalKeyword)))
                    continue;
                if (aliasQualifier is null)
                    replacements.Add(name, current => expansion.WithTriviaFrom(current));
                else
                    replacements.Add(aliasQualifier, current => SyntaxFactory.QualifiedName(
                        (NameSyntax)expansion.WithoutTrivia(), ((AliasQualifiedNameSyntax)current).Name)
                        .WithTriviaFrom(current));
                continue;
            }

            if (aliasQualifier is not null ||
                semanticModel.GetSymbolInfo(name, ct).Symbol is not INamespaceOrTypeSymbol symbol ||
                symbol is ITypeParameterSymbol ||
                // Contextual keywords bind to types but are not names to qualify.
                symbol is IDynamicTypeSymbol && name.Identifier.ValueText == "dynamic" ||
                symbol is INamedTypeSymbol { IsNativeIntegerType: true } &&
                    name.Identifier.ValueText is "nint" or "nuint")
                continue;

            var container = (ISymbol?)symbol.ContainingType ?? symbol.ContainingNamespace;
            if (container is INamespaceSymbol { IsGlobalNamespace: true })
            {
                if (!onlyWhenRelative)
                    replacements.Add(name, current => SyntaxFactory.AliasQualifiedName(
                        SyntaxFactory.IdentifierName(SyntaxFactory.Token(SyntaxKind.GlobalKeyword)),
                        ((SimpleNameSyntax)current).WithoutTrivia()).WithTriviaFrom(current));
            }
            else if (container is not null)
            {
                var prefix = SyntaxFactory.ParseName(container.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
                replacements.Add(name, current => SyntaxFactory.QualifiedName(
                    prefix, ((SimpleNameSyntax)current).WithoutTrivia()).WithTriviaFrom(current));
            }
        }

        return operand.ReplaceNodes(replacements.Keys, (original, rewritten) =>
            rewritten.CopyAnnotationsTo(replacements[original](rewritten))!);
    }

    internal static (SyntaxTriviaList Before, SyntaxTriviaList After) GetSurroundingDirectives(
        CompilationUnitSyntax root,
        MemberDeclarationSyntax member,
        Microsoft.CodeAnalysis.Text.TextSpan[] retainedSpans,
        SyntaxTriviaList prelude)
    {
        var directives = root.DescendantTrivia(descendIntoTrivia: true)
            .Select(t => t.GetStructure()).OfType<DirectiveTriviaSyntax>().ToArray();
        var missing = new Dictionary<int, DirectiveTriviaSyntax>();
        bool IsRetained(DirectiveTriviaSyntax d) =>
            retainedSpans.Any(span => span.Contains(d.FullSpan)) ||
            prelude.Any(t => t.FullSpan.Contains(d.FullSpan));

        foreach (var directive in directives)
        {
            var related = directive.GetRelatedDirectives();
            if (related.Count > 1 &&
                (related.Any(IsRetained) ||
                 related[0].SpanStart < member.SpanStart && related[^1].Span.End > member.Span.End))
            {
                foreach (var boundary in related.Where(d => !IsRetained(d)))
                    missing[boundary.SpanStart] = boundary;
            }
            else if (directive.SpanStart < member.SpanStart && !IsRetained(directive) &&
                directive is NullableDirectiveTriviaSyntax or PragmaWarningDirectiveTriviaSyntax)
            {
                missing[directive.SpanStart] = directive;
            }
        }

        var before = SyntaxFactory.TriviaList(missing.Values.Where(d => d.SpanStart < member.SpanStart)
            .OrderBy(d => d.SpanStart).Select(d => d.ParentTrivia));
        var after = SyntaxFactory.TriviaList(missing.Values.Where(d => d.SpanStart >= member.Span.End)
            .OrderBy(d => d.SpanStart).Select(d => d.ParentTrivia));
        if (after.Count > 0 && !member.ToFullString().EndsWith('\n'))
            after = after.Insert(0, SyntaxFactory.CarriageReturnLineFeed);
        return (before, after);
    }
}
