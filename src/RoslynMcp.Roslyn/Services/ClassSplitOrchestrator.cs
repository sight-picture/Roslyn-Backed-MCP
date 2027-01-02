using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Roslyn.Services;

public sealed class ClassSplitOrchestrator : IClassSplitOrchestrator
{
    private readonly IWorkspaceManager _workspace;
    private readonly ICompositePreviewStore _compositePreviewStore;
    private readonly SanctionedPathValidator _validatePath;

    public ClassSplitOrchestrator(
        IWorkspaceManager workspace,
        ICompositePreviewStore compositePreviewStore,
        SanctionedPathValidator validatePath)
    {
        _workspace = workspace;
        _compositePreviewStore = compositePreviewStore;
        _validatePath = validatePath;
    }

    public async Task<RefactoringPreviewDto> PreviewSplitClassAsync(
        string workspaceId,
        string filePath,
        string typeName,
        IReadOnlyList<string> memberNames,
        string newFileName,
        CancellationToken ct)
    {
        if (memberNames.Count == 0)
        {
            throw new InvalidOperationException("Provide at least one member name to move into the partial class file.");
        }

        var solution = _workspace.GetCurrentSolution(workspaceId);
        var document = SymbolResolver.FindDocument(solution, filePath)
            ?? throw new InvalidOperationException($"Document not found: {filePath}");
        var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false) as CompilationUnitSyntax
            ?? throw new InvalidOperationException("Source document must be a C# compilation unit.");
        var typeDeclaration = TypeDeclarationSelector.SingleType(TypeDeclarationSelector.Matching(
                root.DescendantNodes().OfType<TypeDeclarationSyntax>(), typeName))
            ?? throw new InvalidOperationException($"Type '{typeName}' was not found in '{filePath}'.");
        var description = $"Split class '{typeDeclaration.Identifier.ValueText}' into partial file '{newFileName}'";
        var containingTypes = typeDeclaration.Ancestors().OfType<TypeDeclarationSyntax>().ToArray();
        if (typeDeclaration.AncestorsAndSelf().OfType<TypeDeclarationSyntax>()
            .Any(type => type.Modifiers.Any(SyntaxKind.FileKeyword)))
        {
            return new RefactoringPreviewDto(string.Empty, description, [], null,
                GuidanceMessage: "A file-local type or a type with a file-local ancestor cannot be split: its identity belongs to one physical file.");
        }

        var namespaceHeader = NamespaceMemberClassifier.ReadContainingNamespaceHeader(typeDeclaration);
        if (namespaceHeader.Refusal is { } refusal)
        {
            return new RefactoringPreviewDto(string.Empty, description, [], null, GuidanceMessage: refusal);
        }

        var selectedMembers = typeDeclaration.Members
            .Where(member => GetMemberName(member) is string name && memberNames.Contains(name, StringComparer.Ordinal))
            .ToArray();
        if (selectedMembers.Length != memberNames.Count)
        {
            var foundNames = selectedMembers.Select(GetMemberName).Where(name => name is not null).Cast<string>().ToHashSet(StringComparer.Ordinal);
            var missingNames = memberNames.Where(name => !foundNames.Contains(name)).ToArray();
            throw new InvalidOperationException($"Member(s) not found in '{typeName}': {string.Join(", ", missingNames)}");
        }

        var travelling = new Dictionary<MemberDeclarationSyntax, IReadOnlyList<TextSpan>>();
        foreach (var member in selectedMembers)
        {
            if (FindTravellingChains(member, (CSharpParseOptions)root.SyntaxTree.Options) is not { } chains)
            {
                return new RefactoringPreviewDto(string.Empty, description, [], null,
                    GuidanceMessage: $"A conditional block ahead of '{GetMemberName(member)}' disables code that cannot be " +
                        "attributed to that member alone or to the original type alone. Make the block hold only its " +
                        "attributes and documentation, or only whole members, and preview again.");
            }

            travelling.Add(member, chains);
        }

        // split-class-preview-orphan-indent:
        // SyntaxRemoveOptions.KeepExteriorTrivia preserves the leading whitespace of removed
        // members as orphan trivia, leaving lines that contain only indentation (e.g. four
        // spaces followed by a newline) where the members used to live. Strip those orphans
        // via TriviaNormalizationHelper.RemoveOrphanIndentTrivia, which targets only
        // whitespace sandwiched between two end-of-line trivia tokens. Real indentation that
        // immediately precedes a token (i.e. inside preserved members) is never touched.
        // A chain that travels with its member, and each comment that belongs to it, leaves the original,
        // so both are taken off before the removal keeps the rest of the exterior trivia.
        var comments = selectedMembers.ToDictionary(
            member => member,
            member => TriviaNormalizationHelper.ClassifyExteriorComments(member, travelling[member]));
        var removed = new SyntaxAnnotation();
        var marked = typeDeclaration.ReplaceNodes(selectedMembers, (member, _) =>
            WithoutTrivia(member, travelling[member],
                    TriviaNormalizationHelper.WithCommentLines(member, comments[member].Owned))
                .WithAdditionalAnnotations(removed));
        var partialAfterRemoval = marked.RemoveNodes(marked.GetAnnotatedNodes(removed),
            // A removed member can hold one half of a chain whose other half stays.
            SyntaxRemoveOptions.KeepExteriorTrivia | SyntaxRemoveOptions.KeepUnbalancedDirectives)
            ?? throw new InvalidOperationException("Failed to remove the selected members from the original type.");
        var partialOriginal = EnsurePartial(TriviaNormalizationHelper.RemoveOrphanIndentTrivia(partialAfterRemoval));
        TypeDeclarationSyntax originalChild = typeDeclaration;
        var rewrittenChild = partialOriginal;
        foreach (var containingType in containingTypes)
        {
            rewrittenChild = EnsurePartial(containingType.ReplaceNode(originalChild, rewrittenChild));
            originalChild = containingType;
        }
        var updatedRoot = root.ReplaceNode(originalChild, rewrittenChild);

        // The original type declaration's leading trivia (XML doc comments, license headers,
        // explanatory single-line comments) and attribute lists must NOT be duplicated onto
        // the second partial. They stay with the first partial; the new partial gets only
        // minimal leading trivia (a leading newline so the partial sits below the namespace
        // header) and no attribute lists. Attributes on a partial class are merged by the
        // compiler, so leaving them on the original is sufficient.
        var partialNewType = CreatePartialPart(typeDeclaration,
            SyntaxFactory.List(selectedMembers.Select(
                member => KeepOwnConditionals(
                    root, typeDeclaration, member, travelling[member], comments[member].Staying))));
        foreach (var containingType in containingTypes)
        {
            partialNewType = CreatePartialPart(containingType, SyntaxFactory.SingletonList<MemberDeclarationSyntax>(partialNewType))
                .WithoutLeadingTrivia().WithoutTrailingTrivia();
        }
        // New parts need real separators and braces after primary-constructor/semicolon
        // headers are removed. Normalize only generated text, never the original tree.
        partialNewType = partialNewType.NormalizeWhitespace()
            .WithLeadingTrivia(SyntaxFactory.CarriageReturnLineFeed);
        if (!partialNewType.GetTrailingTrivia().LastOrDefault().IsKind(SyntaxKind.EndOfLineTrivia))
        {
            partialNewType = partialNewType.WithTrailingTrivia(
                partialNewType.GetTrailingTrivia().Add(SyntaxFactory.CarriageReturnLineFeed));
        }
        var receivingOptions = ReceivingNamespaceFactory.RequireCSharpOptions(document.Project.ParseOptions);
        var partialCompilationUnit = CreateCompilationUnit(
            root, typeDeclaration, partialNewType, namespaceHeader, receivingOptions);
        var newFilePath = Path.Combine(Path.GetDirectoryName(filePath)!, newFileName);
        // A write destination outside the roots is refused before the preview store probes the disk.
        await _validatePath(workspaceId, newFilePath, ct).ConfigureAwait(false);
        // dependency-inversion-noisy-diff: preserve trivia in the original tree; only format the new partial's type subtree if needed.
        var newFileContent = partialCompilationUnit.ToFullString();

        var originalContent = await File.ReadAllTextAsync(filePath, ct).ConfigureAwait(false);
        var updatedOriginalContent = updatedRoot.ToFullString();
        CompositeSolutionMutationPlanner.FileEdit[] edits =
        [
            new(new(filePath, updatedOriginalContent, CompositeFileMutationMode.Edit), originalContent),
            new(new(newFilePath, newFileContent, CompositeFileMutationMode.Create), null)
        ];
        // Refuses, before a token exists, a diff that cannot show every write.
        var changes = CompositeSolutionMutationPlanner.RenderReview(edits, ct);

        // apply_composite writes files only, so no project gains a Compile item.
        // An occupied destination is left to the store below, which refuses it for that reason.
        if (NewDocumentCompileCoverage.Refusal(
                _workspace, workspaceId, solution, document.FilePath!, File.Exists(newFilePath) ? [] : [Path.GetFullPath(newFilePath)],
                solutionWriterProjectPath: null, ct) is { } uncovered)
        {
            return uncovered;
        }

        var token = _compositePreviewStore.Store(workspaceId, _workspace.GetCurrentVersion(workspaceId), description,
            edits.Select(edit => edit.Mutation).ToArray());
        return new RefactoringPreviewDto(token, description, changes, null);
    }

    private static string? GetMemberName(MemberDeclarationSyntax member)
    {
        return member switch
        {
            MethodDeclarationSyntax method => method.Identifier.ValueText,
            PropertyDeclarationSyntax property => property.Identifier.ValueText,
            FieldDeclarationSyntax field => field.Declaration.Variables.FirstOrDefault()?.Identifier.ValueText,
            ConstructorDeclarationSyntax constructor => constructor.Identifier.ValueText,
            _ => null
        };
    }

    private static TypeDeclarationSyntax EnsurePartial(TypeDeclarationSyntax declaration)
    {
        if (declaration.Modifiers.Any(modifier => modifier.IsKind(SyntaxKind.PartialKeyword)))
            return declaration;

        var partialToken = SyntaxFactory.Token(SyntaxKind.PartialKeyword).WithTrailingTrivia(SyntaxFactory.ElasticSpace);
        return declaration.WithModifiers(declaration.Modifiers.Add(partialToken));
    }

    private static MemberDeclarationSyntax WithoutTrivia(
        MemberDeclarationSyntax member, IReadOnlyList<TextSpan> spans, IEnumerable<SyntaxTrivia> others) =>
        member.ReplaceTrivia(
            member.DescendantTrivia(descendIntoTrivia: true)
                .Where(item => spans.Any(span => span.Contains(item.FullSpan)))
                .Concat(others)
                .Distinct(),
            static (_, _) => default);

    private enum DisabledOwner { Nobody, Member, Other, Unknown }

    /// <summary>
    /// The chains ahead of a member that hold its attributes or documentation, in disabled text or in an active branch
    /// that is over before the member's first token. They are part of the member in some configuration. Null when a
    /// block also holds other code, or is one the member cannot take with it whole.
    /// </summary>
    private static IReadOnlyList<TextSpan>? FindTravellingChains(MemberDeclarationSyntax member, CSharpParseOptions options)
    {
        var leading = member.GetLeadingTrivia();
        var chains = leading.Where(TriviaNormalizationHelper.IsBlockDirective)
            .Select(item => ((DirectiveTriviaSyntax)item.GetStructure()!).GetRelatedDirectives())
            .Where(chain => chain.All(part => member.FullSpan.Contains(part.FullSpan)))
            .Select(chain => (Span: TextSpan.FromBounds(chain[0].FullSpan.Start, chain[^1].FullSpan.End),
                EndsBeforeMember: chain[^1].SpanStart < member.SpanStart))
            .Distinct().ToArray();
        var outermost = chains.Where(chain => !chains.Any(other => other != chain && other.Span.Contains(chain.Span))).ToArray();

        DisabledOwner OwnerOf(SyntaxTrivia item) =>
            item.IsKind(SyntaxKind.DisabledTextTrivia) ? ClassifyDisabledText(item.ToFullString(), options)
            : item.GetStructure() is DocumentationCommentTriviaSyntax ? DisabledOwner.Member
            : DisabledOwner.Nobody;

        // Disabled text of a chain that reaches past the member cannot travel.
        if (leading.Any(item => item.IsKind(SyntaxKind.DisabledTextTrivia) &&
                !outermost.Any(chain => chain.Span.Contains(item.FullSpan)) &&
                OwnerOf(item) is DisabledOwner.Member or DisabledOwner.Unknown))
        {
            return null;
        }

        var travelling = new List<TextSpan>();
        foreach (var (span, endsBeforeMember) in outermost)
        {
            var owners = leading.Where(item => span.Contains(item.FullSpan)).Select(OwnerOf).ToHashSet();
            var foreign = owners.Contains(DisabledOwner.Other);
            var own = owners.Contains(DisabledOwner.Member) || !endsBeforeMember;
            if (owners.Contains(DisabledOwner.Unknown) || own && foreign)
                return null;
            if (own)
                travelling.Add(span);
        }

        return travelling;
    }

    /// <summary>Whom a disabled block belongs to, read as if it were written among a type's members.</summary>
    private static DisabledOwner ClassifyDisabledText(string text, CSharpParseOptions options)
    {
        var root = CSharpSyntaxTree.ParseText("class Holder {\n" + text + "\n}", options).GetCompilationUnitRoot();
        if (root.Members is not [ClassDeclarationSyntax holder] || holder.CloseBraceToken.IsMissing)
            return DisabledOwner.Unknown;
        // Attribute lists with nothing after them parse as one incomplete member.
        if (holder.Members is [IncompleteMemberSyntax { Type: null, Modifiers.Count: 0, AttributeLists.Count: > 0 } lone] &&
            lone.AttributeLists.All(list => !list.CloseBracketToken.IsMissing))
            return DisabledOwner.Member;
        if (root.ContainsDiagnostics && root.GetDiagnostics().Any(item => item.Severity == DiagnosticSeverity.Error) ||
            holder.Members.Any(member => member is IncompleteMemberSyntax))
            return DisabledOwner.Unknown;
        if (holder.Members.Count > 0)
            return DisabledOwner.Other;
        return text.Contains("///", StringComparison.Ordinal) || text.Contains("/**", StringComparison.Ordinal)
            ? DisabledOwner.Member
            : DisabledOwner.Nobody;
    }

    /// <summary>
    /// A selected member keeps the conditional chains that are its own and gains the ones that enclose it inside
    /// the type. A chain that ended before it travels only when it holds the member's attributes or documentation;
    /// one whose other half stays with the original does not.
    /// Chains around the whole type wrap the new file instead. Comments that stay are left out.
    /// </summary>
    private static MemberDeclarationSyntax KeepOwnConditionals(
        CompilationUnitSyntax root, TypeDeclarationSyntax type, MemberDeclarationSyntax member,
        IReadOnlyList<TextSpan> travelling, IReadOnlySet<SyntaxTrivia> staying)
    {
        var (before, after) = GetConditionalsAround(root, member);
        var typeLevel = GetConditionalsAround(root, type);
        var trivia = member.DescendantTrivia(descendIntoTrivia: true).ToArray();
        var kept = new HashSet<SyntaxTrivia>();
        var keptSpans = new List<TextSpan>();
        foreach (var item in trivia.Where(TriviaNormalizationHelper.IsBlockDirective))
        {
            var chain = ((DirectiveTriviaSyntax)item.GetStructure()!).GetRelatedDirectives();
            if (travelling.Any(span => span.Contains(item.FullSpan)) ||
                chain.All(part => member.FullSpan.Contains(part.FullSpan)) && chain[^1].SpanStart > member.SpanStart)
            {
                kept.Add(item);
                keptSpans.Add(TextSpan.FromBounds(chain[0].FullSpan.Start, chain[^1].FullSpan.End));
            }
        }

        var copy = member.ReplaceTrivia(
            trivia.Where(item =>
                TriviaNormalizationHelper.IsBlockDirective(item) && !kept.Contains(item) ||
                item.IsKind(SyntaxKind.DisabledTextTrivia) && !keptSpans.Any(span => span.Contains(item.FullSpan)))
                .Concat(TriviaNormalizationHelper.WithCommentLines(member, staying))
                .Distinct(),
            static (_, _) => default);
        copy = copy.WithLeadingTrivia(before.Except(typeLevel.Before).Concat(copy.GetLeadingTrivia()));
        return copy.WithTrailingTrivia(copy.GetTrailingTrivia().Concat(after.Except(typeLevel.After)));
    }

    /// <summary>The conditional directives of the chains that open before <paramref name="node"/> and close after it.</summary>
    private static (SyntaxTrivia[] Before, SyntaxTrivia[] After) GetConditionalsAround(
        CompilationUnitSyntax root, MemberDeclarationSyntax node)
    {
        var (before, after) = MovedDeclarationFileWriter.GetSurroundingDirectives(root, node, [], default);
        static SyntaxTrivia[] Conditionals(SyntaxTriviaList list) => list.Where(trivia => trivia.GetStructure() is
            IfDirectiveTriviaSyntax or ElifDirectiveTriviaSyntax or ElseDirectiveTriviaSyntax or
            EndIfDirectiveTriviaSyntax).ToArray();
        return (Conditionals(before), Conditionals(after));
    }

    private static TypeDeclarationSyntax CreatePartialPart(TypeDeclarationSyntax declaration, SyntaxList<MemberDeclarationSyntax> members)
    {
        var typeParameters = declaration.TypeParameterList;
        if (typeParameters is not null)
        {
            typeParameters = typeParameters.WithParameters(SyntaxFactory.SeparatedList(
                typeParameters.Parameters.Select(parameter => parameter.WithAttributeLists(default))));
        }
        return EnsurePartial(declaration
            .WithAttributeLists(default)
            .WithBaseList(null)
            .WithParameterList(null)
            .WithTypeParameterList(typeParameters)
            // Parts may omit constraints, and the source's tokens can hold one half of a directive chain.
            .WithConstraintClauses(default)
            .WithMembers(members)
            .WithOpenBraceToken(CopyBrace(declaration.OpenBraceToken, SyntaxKind.OpenBraceToken))
            .WithCloseBraceToken(CopyBrace(declaration.CloseBraceToken, SyntaxKind.CloseBraceToken))
            .WithSemicolonToken(default)
            .WithLeadingTrivia(SyntaxFactory.CarriageReturnLineFeed));
    }

    /// <summary>The source brace with its comments, without the directive trivia that stays with the original.</summary>
    private static SyntaxToken CopyBrace(SyntaxToken brace, SyntaxKind kind)
    {
        if (!brace.IsKind(kind))
            return SyntaxFactory.Token(kind);
        static IEnumerable<SyntaxTrivia> WithoutConditionals(SyntaxTriviaList list) => list.Where(trivia =>
            !TriviaNormalizationHelper.IsBlockDirective(trivia) && !trivia.IsKind(SyntaxKind.DisabledTextTrivia));
        return brace.WithLeadingTrivia(WithoutConditionals(brace.LeadingTrivia))
            .WithTrailingTrivia(WithoutConditionals(brace.TrailingTrivia));
    }

    private static CompilationUnitSyntax CreateCompilationUnit(CompilationUnitSyntax sourceRoot,
        TypeDeclarationSyntax sourceType, TypeDeclarationSyntax declaration, NamespaceHeader header,
        CSharpParseOptions receivingOptions)
    {
        // The first directive in the source carries the file-level license header in
        // its leading trivia. Copying the source imports verbatim duplicates that header
        // into the new partial. Only that header is dropped; complete directive chains travel.
        var (externs, usings, importsTail) = TriviaNormalizationHelper.CopyFileImports(sourceRoot);
        var compilationUnit = SyntaxFactory.CompilationUnit().WithExterns(externs).WithUsings(usings);
        if (header.Text is null && TriviaNormalizationHelper.DeclaresScopeImports(sourceType))
        {
            var shells = TriviaNormalizationHelper.WrapInSourceNamespaces(sourceType, declaration).NormalizeWhitespace();
            shells = shells.WithTrailingTrivia(
                shells.GetTrailingTrivia().Add(SyntaxFactory.CarriageReturnLineFeed));
            return Guard(compilationUnit.WithMembers(
                SyntaxFactory.SingletonList(TriviaNormalizationHelper.Prefix(shells, importsTail))));
        }

        BaseNamespaceDeclarationSyntax? nsDecl;
        SyntaxTriviaList beforeMembers = default;
        if (header.Text is null)
        {
            nsDecl = ReceivingNamespaceFactory.Create(header.Name, receivingOptions);
            nsDecl = nsDecl?.WithNamespaceKeyword(
                SyntaxFactory.Token(SyntaxKind.NamespaceKeyword).WithTrailingTrivia(SyntaxFactory.Space));
        }
        else
        {
            // The parsed tokens carry the directives, so none of them is rewritten.
            (nsDecl, beforeMembers) = ReceivingNamespaceFactory.CreateConditional(
                header, TriviaNormalizationHelper.GetSymbolDefinitions(sourceRoot), receivingOptions);
        }

        if (nsDecl is null)
        {
            return Guard(compilationUnit.WithMembers(
                SyntaxFactory.SingletonList<MemberDeclarationSyntax>(
                    TriviaNormalizationHelper.Prefix(declaration, importsTail))));
        }

        var (scopedExterns, scopedUsings, scopedTail) =
            TriviaNormalizationHelper.CopyHeaderImports(sourceType, sourceRoot);
        declaration = TriviaNormalizationHelper.Prefix(declaration, scopedTail);
        var newLine = SyntaxFactory.CarriageReturnLineFeed;
        if (scopedExterns.Count > 0)
        {
            scopedExterns = scopedExterns.Replace(scopedExterns[0],
                TriviaNormalizationHelper.Prefix(scopedExterns[0], [.. beforeMembers, newLine]));
        }
        else if (scopedUsings.Count > 0)
        {
            scopedUsings = scopedUsings.Replace(scopedUsings[0],
                TriviaNormalizationHelper.Prefix(scopedUsings[0], [.. beforeMembers, newLine]));
        }
        else
        {
            declaration = TriviaNormalizationHelper.Prefix(declaration, beforeMembers);
        }

        nsDecl = nsDecl.WithExterns(scopedExterns).WithUsings(scopedUsings)
            .WithMembers(SyntaxFactory.SingletonList<MemberDeclarationSyntax>(declaration));
        if (header.Text is null && nsDecl is NamespaceDeclarationSyntax blockNamespace)
        {
            var closingBrace = blockNamespace.CloseBraceToken;
            if (!declaration.GetTrailingTrivia().LastOrDefault().IsKind(SyntaxKind.EndOfLineTrivia))
                closingBrace = closingBrace.WithLeadingTrivia(SyntaxFactory.CarriageReturnLineFeed);
            nsDecl = blockNamespace
                .WithOpenBraceToken(blockNamespace.OpenBraceToken
                    .WithLeadingTrivia(SyntaxFactory.CarriageReturnLineFeed)
                    .WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed))
                .WithCloseBraceToken(closingBrace);
        }
        return Guard(compilationUnit.WithMembers(
            SyntaxFactory.SingletonList<MemberDeclarationSyntax>(
                TriviaNormalizationHelper.Prefix(nsDecl, importsTail))));

        // The conditionals around the source type, inside its namespace or around it, wrap the whole new file.
        CompilationUnitSyntax Guard(CompilationUnitSyntax output)
        {
            var (before, after) = GetConditionalsAround(sourceRoot, sourceType);
            if (before.Length > 0)
            {
                if (!output.ToFullString().EndsWith('\n'))
                    after = [SyntaxFactory.CarriageReturnLineFeed, .. after];
                output = output.WithEndOfFileToken(output.EndOfFileToken.WithLeadingTrivia(
                    output.EndOfFileToken.LeadingTrivia.AddRange(after)));
                output = output.WithLeadingTrivia(output.GetLeadingTrivia().InsertRange(0, before));
            }

            return TriviaNormalizationHelper.CarrySymbolDefinitions(sourceRoot, output);
        }
    }
}
