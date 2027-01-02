using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Roslyn.Services;

/// <summary>
/// Provides preview operations for relocating a type between namespaces inside the same
/// project. Rewrites the type's <c>namespace</c> declaration, optionally moves the file to a
/// new path inside the project, and adjusts consumer <c>using</c> directives respecting
/// ambient-namespace resolution (consumers whose own namespace equals or is a descendant of the
/// source or target namespace may need no <c>using</c> change at all).
/// </summary>
/// <remarks>
/// Pairs with <c>get_namespace_dependencies</c> to close circular namespace dependencies.
/// For example, moving <c>DevicePlatform</c> from <c>Child.Sub</c> to <c>Child</c> can break
/// a cycle where <c>Child</c> imports <c>Child.Sub</c> which in turn references <c>Child</c>.
/// </remarks>
public interface INamespaceRelocationService
{
    /// <summary>
    /// Previews relocating a top-level type between namespaces inside the same project.
    /// </summary>
    /// <param name="workspaceId">The workspace session identifier returned by <c>workspace_load</c>.</param>
    /// <param name="typeName">Name of the top-level type to relocate (must be unique within <paramref name="fromNamespace"/>).</param>
    /// <param name="fromNamespace">Fully-qualified namespace currently containing the type.</param>
    /// <param name="toNamespace">Fully-qualified destination namespace inside the same project.</param>
    /// <param name="newFilePath">Optional absolute destination path. If null, the file stays in place and only its namespace declaration is rewritten.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<RefactoringPreviewDto> PreviewChangeTypeNamespaceAsync(
        string workspaceId,
        string typeName,
        string fromNamespace,
        string toNamespace,
        string? newFilePath,
        CancellationToken ct);
}

/// <inheritdoc cref="INamespaceRelocationService"/>
public sealed class NamespaceRelocationService : INamespaceRelocationService
{
    private readonly IWorkspaceManager _workspace;
    private readonly IPreviewStore _previewStore;
    private readonly ILogger<NamespaceRelocationService> _logger;

    public NamespaceRelocationService(
        IWorkspaceManager workspace,
        IPreviewStore previewStore,
        ILogger<NamespaceRelocationService> logger)
    {
        _workspace = workspace;
        _previewStore = previewStore;
        _logger = logger;
    }

    public async Task<RefactoringPreviewDto> PreviewChangeTypeNamespaceAsync(
        string workspaceId,
        string typeName,
        string fromNamespace,
        string toNamespace,
        string? newFilePath,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            throw new PublicArgumentException("Type name must be provided.", nameof(typeName));
        }
        if (string.IsNullOrWhiteSpace(fromNamespace))
        {
            throw new PublicArgumentException("Source namespace must be provided (use a file-move tool if the type currently has no namespace).", nameof(fromNamespace));
        }
        if (string.IsNullOrWhiteSpace(toNamespace))
        {
            throw new PublicArgumentException("Destination namespace must be provided.", nameof(toNamespace));
        }
        var destinationNamespace = ReceivingNamespaceFactory.TryNormalizeName(toNamespace)
            ?? throw new PublicArgumentException("Destination namespace must be a dot-separated list of C# identifiers.", nameof(toNamespace));
        if (NamespaceNameIdentity.AreSame(fromNamespace, destinationNamespace))
        {
            throw new PublicArgumentException("Source and destination namespaces must differ.", nameof(toNamespace));
        }

        var solution = _workspace.GetCurrentSolution(workspaceId);

        // Locate the type by (namespace + name). Must resolve uniquely across the project that
        // owns the source file. We search every document in every project for a TypeDeclaration
        // whose name matches AND whose enclosing namespace matches fromNamespace.
        var (sourceDocument, typeDecl, sourceProject, selectedType) =
            await FindTypeInNamespaceAsync(solution, typeName, fromNamespace, ct).ConfigureAwait(false);
        MovedDeclarationFileWriter.EnsureTopLevelDeclaration(typeDecl);

        // Compute destination file path. If the caller omitted newFilePath, the file stays put.
        var sourceFilePath = sourceDocument.FilePath
            ?? throw new InvalidOperationException("Source document must have a file path on disk.");
        var resolvedDestinationPath = ResolveDestinationPath(sourceFilePath, newFilePath, sourceProject);
        var isRelocating = !FileSystemPath.Comparer.Equals(
            Path.GetFullPath(sourceFilePath),
            Path.GetFullPath(resolvedDestinationPath));

        if (isRelocating)
        {
            DestinationFileCollision.ThrowIfOccupied(solution, resolvedDestinationPath,
                "Target file already exists. Choose a different newFilePath and retry.");
        }

        var warnings = new List<string>();

        // Rewrite the type's containing namespace, which may itself be nested:
        //   (a) without file relocation, when that declaration is top-level and the selected type
        //       is its only member, rename it in place;
        //   (b) without file relocation otherwise (other members: types, enums, delegates, nested
        //       namespaces; or a nested declaration), move only the selected type into a new
        //       top-level namespace declaration in the same file;
        //   (c) with file relocation, write the selected type to the destination file and
        //       remove its declaration from the source file.
        var tracking = await ConsumerBindings.CaptureAsync(solution, sourceDocument, typeDecl, selectedType, destinationNamespace, ct)
            .ConfigureAwait(false);
        var annotatedSource = tracking.Solution.GetDocument(sourceDocument.Id)
            ?? throw InvalidOperationErrors.Internal("The annotated source document is unavailable.");
        var annotatedRoot = (CompilationUnitSyntax)(await annotatedSource.GetSyntaxRootAsync(ct).ConfigureAwait(false)
            ?? throw InvalidOperationErrors.Internal("The annotated source syntax is unavailable."));
        var annotatedType = (MemberDeclarationSyntax)annotatedRoot.GetAnnotatedNodes(tracking.Declaration).Single();
        var destinationDocument = await ApplyNamespaceRewriteAsync(
            tracking.Solution,
            annotatedSource,
            annotatedRoot,
            annotatedType,
            destinationNamespace,
            resolvedDestinationPath,
            isRelocating,
            ct).ConfigureAwait(false);
        var consumerUpdates = await tracking.RepairAsync(destinationDocument, ct).ConfigureAwait(false);
        var updatedSolution = consumerUpdates.Solution;
        var finalDestination = updatedSolution.GetDocument(destinationDocument.Id)
            ?? throw InvalidOperationErrors.Internal("The projected destination document is unavailable.");
        var finalRoot = await finalDestination.GetSyntaxRootAsync(ct).ConfigureAwait(false);
        // The destination collision check must always run; a lost tracking annotation is a defect.
        var movedDeclarations = finalRoot?.GetAnnotatedNodes(tracking.Declaration).ToArray() ?? [];
        if (movedDeclarations.Length != 1)
            throw InvalidOperationErrors.Internal("The projected moved declaration could not be located.");
        // Persistence of a generated receiver type is decided on the final projection, so the check stays
        // there. The binding refusal is raised after it, so a same-name collision still wins.
        await MovedTypeDestinationIdentity.EnsureAvailableAsync(sourceProject, finalDestination,
            NamespaceMemberClassifier.GetTypeLikeIdentifier(movedDeclarations[0]).Span,
            updatedSolution, typeDecl, ct).ConfigureAwait(false);
        if (consumerUpdates.MovedDeclarationBroken)
        {
            throw new PublicInvalidOperationException(
                "The namespace change could not preserve every binding in the moved declaration. " +
                "Fully qualify the affected references in the source, then preview again.");
        }

        if (consumerUpdates.FallbackKeptOldUsingFiles.Count > 0)
        {
            warnings.Add(
                "Kept `using " + fromNamespace + ";` on " + consumerUpdates.FallbackKeptOldUsingFiles.Count +
                " consumer file(s) because the old namespace still holds other symbols or the file is declared inside it. " +
                "Re-run `get_namespace_dependencies` after apply to confirm the cycle is closed.");
        }

        var published = await PublishTextChangesAsync(solution, updatedSolution, ct).ConfigureAwait(false);
        if (WorkspaceWritePath.AddsDocumentWrittenElsewhere(published.GetChanges(solution)))
        {
            return WorkspaceWritePath.RefusedPreview();
        }
        if (isRelocating && NewDocumentCompileCoverage.Refusal(
                _workspace, workspaceId, solution, sourceFilePath, [resolvedDestinationPath],
                sourceProject.FilePath, ct) is { } uncovered)
        {
            return uncovered;
        }
        var changes = await SolutionDiffHelper.ComputeChangesAsync(solution, published, ct).ConfigureAwait(false);
        var description = isRelocating
            ? $"Change namespace of '{typeName}' from '{fromNamespace}' to '{toNamespace}' (file -> {Path.GetFileName(resolvedDestinationPath)})"
            : $"Change namespace of '{typeName}' from '{fromNamespace}' to '{toNamespace}'";
        var token = _previewStore.Store(
            workspaceId,
            published,
            _workspace.GetCurrentVersion(workspaceId),
            description,
            changes);

        _logger.LogInformation(
            "Prepared change-type-namespace preview for {TypeName} from {From} to {To} in workspace {WorkspaceId}",
            typeName,
            fromNamespace,
            toNamespace,
            workspaceId);

        return new RefactoringPreviewDto(
            token,
            description,
            changes,
            warnings.Count > 0 ? warnings : null);
    }


    private static async Task<Solution> PublishTextChangesAsync(Solution original, Solution analyzed, CancellationToken ct)
    {
        // Tracking annotations alter Roslyn document versions without changing their text.
        // Overlay the actual edits on the original states so stable apply writes only those files.
        var published = original;
        foreach (var project in analyzed.GetChanges(original).GetProjectChanges())
        {
            foreach (var id in project.GetRemovedDocuments())
                published = published.RemoveDocument(id);

            foreach (var id in project.GetAddedDocuments())
            {
                var document = analyzed.GetDocument(id)
                    ?? throw InvalidOperationErrors.Internal("The added relocation document is unavailable.");
                var text = await document.GetTextAsync(ct).ConfigureAwait(false);
                var version = await document.GetTextVersionAsync(ct).ConfigureAwait(false);
                published = published.AddDocument(DocumentInfo.Create(id, document.Name, folders: document.Folders,
                    sourceCodeKind: document.SourceCodeKind, loader: TextLoader.From(TextAndVersion.Create(text, version, document.FilePath)),
                    filePath: document.FilePath));
            }

            foreach (var id in project.GetChangedDocuments())
            {
                var previous = original.GetDocument(id)
                    ?? throw InvalidOperationErrors.Internal("The original relocation document is unavailable.");
                var projected = analyzed.GetDocument(id)
                    ?? throw InvalidOperationErrors.Internal("The changed relocation document is unavailable.");
                var before = await previous.GetTextAsync(ct).ConfigureAwait(false);
                var after = await projected.GetTextAsync(ct).ConfigureAwait(false);
                if (!before.ContentEquals(after))
                    published = published.WithDocumentText(id, after);
            }
        }
        return published;
    }

    /// <summary>
    /// Locate the type declaration whose containing namespace exactly matches
    /// <paramref name="fromNamespace"/>. Throws if not found or if multiple candidates exist
    /// (the caller must disambiguate via namespace).
    /// </summary>
    private static async Task<(Document Document, MemberDeclarationSyntax TypeDecl, Project Project, INamedTypeSymbol Type)>
        FindTypeInNamespaceAsync(Solution solution, string typeName, string fromNamespace, CancellationToken ct)
    {
        var matches = new List<(Document Document, MemberDeclarationSyntax TypeDecl, Project Project, INamedTypeSymbol Type)>();
        var fromKey = NamespaceNameIdentity.Of(fromNamespace);
        foreach (var project in solution.Projects)
        {
            // Use Roslyn's pre-built declaration index instead of parsing every document's syntax
            // tree. FindDeclarationsAsync returns only source declarations (metadata excluded)
            // whose identifier matches typeName.
            var declarations = await SymbolFinder
                .FindDeclarationsAsync(project, typeName, ignoreCase: false, SymbolFilter.Type, ct)
                .ConfigureAwait(false);

            foreach (var symbol in declarations.OfType<INamedTypeSymbol>())
            {
                if (!string.Equals(symbol.Name, typeName, StringComparison.Ordinal)) continue;
                if (symbol.ContainingNamespace is not { IsGlobalNamespace: false } nsSymbol) continue;
                if (!string.Equals(NamespaceNameIdentity.Of(nsSymbol), fromKey, StringComparison.Ordinal)) continue;

                // Resolve the symbol back to its concrete syntax. A partial type surfaces one
                // symbol with multiple declaring references — enumerate each so a split declaration
                // still trips the ">1 match" ambiguity guard the caller relies on, exactly as the
                // previous per-TypeDeclaration walk did.
                foreach (var syntaxRef in symbol.DeclaringSyntaxReferences)
                {
                    var document = solution.GetDocument(syntaxRef.SyntaxTree);
                    if (document?.FilePath is null) continue;
                    // Count each declaration once, in the project we queried, so a source symbol
                    // shared into other project-reference compilations is not listed twice.
                    if (document.Project.Id != project.Id) continue;
                    var declaringSyntax = await syntaxRef.GetSyntaxAsync(ct).ConfigureAwait(false);
                    // Class, struct, interface, record, enum and delegate declarations all relocate.
                    if (!NamespaceMemberClassifier.IsTypeLike(declaringSyntax)) continue;
                    var typeDecl = (MemberDeclarationSyntax)declaringSyntax;
                    matches.Add((document, typeDecl, document.Project, symbol));
                }
            }
        }

        if (matches.Count == 0)
        {
            throw new InvalidOperationException(
                $"Type '{typeName}' in namespace '{fromNamespace}' was not found in the workspace.");
        }
        if (matches.Count > 1)
        {
            var files = string.Join(", ", matches.Select(m => m.Document.FilePath));
            throw new InvalidOperationException(
                $"Type '{typeName}' in namespace '{fromNamespace}' matched multiple files: {files}. " +
                "change_type_namespace_preview requires a unique match.");
        }

        return matches[0];
    }

    /// <summary>
    /// Resolve the destination file path. If the caller passes <paramref name="newFilePath"/>,
    /// validate it sits inside the source project's directory (workspace-root sandbox).
    /// Otherwise the source path is returned unchanged.
    /// </summary>
    private static string ResolveDestinationPath(string sourceFilePath, string? newFilePath, Project sourceProject)
    {
        if (string.IsNullOrWhiteSpace(newFilePath))
        {
            return sourceFilePath;
        }

        string fullDestination;
        try
        {
            fullDestination = Path.GetFullPath(newFilePath);
        }
        catch (Exception exception) when (exception is ArgumentException or PathTooLongException)
        {
            throw ArgumentErrors.Redacted(nameof(newFilePath), "Destination path could not be normalized.", exception);
        }
        var projectFilePath = sourceProject.FilePath
            ?? throw new InvalidOperationException("Source project must have a file path on disk.");
        var projectDirectory = Path.GetDirectoryName(projectFilePath)
            ?? throw new InvalidOperationException($"Project directory could not be resolved for '{projectFilePath}'.");

        if (!FileSystemPath.IsStrictDescendant(projectDirectory, fullDestination))
        {
            throw new PublicArgumentException(
                "Destination file must be inside the source project directory.",
                nameof(newFilePath));
        }

        return fullDestination;
    }

    /// <summary>
    /// Moves the selected declaration and preserves the syntax tracked by the consumer pass.
    /// </summary>
    private static async Task<Document> ApplyNamespaceRewriteAsync(
        Solution solution,
        Document sourceDocument,
        CompilationUnitSyntax sourceRoot,
        MemberDeclarationSyntax typeDecl,
        string toNamespace,
        string destinationFilePath,
        bool isRelocating,
        CancellationToken ct)
    {
        var containingNs = typeDecl.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault()
            ?? throw InvalidOperationErrors.Internal("The selected type has no enclosing namespace declaration.");

        // Renaming the containing declaration in place is correct only when it is a top-level
        // declaration (its name IS the full namespace; a nested one would keep its enclosing
        // names, turning Outer.Inner into Outer.Target) and the selected type is its only member:
        // any other member (class, struct, interface, record, enum, delegate, nested namespace)
        // would be dragged along. Namespace-level usings and externs are not members, so they
        // never force extraction.
        var canRenameInPlace = containingNs.Parent is CompilationUnitSyntax && containingNs.Members.Count == 1;

        var semanticModel = await sourceDocument.GetSemanticModelAsync(ct).ConfigureAwait(false)
            ?? throw InvalidOperationErrors.Internal("Semantic model could not be created for the source document.");

        if (!isRelocating)
        {

            var updatedRoot = canRenameInPlace
                ? RewriteNamespaceName(sourceRoot, containingNs, toNamespace, semanticModel, ct)
                : MoveTypeIntoNewNamespaceInSameFile(sourceRoot, typeDecl, toNamespace, semanticModel, ct);
            var updatedDocument = sourceDocument.WithSyntaxRoot(updatedRoot);
            if (!canRenameInPlace)
            {
                // Format only the synthesized namespace declarations so their layout follows editorconfig.
                updatedDocument = await Formatter.FormatAsync(
                    updatedDocument, Formatter.Annotation, options: null, cancellationToken: ct).ConfigureAwait(false);
            }

            return updatedDocument;
        }

        // Relocating: write a new file for the relocated type and either remove the type from the
        // old file (if anything else remains in it) or remove the old file entirely.
        var removedTypeRoot = MovedDeclarationFileWriter.RemoveDeclaration(sourceRoot, typeDecl);
        Solution newSolution;
        if (!NamespaceMemberClassifier.HasRemainingContent(removedTypeRoot))
        {
            // Nothing but namespace shells, file-local directives and trivia is left; delete the file.
            newSolution = solution.RemoveDocument(sourceDocument.Id);
        }
        else
        {
            newSolution = solution.WithDocumentSyntaxRoot(sourceDocument.Id, removedTypeRoot);
        }

        // Build the new compilation unit for the moved type, wrapped in the destination namespace.
        var newFileRoot = BuildMovedTypeCompilationUnit(sourceRoot, typeDecl, toNamespace,
            ReceivingNamespaceFactory.RequireCSharpOptions(sourceDocument.Project.ParseOptions), semanticModel, ct);
        var targetProject = newSolution.GetProject(sourceDocument.Project.Id)!;
        var targetFileName = Path.GetFileName(destinationFilePath);
        var folders = ProjectMetadataParser.ComputeDocumentFolders(targetProject.FilePath, destinationFilePath);
        var newDoc = targetProject.AddDocument(
            targetFileName,
            SourceText.From(newFileRoot.ToFullString()),
            folders: folders,
            filePath: destinationFilePath);
        return newDoc.WithSyntaxRoot(await ConsumerBindings.RestoreAnnotationsAsync(newFileRoot, newDoc, ct).ConfigureAwait(false));
    }

    private static CompilationUnitSyntax RewriteNamespaceName(
        CompilationUnitSyntax root,
        BaseNamespaceDeclarationSyntax ns,
        string toNamespace,
        SemanticModel semanticModel,
        CancellationToken ct)
    {
        var newName = ReceivingNamespaceFactory.CreateName(toNamespace).WithTriviaFrom(ns.Name);
        // Imports written relative to the old namespace would rebind to the new one.
        var imports = MovedDeclarationFileWriter.PreserveImportBindings(ns.Usings, semanticModel, ct);
        var renamed = ns.WithName(newName).WithUsings(imports);
        return root.ReplaceNode(ns, renamed);
    }

    /// <summary>
    /// When the relocated type stays in the same file but cannot rename its containing declaration
    /// (other members remain, or the declaration is nested), move only that type into a new
    /// block-namespace declaration appended to the compilation unit. Every retained declaration
    /// stays at its original text position, so conditional-compilation directive pairs and their
    /// scope are untouched: the selected declaration is removed keeping its directives, and its
    /// moved copy carries every directive boundary it needs to stay balanced and conditional
    /// exactly as before. The appended block takes over the end-of-file trivia as its own leading
    /// trivia, so every directive that closes at the end of the file closes before the artificial
    /// namespace boundary rather than after it. A file-scoped source namespace is converted to
    /// block form first: C# forbids mixing file-scoped and block namespace declarations in one
    /// file (CS8955), and a file can hold at most one file-scoped declaration. Every synthesized
    /// declaration carries <see cref="Formatter.Annotation"/>; the caller must run
    /// <see cref="Formatter"/> over it.
    /// </summary>
    private static CompilationUnitSyntax MoveTypeIntoNewNamespaceInSameFile(
        CompilationUnitSyntax root,
        MemberDeclarationSyntax typeDecl,
        string toNamespace,
        SemanticModel semanticModel,
        CancellationToken ct)
    {
        var endOfLine = root.DescendantTrivia().FirstOrDefault(t => t.IsKind(SyntaxKind.EndOfLineTrivia)) is var eol
            && eol.IsKind(SyntaxKind.EndOfLineTrivia)
            ? eol
            : SyntaxFactory.EndOfLine(Environment.NewLine);

        // The moved copy keeps the type's own trivia (doc comments included), so none is left
        // behind in the retained file; the end-of-file trivia stays in the retained file.
        var (movedMember, namespaceExterns, namespaceUsings) = MovedDeclarationFileWriter.PrepareMovedMember(
            root, typeDecl, SyntaxFactory.List<UsingDirectiveSyntax>(), SyntaxFactory.TriviaList(),
            endOfFileTravelsWithMember: false, semanticModel, new HashSet<string>(), ct);

        var containingNs = typeDecl.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().First();
        var outermostNs = typeDecl.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Last();
        var tracked = root.TrackNodes(outermostNs, containingNs, typeDecl);
        var retained = MovedDeclarationFileWriter.RemoveDeclaration(tracked, tracked.GetCurrentNode(typeDecl)!);

        // The retained block lost a member; let the formatter tidy its closing brace.
        if (retained.GetCurrentNode(containingNs) is NamespaceDeclarationSyntax block)
        {
            retained = retained.ReplaceNode(block, block.WithCloseBraceToken(
                block.CloseBraceToken.WithAdditionalAnnotations(Formatter.Annotation)));
        }

        var endOfFileTrivia = retained.EndOfFileToken.LeadingTrivia;
        var newBlockLeadingTrivia = SyntaxFactory.TriviaList(endOfLine);
        if (retained.GetCurrentNode(outermostNs) is FileScopedNamespaceDeclarationSyntax currentFileScoped)
        {
            var fileScoped = currentFileScoped;
            // Drop the blank line that followed `namespace X;` so the block opens cleanly.
            if (fileScoped.Externs.Count == 0 && fileScoped.Usings.Count == 0 &&
                fileScoped.Members.FirstOrDefault() is { } firstMember)
            {
                fileScoped = fileScoped.ReplaceNode(firstMember, firstMember.WithLeadingTrivia(
                    firstMember.GetLeadingTrivia().SkipWhile(IsWhitespaceOrEndOfLine)));
            }

            // The converted block spans the rest of the file, so its brace goes after the
            // end-of-file trivia (the directives that close there).
            var converted = SyntaxFactory.NamespaceDeclaration(
                    fileScoped.AttributeLists,
                    fileScoped.Modifiers,
                    fileScoped.NamespaceKeyword,
                    fileScoped.Name,
                    SyntaxFactory.Token(SyntaxKind.OpenBraceToken)
                        .WithTrailingTrivia(fileScoped.SemicolonToken.TrailingTrivia),
                    fileScoped.Externs,
                    fileScoped.Usings,
                    fileScoped.Members,
                    SyntaxFactory.Token(SyntaxKind.CloseBraceToken)
                        .WithLeadingTrivia(endOfFileTrivia)
                        .WithTrailingTrivia(endOfLine),
                    semicolonToken: default)
                .WithAdditionalAnnotations(Formatter.Annotation);
            retained = retained.ReplaceNode(currentFileScoped, converted);
        }
        else
        {
            newBlockLeadingTrivia = endOfFileTrivia.Add(endOfLine);
        }

        retained = retained.WithEndOfFileToken(retained.EndOfFileToken.WithLeadingTrivia(SyntaxFactory.TriviaList()));

        // Append a new block-namespace declaration for the relocated type, reusing the file's own
        // line terminator for the separator and the final newline.
        var relocatedType = movedMember
            .WithLeadingTrivia(movedMember.GetLeadingTrivia().SkipWhile(IsWhitespaceOrEndOfLine));
        var appended = SyntaxFactory.NamespaceDeclaration(ReceivingNamespaceFactory.CreateName(toNamespace))
            // The enclosing namespace scopes' imports stay with the retained declarations; the
            // moved copy gets its own so it keeps the bindings it was written against.
            .WithExterns(namespaceExterns)
            .WithUsings(namespaceUsings)
            .WithMembers(SyntaxFactory.SingletonList<MemberDeclarationSyntax>(relocatedType))
            .WithCloseBraceToken(SyntaxFactory.Token(SyntaxKind.CloseBraceToken).WithTrailingTrivia(endOfLine))
            .WithLeadingTrivia(newBlockLeadingTrivia)
            .WithAdditionalAnnotations(Formatter.Annotation);

        return retained.AddMembers(appended);
    }

    private static bool IsWhitespaceOrEndOfLine(SyntaxTrivia trivia) =>
        trivia.IsKind(SyntaxKind.WhitespaceTrivia) || trivia.IsKind(SyntaxKind.EndOfLineTrivia);

    private static CompilationUnitSyntax BuildMovedTypeCompilationUnit(
        CompilationUnitSyntax sourceRoot,
        MemberDeclarationSyntax typeDecl,
        string toNamespace,
        CSharpParseOptions receivingOptions,
        SemanticModel semanticModel,
        CancellationToken ct)
    {
        var destinationNs = MovedDeclarationFileWriter.FrameNamespace(
            ReceivingNamespaceFactory.Create(toNamespace, receivingOptions),
            SyntaxFactory.TriviaList(SyntaxFactory.CarriageReturnLineFeed, SyntaxFactory.CarriageReturnLineFeed));
        var (root, _) = MovedDeclarationFileWriter.CreateCompilationUnit(
            sourceRoot, typeDecl, sourceRoot.Usings, destinationNs, semanticModel, new HashSet<string>(), ct);
        // A file with global usings is always retained, so the new file must not repeat them. Keep
        // the complete directive pairs together through the writer's projection before removing
        // the duplicates. An adjacent ordinary using can own the closing trivia.
        return root.RemoveNodes(root.Usings.Where(import => import.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword)),
            SyntaxRemoveOptions.KeepExteriorTrivia | SyntaxRemoveOptions.KeepDirectives)
            ?? throw InvalidOperationErrors.Internal("The projected destination syntax is unavailable.");
    }

    private sealed record ConsumerUpdateResult(
        Solution Solution, IReadOnlyList<string> FallbackKeptOldUsingFiles, bool MovedDeclarationBroken);

    private sealed class ConsumerBindings(
        Document sourceDocument,
        INamedTypeSymbol selectedType,
        string destinationNamespace)
    {
        private const string AnnotationKind = "NamespaceRelocationBinding";

        // ImportOwner marks the global extern-qualified import of the old namespace that a short
        // reference reaches from another file, where that extern alias is not in scope.
        private sealed record Reference(
            SyntaxAnnotation Annotation, string? ExternAlias, bool Short, bool TypeAlias, bool ExpressionName,
            SyntaxAnnotation? ImportOwner);
        private sealed record OldImport(SyntaxAnnotation Annotation, IReadOnlySet<AssemblyIdentity> Contributors, string? ExternAlias);
        // TypeName is set where a source-document node names a type that can be requalified if the move rebinds it.
        private sealed record Lookup(
            SyntaxAnnotation Annotation, string OriginalBinding, bool ImplicitExtension, QualifiableType? TypeName = null);
        private sealed record QualifiableType(string Definition, string Container);
        private sealed record ImportOperand(SyntaxAnnotation Annotation, TypeSyntax Syntax, IReadOnlyList<OperandPart> Parts);
        private sealed record OperandPart(SyntaxAnnotation Annotation, string Binding, NameSyntax Qualifier);
        private sealed record DocumentBindings(
            List<Reference> References, List<OldImport> OldImports, List<Lookup> Lookups, List<ImportOperand> ImportOperands);

        private readonly Dictionary<DocumentId, DocumentBindings> _documents = [];
        private readonly Dictionary<(DocumentId Document, TextSpan Span), SyntaxAnnotation> _importMarkers = [];
        private readonly string[] _sourceNamespace = NamespaceNameIdentity.Of(selectedType.ContainingNamespace).Split('.');
        private string? _destinationPath;

        public Solution Solution { get; private set; } = sourceDocument.Project.Solution;
        public SyntaxAnnotation Declaration { get; } = new(AnnotationKind);

        public static async Task<ConsumerBindings> CaptureAsync(
            Solution original, Document source, MemberDeclarationSyntax declaration,
            INamedTypeSymbol selectedType, string destinationNamespace, CancellationToken ct)
        {
            var bindings = new ConsumerBindings(source, selectedType, destinationNamespace);
            var consumers = original.GetProjectDependencyGraph().GetProjectsThatTransitivelyDependOnThisProject(source.Project.Id)
                .Append(source.Project.Id).ToHashSet();
            var documents = original.Projects.Where(project => project.Language == LanguageNames.CSharp)
                .SelectMany(project => project.Documents).Where(document => document.FilePath is not null).ToArray();
            // Bind only documents that can reference the moved type: those that spell its name,
            // its attribute short name or the old namespace's last segment, together with every
            // linked view of a captured file. A captured global import or alias reaches every
            // document of its project, so that project is captured whole.
            var views = documents.ToLookup(document => document.FilePath!, FileSystemPath.Comparer);
            var pending = new Queue<Document>();
            var queued = new HashSet<DocumentId>();
            void Enqueue(Document document)
            {
                foreach (var view in views[document.FilePath!])
                {
                    if (queued.Add(view.Id))
                        pending.Enqueue(view);
                }
            }
            foreach (var document in documents.Where(document => consumers.Contains(document.Project.Id)))
            {
                ct.ThrowIfCancellationRequested();
                if (document.Id == source.Id ||
                    (await document.GetSyntaxRootAsync(ct).ConfigureAwait(false) is { } candidate && bindings.MaySpellReference(candidate)))
                {
                    Enqueue(document);
                }
            }

            var wholeProjects = new HashSet<ProjectId>();
            while (pending.TryDequeue(out var document))
            {
                ct.ThrowIfCancellationRequested();
                if (await document.GetSyntaxRootAsync(ct).ConfigureAwait(false) is not CompilationUnitSyntax root)
                    continue;

                var model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false)
                    ?? throw InvalidOperationErrors.Internal("The consumer semantic model is unavailable.");
                var captured = new DocumentBindings([], [], [], []);
                var tracksGlobalImport = false;
                var annotations = new Dictionary<SyntaxNode, List<SyntaxAnnotation>>();
                var trackedImports = new HashSet<UsingDirectiveSyntax>();
                SyntaxAnnotation Track(SyntaxNode node, SyntaxAnnotation? existing = null)
                {
                    var annotation = existing ?? new SyntaxAnnotation(AnnotationKind);
                    if (!annotations.TryGetValue(node, out var markers))
                        annotations.Add(node, markers = []);
                    markers.Add(annotation);
                    return annotation;
                }

                if (document.Id == source.Id)
                    annotations.Add(declaration, [bindings.Declaration]);

                foreach (var node in root.DescendantNodes(descendIntoTrivia: true))
                {
                    ct.ThrowIfCancellationRequested();
                    if (node is UsingDirectiveSyntax import &&
                        model.GetSymbolInfo(import.NamespaceOrType, ct).Symbol is INamespaceSymbol imported &&
                        bindings.IsOldNamespace(imported))
                    {
                        captured.OldImports.Add(new OldImport(Track(import, bindings.ImportMarker(document.Id, import)),
                            NamespaceContributors(imported), ExternQualifier(import.NamespaceOrType, model, ct)));
                        tracksGlobalImport |= import.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword);
                    }

                    if (ImplicitBindingReader.IsImplicitBindingNode(node))
                    {
                        if (bindings.ReadImplicit(model, node, projected: false, ct) is not { } implicitBinding)
                            continue;
                        if (ReferenceEquals(implicitBinding, ImplicitBinding.Unreadable))
                        {
                            throw new PublicInvalidOperationException(
                                "The namespace change cannot verify a compiler-chosen call in " +
                                $"{Path.GetFileName(document.FilePath)}:{node.GetLocation().GetLineSpan().StartLinePosition.Line + 1}. " +
                                "Write that call explicitly, then preview again.");
                        }
                        captured.Lookups.Add(new Lookup(Track(node), implicitBinding.Identity,
                            implicitBinding.Methods.Any(bindings.IsMovedExtensionMember)));
                        continue;
                    }

                    if (!IsLookup(node))
                        continue;
                    var symbol = ReadBinding(model, node, ct);
                    if (symbol is null or ITypeSymbol { TypeKind: TypeKind.Error })
                        continue;

                    if (bindings.IsSelected(TypeDenotedBy(node, symbol), projected: false) && CanQualify(node))
                    {
                        var aliasTarget = node is SimpleNameSyntax simple && model.GetAliasInfo(simple, ct)?.Target is ITypeSymbol;
                        var shortReference = IsShortReference(node);
                        var externAlias = ExternQualifier(node, model, ct);
                        SyntaxAnnotation? importOwner = null;
                        if (externAlias is null && shortReference && !aliasTarget &&
                            bindings.FindExternImport(node, model, ct) is { } route)
                        {
                            externAlias = route.Alias;
                            // Extern aliases are file-scoped. A global import from another file is
                            // the only route that reaches this site, so it must carry the repair.
                            if (!IsExternAliasInScope(node, route.Alias) &&
                                original.GetDocumentId(route.Directive.SyntaxTree) is { } owner)
                            {
                                importOwner = bindings.ImportMarker(owner, route.Directive);
                            }
                        }
                        captured.References.Add(new Reference(Track(node), externAlias,
                            shortReference, aliasTarget, IsExpressionName(node), importOwner));
                        if (node.FirstAncestorOrSelf<UsingDirectiveSyntax>() is { } directive)
                        {
                            trackedImports.Add(directive);
                            tracksGlobalImport |= directive.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword);
                        }
                    }

                    if (bindings.BindingIdentity(symbol, projected: false) is { } identity)
                        captured.Lookups.Add(new Lookup(Track(node), identity,
                            symbol is IMethodSymbol { ReducedFrom: not null } or
                            { ContainingType.IsExtension: true } && bindings.IsMovedExtensionMember(symbol),
                            document.Id == source.Id ? bindings.QualifiableTypeName(model, node, symbol, ct) : null));
                }

                // MovedDeclarationFileWriter may synthesize a using operand from its symbol.
                // Remember the original operand for tracked type aliases and static imports.
                foreach (var directive in trackedImports)
                {
                    var parts = new List<OperandPart>();
                    foreach (var name in directive.NamespaceOrType.DescendantNodesAndSelf().OfType<NameSyntax>().Where(IsLookup))
                    {
                        if (model.GetSymbolInfo(name, ct).Symbol is not INamedTypeSymbol type ||
                            bindings.IsSelected(type, projected: false) || type.ContainingType is not null ||
                            type.TypeKind == TypeKind.Error || RightmostName(name).Identifier.ValueText != type.Name ||
                            ExternQualifier(name, model, ct) is not null)
                        {
                            continue;
                        }
                        var qualifier = type.ContainingNamespace.IsGlobalNamespace
                            ? SyntaxFactory.IdentifierName("global")
                            : SyntaxFactory.ParseName(type.ContainingNamespace.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
                        parts.Add(new OperandPart(Track(name), bindings.TypeIdentity(type, projected: false), qualifier));
                    }
                    captured.ImportOperands.Add(new ImportOperand(Track(directive), directive.NamespaceOrType, parts));
                }

                bindings._documents.Add(document.Id, captured);
                if (tracksGlobalImport && wholeProjects.Add(document.Project.Id))
                {
                    foreach (var sibling in documents.Where(item => item.Project.Id == document.Project.Id))
                        Enqueue(sibling);
                }
                if (annotations.Count == 0)
                    continue;
                var tracked = root.ReplaceNodes(annotations.Keys, (originalNode, rewritten) =>
                    rewritten.WithAdditionalAnnotations(annotations[originalNode]));
                // Store annotated operand descendants, including every nested selected occurrence.
                for (var i = 0; i < captured.ImportOperands.Count; i++)
                {
                    var operand = captured.ImportOperands[i];
                    var directive = (UsingDirectiveSyntax)tracked.GetAnnotatedNodes(operand.Annotation).Single();
                    captured.ImportOperands[i] = operand with { Syntax = directive.NamespaceOrType };
                }
                bindings.Solution = bindings.Solution.WithDocumentSyntaxRoot(document.Id, tracked);
            }
            return bindings;
        }

        public static async Task<CompilationUnitSyntax> RestoreAnnotationsAsync(
            CompilationUnitSyntax emitted, Document reparsed, CancellationToken ct)
        {
            var parsed = (CompilationUnitSyntax)(await reparsed.GetSyntaxRootAsync(ct).ConfigureAwait(false)
                ?? throw InvalidOperationErrors.Internal("The reparsed destination syntax is unavailable."));
            var markers = emitted.GetAnnotatedNodes(AnnotationKind)
                .ToLookup(node => (node.RawKind, node.Span));
            var active = parsed.DescendantNodes(descendIntoTrivia: true)
                .Where(node => markers.Contains((node.RawKind, node.Span))).ToArray();
            return parsed.ReplaceNodes(active, (original, rewritten) =>
                rewritten.WithAdditionalAnnotations(markers[(original.RawKind, original.Span)]
                    .SelectMany(node => node.GetAnnotations(AnnotationKind))));
        }

        public async Task<ConsumerUpdateResult> RepairAsync(Document destination, CancellationToken ct)
        {
            _destinationPath = destination.FilePath;
            var solution = destination.Project.Solution;
            var relevant = _documents.Where(pair => pair.Value.References.Count > 0 || pair.Value.OldImports.Count > 0 ||
                pair.Value.Lookups.Any(lookup => lookup.ImplicitExtension))
                .Select(pair => pair.Key).Append(sourceDocument.Id).Append(destination.Id).Distinct().ToArray();

            // A projected directive can have a synthesized operand. The annotation on the
            // directive identifies which original operand and nested sites must travel with it.
            foreach (var id in relevant)
            {
                if (solution.GetDocument(id) is not { } document)
                    continue;
                var root = await GetRootAsync(document, ct).ConfigureAwait(false);
                var data = GetBindings(id, destination.Id);
                var operands = MarkedNodes(root, data.ImportOperands, item => item.Annotation)
                    .Where(pair => pair.Node is UsingDirectiveSyntax import &&
                        (!import.NamespaceOrType.ContainsAnnotations || !import.NamespaceOrType.IsEquivalentTo(pair.Item.Syntax)))
                    .ToDictionary(pair => (UsingDirectiveSyntax)pair.Node, pair => pair.Item.Syntax);
                if (operands.Count > 0)
                {
                    root = root.ReplaceNodes(operands.Keys, (original, rewritten) => rewritten.WithNamespaceOrType(
                        operands[original].WithTriviaFrom(rewritten.NamespaceOrType)));
                    solution = solution.WithDocumentSyntaxRoot(id, root);
                }
            }

            var beforeImportCleanup = solution;
            var remoteOwners = _documents.Values.SelectMany(data => data.References)
                .Select(reference => reference.ImportOwner).OfType<SyntaxAnnotation>().ToHashSet();
            var fallback = new HashSet<string>(FileSystemPath.Comparer);
            var potentialCleanup = new List<(DocumentId Id, bool Global)>();
            foreach (var id in relevant)
            {
                if (beforeImportCleanup.GetDocument(id) is not { } document)
                    continue;
                var (root, model) = await GetDocumentBindingAsync(document, ct).ConfigureAwait(false);
                var removals = new List<UsingDirectiveSyntax>();
                var retargets = new Dictionary<UsingDirectiveSyntax, UsingDirectiveSyntax>();
                foreach (var (item, node) in MarkedNodes(root, GetBindings(id, destination.Id).OldImports, item => item.Annotation))
                {
                    var import = (UsingDirectiveSyntax)node;
                    if (StillImportsOldNamespace(import, item, model, ct))
                    {
                        if (import.Alias is null && document.FilePath is { } path)
                            fallback.Add(path);
                        continue;
                    }

                    // Another file's short references reach the moved type only through this
                    // extern-qualified global import, so it moves with the type instead of going.
                    if (import.Alias is null && item.ExternAlias is { } externAlias && remoteOwners.Contains(item.Annotation))
                    {
                        retargets.Add(import, import.WithNamespaceOrType(
                            WithQualifierTrivia(CreateQualifiedDestination(externAlias), import.NamespaceOrType)));
                    }
                    else if (import.Alias is null)
                        removals.Add(import);
                    else
                    {
                        var replacement = WithQualifierTrivia(item.ExternAlias is null ? ReceivingNamespaceFactory.CreateName(destinationNamespace)
                            : CreateQualifiedDestination(item.ExternAlias), import.NamespaceOrType);
                        retargets.Add(import, import.WithNamespaceOrType(replacement));
                    }
                }
                if (removals.Count == 0 && retargets.Count == 0)
                    continue;
                potentialCleanup.Add((id, removals.Concat(retargets.Keys).Any(import => import.GlobalKeyword.RawKind != 0)));
                if (retargets.Count > 0)
                    root = root.ReplaceNodes(retargets.Keys, (original, _) => retargets[original]);
                if (removals.Count > 0)
                {
                    var removalMarkers = removals.SelectMany(import => import.GetAnnotations(AnnotationKind)).ToHashSet();
                    root = root.RemoveNodes(root.GetAnnotatedNodes(AnnotationKind).OfType<UsingDirectiveSyntax>()
                        .Where(import => import.GetAnnotations(AnnotationKind).Any(removalMarkers.Contains)),
                        SyntaxRemoveOptions.KeepExteriorTrivia) ?? throw InvalidOperationErrors.Internal("The consumer root was removed.");
                }
                solution = solution.WithDocumentSyntaxRoot(id, root);
            }

            solution = await ConfirmRetargetedAliasesAsync(solution, potentialCleanup.Select(change => change.Id), destination.Id, ct)
                .ConfigureAwait(false);
            solution = await RepairReferencesAsync(solution, relevant, destination.Id, shortReferences: false, ct)
                .ConfigureAwait(false);
            solution = await RepairCarriedOperandBindingsAsync(solution, destination.Id, ct).ConfigureAwait(false);
            // A moved extension member binds for a consumer only once its own signature resolves, so the
            // declaration is repaired before the consumer trials as well as after them.
            solution = (await RepairMovedDeclarationAsync(solution, destination.Id, ct).ConfigureAwait(false)).Solution;

            foreach (var id in relevant)
            {
                if (solution.GetDocument(id) is not { } document)
                    continue;
                var (root, model) = await GetDocumentBindingAsync(document, ct).ConfigureAwait(false);
                var data = GetBindings(id, destination.Id);
                var unresolved = MarkedNodes(root, data.References, item => item.Annotation)
                    .Where(pair => pair.Item.Short && !pair.Item.TypeAlias && !HasSelectedBinding(pair.Node, model, ct))
                    .Select(pair => pair.Item.Annotation).ToHashSet();
                var unresolvedExtensions = MarkedNodes(root, data.Lookups.Where(lookup => lookup.ImplicitExtension), lookup => lookup.Annotation)
                    .Where(pair => !HasOriginalLookup(pair.Item, pair.Node, model, ct)).Select(pair => pair.Item).ToArray();
                if (unresolved.Count == 0 && unresolvedExtensions.Length == 0)
                    continue;

                var trialRoot = root.WithUsings(root.Usings.Add(CreateDestinationImport(root)));
                var trial = solution.WithDocumentSyntaxRoot(id, trialRoot);
                var candidate = trial.GetDocument(id)
                    ?? throw InvalidOperationErrors.Internal("The consumer trial document is unavailable.");
                var (candidateRoot, candidateModel) = await GetDocumentBindingAsync(candidate, ct).ConfigureAwait(false);
                var imported = candidateRoot.Usings.Last();
                if (!IsDestinationNamespace(candidateModel.GetSymbolInfo(imported.NamespaceOrType, ct).Symbol) ||
                    (!MarkedNodes(candidateRoot, data.References, item => item.Annotation).Any(pair =>
                        unresolved.Contains(pair.Item.Annotation) && HasSelectedBinding(pair.Node, candidateModel, ct)) &&
                    !MarkedNodes(candidateRoot, unresolvedExtensions, item => item.Annotation).Any(pair =>
                        HasOriginalLookup(pair.Item, pair.Node, candidateModel, ct))) ||
                    await ChangesUnrelatedBindingAsync(solution, trial, id, destination.Id, ct).ConfigureAwait(false) ||
                    await ImportAffectsLinkedViewAsync(solution, document, destination.Id, ct).ConfigureAwait(false))
                {
                    continue;
                }
                solution = trial;
            }

            solution = await AddOwnerDestinationImportsAsync(solution, relevant, remoteOwners, destination.Id, ct)
                .ConfigureAwait(false);
            solution = await RepairReferencesAsync(solution, relevant, destination.Id, shortReferences: true, ct)
                .ConfigureAwait(false);
            // Compare import cleanup as a set. A global directive can affect every document in
            // its project, including those that do not contain any selected reference.
            foreach (var id in potentialCleanup.SelectMany(change => change.Global
                ? solution.GetProject(change.Id.ProjectId)!.DocumentIds
                : [change.Id]).Distinct())
            {
                if (await ChangesUnrelatedBindingAsync(beforeImportCleanup, solution, id, destination.Id, ct).ConfigureAwait(false))
                    throw BindingConflict();
            }

            var movedDeclaration = await RepairMovedDeclarationAsync(solution, destination.Id, ct).ConfigureAwait(false);
            solution = movedDeclaration.Solution;
            solution = await ReconcileLinkedConsumersAsync(solution, destination.Id, ct).ConfigureAwait(false);
            foreach (var id in relevant)
            {
                if (solution.GetDocument(id) is not { } document)
                    continue;
                var (root, model) = await GetDocumentBindingAsync(document, ct).ConfigureAwait(false);
                var data = GetBindings(id, destination.Id);
                var sites = MarkedNodes(root, data.References, item => item.Annotation).ToArray();
                if (sites.Any(pair => !HasSelectedBinding(pair.Node, model, ct)) ||
                    (id != sourceDocument.Id && id != destination.Id && sites.Length != data.References.Count) ||
                    MarkedNodes(root, data.Lookups.Where(lookup => lookup.OriginalBinding.Contains("<selected>", StringComparison.Ordinal)),
                        lookup => lookup.Annotation).Any(pair => !HasOriginalLookup(pair.Item, pair.Node, model, ct)))
                {
                    throw BindingConflict();
                }
            }
            return new ConsumerUpdateResult(solution, fallback.ToArray(), movedDeclaration.Broken);
        }

        private DocumentBindings GetBindings(DocumentId id, DocumentId destination) => _documents[
            id == destination ? sourceDocument.Id : id];

        private bool IsDestinationNamespace(ISymbol? symbol) =>
            symbol is INamespaceSymbol target && NamespaceNameIdentity.Of(target) == NamespaceNameIdentity.Of(destinationNamespace) &&
            NamespaceContributors(target).Contains(selectedType.ContainingAssembly.Identity);

        private bool HasOriginalLookup(Lookup lookup, SyntaxNode node, SemanticModel model, CancellationToken ct) =>
            NodeIdentity(model, node, ct) == lookup.OriginalBinding;

        // The one reader of what a tracked node binds in a projected solution.
        private string? NodeIdentity(SemanticModel model, SyntaxNode node, CancellationToken ct) =>
            ImplicitBindingReader.IsImplicitBindingNode(node)
                ? ReadImplicit(model, node, projected: true, ct)?.Identity
                : ReadBinding(model, node, ct) is { } symbol ? BindingIdentity(symbol, projected: true) : null;

        private ImplicitBinding? ReadImplicit(SemanticModel model, SyntaxNode node, bool projected, CancellationToken ct) =>
            ImplicitBindingReader.Read(model, node, method => MethodIdentity(method, projected),
                type => TypeIdentity(type, projected), ct);

        private bool IsMovedExtensionMember(ISymbol symbol)
        {
            var member = symbol is IMethodSymbol method ? method.ReducedFrom ?? method : symbol;
            return (member is IMethodSymbol { IsExtensionMethod: true } || member.ContainingType?.IsExtension == true) &&
                IsWithinSelected(member.ContainingType);
        }

        // An extension block is a nested type of the static class that declares it.
        private bool IsWithinSelected(INamedTypeSymbol? type) =>
            type is not null && (IsSelected(type, projected: false) || IsWithinSelected(type.ContainingType));

        private QualifiableType? QualifiableTypeName(SemanticModel model, SyntaxNode node, ISymbol symbol, CancellationToken ct)
        {
            if (TypeDenotedBy(node, symbol) is not INamedTypeSymbol { TypeKind: not TypeKind.Error } type ||
                IsWithinSelected(type) || node is IdentifierNameSyntax name && (name.IsVar || model.GetAliasInfo(name, ct) is not null))
            {
                return null;
            }

            var container = type.ContainingType?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
                ?? (type.ContainingNamespace.IsGlobalNamespace
                    ? "global"
                    : type.ContainingNamespace.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
            return new QualifiableType(TypeIdentity(type.OriginalDefinition, projected: false), container);
        }

        private async Task<bool> ImportAffectsLinkedViewAsync(
            Solution solution, Document document, DocumentId destination, CancellationToken ct)
        {
            if (document.FilePath is not { } path)
                return false;
            foreach (var id in solution.GetDocumentIdsWithFilePath(path))
            {
                if (id == document.Id || solution.GetDocument(id) is not { } view || view.Project.Language != LanguageNames.CSharp)
                    continue;
                var root = await GetRootAsync(view, ct).ConfigureAwait(false);
                var import = CreateDestinationImport(root);
                if (root.Usings.Any(existing => existing.IsEquivalentTo(import)))
                    continue;
                var trial = view.WithSyntaxRoot(root.WithUsings(root.Usings.Add(import)));
                var (candidateRoot, candidateModel) = await GetDocumentBindingAsync(trial, ct).ConfigureAwait(false);
                if (!IsDestinationNamespace(candidateModel.GetSymbolInfo(candidateRoot.Usings.Last().NamespaceOrType, ct).Symbol) ||
                    await ChangesUnrelatedBindingAsync(solution, trial.Project.Solution, id, destination, ct).ConfigureAwait(false))
                {
                    return true;
                }
            }
            return false;
        }

        private async Task<Solution> ConfirmRetargetedAliasesAsync(
            Solution solution, IEnumerable<DocumentId> editedDocuments, DocumentId destination, CancellationToken ct)
        {
            foreach (var id in editedDocuments)
            {
                if (solution.GetDocument(id) is not { } document)
                    continue;
                var (root, model) = await GetDocumentBindingAsync(document, ct).ConfigureAwait(false);
                var badAliases = MarkedNodes(root, GetBindings(id, destination).OldImports, item => item.Annotation)
                    .Where(pair => pair.Node is UsingDirectiveSyntax { Alias: not null } import &&
                        !IsDestinationNamespace(model.GetSymbolInfo(import.NamespaceOrType, ct).Symbol) &&
                        !StillImportsOldNamespace(import, pair.Item, model, ct))
                    .ToDictionary(pair => (UsingDirectiveSyntax)pair.Node, pair => pair.Item);
                if (badAliases.Count == 0)
                    continue;
                var missing = badAliases.Where(pair => pair.Value.ExternAlias is { } alias && !IsExternAliasInScope(pair.Key, alias))
                    .Select(pair => pair.Value.ExternAlias!).ToArray();
                var qualified = root.ReplaceNodes(badAliases.Keys, (original, rewritten) =>
                    rewritten.WithNamespaceOrType(WithQualifierTrivia(CreateQualifiedDestination(badAliases[original].ExternAlias),
                        rewritten.NamespaceOrType)));
                solution = solution.WithDocumentSyntaxRoot(id, DeclareExternAliases(qualified, missing));
            }
            return solution;
        }

        // An alias of Old still reaches its child namespaces. A namespace import brings in only
        // the types declared directly in Old, so it stays only while some remain, or where its
        // scope is itself declared inside Old (the import was already redundant there).
        private bool StillImportsOldNamespace(UsingDirectiveSyntax import, OldImport original, SemanticModel model, CancellationToken ct) =>
            model.GetSymbolInfo(import.NamespaceOrType, ct).Symbol is INamespaceSymbol target &&
            NamespaceNameIdentity.Of(target) == string.Join('.', _sourceNamespace) &&
            NamespaceContributors(target).Overlaps(original.Contributors) &&
            (import.Alias is not null || !target.GetTypeMembers().IsEmpty || DeclaresInsideOldNamespace(import.Parent));

        private bool DeclaresInsideOldNamespace(SyntaxNode? scope)
        {
            var oldKey = string.Join('.', _sourceNamespace);
            return scope?.DescendantNodesAndSelf().OfType<BaseNamespaceDeclarationSyntax>().Any(declared =>
            {
                var name = string.Join('.', declared.AncestorsAndSelf().OfType<BaseNamespaceDeclarationSyntax>().Reverse()
                    .Select(item => NamespaceNameIdentity.Of(item.Name)));
                return name == oldKey || name.StartsWith(oldKey + ".", StringComparison.Ordinal);
            }) == true;
        }

        private NameSyntax CreateQualifiedDestination(string? externAlias) =>
            SyntaxFactory.ParseName((externAlias ?? "global") + "::" + ReceivingNamespaceFactory.CreateName(destinationNamespace));

        private static async Task<CompilationUnitSyntax> GetRootAsync(Document document, CancellationToken ct) =>
            (CompilationUnitSyntax)(await document.GetSyntaxRootAsync(ct).ConfigureAwait(false)
                ?? throw InvalidOperationErrors.Internal("The consumer syntax root is unavailable."));

        private static async Task<(CompilationUnitSyntax Root, SemanticModel Model)> GetDocumentBindingAsync(
            Document document, CancellationToken ct) =>
            (await GetRootAsync(document, ct).ConfigureAwait(false),
                await document.GetSemanticModelAsync(ct).ConfigureAwait(false)
                    ?? throw InvalidOperationErrors.Internal("The projected consumer semantic model is unavailable."));

        private static IEnumerable<(T Item, SyntaxNode Node)> MarkedNodes<T>(
            CompilationUnitSyntax root, IEnumerable<T> items, Func<T, SyntaxAnnotation> getAnnotation)
        {
            var byAnnotation = items.ToDictionary(getAnnotation);
            foreach (var node in root.GetAnnotatedNodes(AnnotationKind))
            {
                foreach (var annotation in node.GetAnnotations(AnnotationKind))
                {
                    if (byAnnotation.TryGetValue(annotation, out var item))
                        yield return (item, node);
                }
            }
        }

        private bool HasSelectedBinding(SyntaxNode node, SemanticModel model, CancellationToken ct) =>
            ReadBinding(model, node, ct) is { } symbol && IsSelected(TypeDenotedBy(node, symbol), projected: true);

        private async Task<Solution> RepairReferencesAsync(
            Solution solution, IEnumerable<DocumentId> relevant, DocumentId destination, bool shortReferences, CancellationToken ct)
        {
            var rewrites = new List<(DocumentId Id, CompilationUnitSyntax Root)>();
            foreach (var id in relevant)
            {
                if (solution.GetDocument(id) is not { } document)
                    continue;
                var (root, model) = await GetDocumentBindingAsync(document, ct).ConfigureAwait(false);
                var sites = MarkedNodes(root, GetBindings(id, destination).References, item => item.Annotation)
                    .Where(pair => pair.Item.Short == shortReferences && !pair.Item.TypeAlias &&
                        !HasSelectedBinding(pair.Node, model, ct))
                    .ToDictionary(pair => pair.Node, pair => pair.Item);
                if (sites.Count > 0)
                {
                    var missing = sites.Where(pair => pair.Value.ExternAlias is { } alias && !IsExternAliasInScope(pair.Key, alias))
                        .Select(pair => pair.Value.ExternAlias!).ToArray();
                    var qualified = root.ReplaceNodes(sites.Keys, (original, rewritten) => Qualify(rewritten,
                        CreateQualifiedDestination(sites[original].ExternAlias), sites[original].ExpressionName));
                    rewrites.Add((id, DeclareExternAliases(qualified, missing)));
                }
            }
            foreach (var (id, root) in rewrites)
                solution = solution.WithDocumentSyntaxRoot(id, root);
            return solution;
        }

        private async Task<Solution> RepairCarriedOperandBindingsAsync(Solution solution, DocumentId destination, CancellationToken ct)
        {
            var document = solution.GetDocument(destination)
                ?? throw InvalidOperationErrors.Internal("The projected destination document is unavailable.");
            var (root, model) = await GetDocumentBindingAsync(document, ct).ConfigureAwait(false);
            var parts = GetBindings(destination, destination).ImportOperands.SelectMany(operand => operand.Parts);
            var rewrites = MarkedNodes(root, parts, part => part.Annotation)
                .Where(pair => ReadBinding(model, pair.Node, ct) is not ITypeSymbol symbol ||
                    TypeIdentity(symbol, projected: true) != pair.Item.Binding)
                .ToDictionary(pair => (NameSyntax)pair.Node, pair => pair.Item.Qualifier);
            if (rewrites.Count == 0)
                return solution;
            root = root.ReplaceNodes(rewrites.Keys, (original, rewritten) =>
                rewritten.CopyAnnotationsTo(QualifyName(rewritten, rewrites[original])));
            return solution.WithDocumentSyntaxRoot(destination, root);
        }

        private UsingDirectiveSyntax CreateDestinationImport(CompilationUnitSyntax root) =>
            SyntaxFactory.UsingDirective(ReceivingNamespaceFactory.CreateName(destinationNamespace))
                .WithUsingKeyword(SyntaxFactory.Token(SyntaxKind.UsingKeyword).WithTrailingTrivia(SyntaxFactory.Space))
                .WithTrailingTrivia(DocumentEndOfLine(root));

        private static SyntaxTrivia DocumentEndOfLine(CompilationUnitSyntax root)
        {
            var endOfLine = root.DescendantTrivia().FirstOrDefault(trivia => trivia.IsKind(SyntaxKind.EndOfLineTrivia));
            return endOfLine.RawKind == 0 ? SyntaxFactory.LineFeed : endOfLine;
        }

        /// <summary>
        /// A short reference that reaches the old namespace only through another file's global
        /// extern-qualified import cannot be qualified in its own file, which lacks the extern
        /// alias. While that import must stay for the old namespace's remaining types, add the
        /// destination beside it, as a global import of the same reference alias.
        /// </summary>
        private async Task<Solution> AddOwnerDestinationImportsAsync(
            Solution solution, IReadOnlyList<DocumentId> relevant, IReadOnlySet<SyntaxAnnotation> owners,
            DocumentId destination, CancellationToken ct)
        {
            foreach (var owner in owners)
            {
                if (await CountUnresolvedOwnedSitesAsync(solution, relevant, owner, destination, ct).ConfigureAwait(false) == 0)
                    continue;
                (DocumentId Id, UsingDirectiveSyntax Directive, string Alias)? found = null;
                foreach (var id in relevant)
                {
                    if (solution.GetDocument(id) is not { } candidate)
                        continue;
                    var candidateRoot = await GetRootAsync(candidate, ct).ConfigureAwait(false);
                    foreach (var (item, node) in MarkedNodes(candidateRoot, GetBindings(id, destination).OldImports
                        .Where(import => import.Annotation == owner), import => import.Annotation))
                    {
                        if (item.ExternAlias is { } alias)
                            found = (id, (UsingDirectiveSyntax)node, alias);
                    }
                }

                // A global import in a linked file also reaches the other project; leave such a
                // site unresolved so the final binding check refuses the preview.
                if (found is not { } ownerImport || solution.GetDocument(ownerImport.Id) is not { FilePath: { } path } document ||
                    solution.GetDocumentIdsWithFilePath(path).Length > 1)
                {
                    continue;
                }
                var root = await GetRootAsync(document, ct).ConfigureAwait(false);
                var index = root.Usings.IndexOf(ownerImport.Directive);
                var import = SyntaxFactory.UsingDirective(CreateQualifiedDestination(ownerImport.Alias))
                    .WithGlobalKeyword(SyntaxFactory.Token(SyntaxKind.GlobalKeyword).WithTrailingTrivia(SyntaxFactory.Space))
                    .WithUsingKeyword(SyntaxFactory.Token(SyntaxKind.UsingKeyword).WithTrailingTrivia(SyntaxFactory.Space))
                    .WithTrailingTrivia(DocumentEndOfLine(root));
                if (index < 0 || root.Usings.Any(existing => existing.IsEquivalentTo(import)))
                    continue;
                var trial = solution.WithDocumentSyntaxRoot(ownerImport.Id, root.WithUsings(root.Usings.Insert(index + 1, import)));
                var (trialRoot, trialModel) = await GetDocumentBindingAsync(
                    trial.GetDocument(ownerImport.Id)!, ct).ConfigureAwait(false);
                if (!IsDestinationNamespace(trialModel.GetSymbolInfo(trialRoot.Usings[index + 1].NamespaceOrType, ct).Symbol) ||
                    await CountUnresolvedOwnedSitesAsync(trial, relevant, owner, destination, ct).ConfigureAwait(false) > 0)
                {
                    continue;
                }
                var changesUnrelated = false;
                foreach (var id in document.Project.DocumentIds)
                {
                    if (await ChangesUnrelatedBindingAsync(solution, trial, id, destination, ct).ConfigureAwait(false))
                    {
                        changesUnrelated = true;
                        break;
                    }
                }
                if (!changesUnrelated)
                    solution = trial;
            }
            return solution;
        }

        private async Task<int> CountUnresolvedOwnedSitesAsync(
            Solution solution, IEnumerable<DocumentId> relevant, SyntaxAnnotation owner, DocumentId destination, CancellationToken ct)
        {
            var count = 0;
            foreach (var id in relevant)
            {
                if (solution.GetDocument(id) is not { } document)
                    continue;
                var (root, model) = await GetDocumentBindingAsync(document, ct).ConfigureAwait(false);
                count += MarkedNodes(root, GetBindings(id, destination).References.Where(reference => reference.ImportOwner == owner),
                    reference => reference.Annotation).Count(pair => !HasSelectedBinding(pair.Node, model, ct));
            }
            return count;
        }


        private static SyntaxNode Qualify(SyntaxNode node, NameSyntax prefix, bool expressionName)
        {
            SyntaxNode replacement = node switch
            {
                // A bare `global` prefix has no member-access form; it stays an alias-qualified name.
                SimpleNameSyntax shortName when expressionName && prefix is not IdentifierNameSyntax => SyntaxFactory.MemberAccessExpression(
                    SyntaxKind.SimpleMemberAccessExpression, SyntaxFactory.ParseExpression(prefix.ToString()),
                    shortName.WithoutLeadingTrivia().WithoutAnnotations(AnnotationKind)),
                NameSyntax name => QualifyName(name, prefix),
                MemberAccessExpressionSyntax member => member.WithExpression(member.Expression.CopyAnnotationsTo(
                    WithQualifierTrivia(SyntaxFactory.ParseExpression(prefix.ToString()), member.Expression))),
                AttributeSyntax attribute => attribute.WithName(QualifyName(attribute.Name, prefix)),
                TypeCrefSyntax cref when cref.Type is NameSyntax name => cref.WithType(QualifyName(name, prefix)),
                QualifiedCrefSyntax cref => cref.WithContainer(WithQualifierTrivia(prefix, cref.Container)),
                NameMemberCrefSyntax cref => SyntaxFactory.QualifiedCref(prefix, cref.WithoutLeadingTrivia().WithoutAnnotations(AnnotationKind)),
                _ => throw InvalidOperationErrors.Internal("The selected consumer reference cannot be qualified."),
            };
            return node.CopyAnnotationsTo(replacement.WithTriviaFrom(node).WithoutAnnotations(AnnotationKind));
        }

        private static NameSyntax QualifyName(NameSyntax name, NameSyntax destinationPrefix)
        {
            var right = RightmostName(name);
            var qualifier = destinationPrefix;
            var separator = default(SyntaxToken);
            switch (name)
            {
                case QualifiedNameSyntax qualified:
                    // The replaced qualifier may itself be a tracked outer type.
                    qualifier = qualified.Left.CopyAnnotationsTo(WithQualifierTrivia(qualifier, qualified.Left));
                    separator = qualified.DotToken;
                    break;
                case AliasQualifiedNameSyntax alias:
                    qualifier = WithQualifierTrivia(qualifier, alias.Alias);
                    separator = alias.ColonColonToken;
                    break;
                case SimpleNameSyntax:
                    right = right.WithoutLeadingTrivia().WithoutAnnotations(AnnotationKind);
                    break;
            }

            if (destinationPrefix is IdentifierNameSyntax)
            {
                var colon = SyntaxFactory.Token(SyntaxKind.ColonColonToken).WithTriviaFrom(separator);
                return SyntaxFactory.AliasQualifiedName((IdentifierNameSyntax)qualifier, colon, right).WithTriviaFrom(name);
            }
            var dot = SyntaxFactory.Token(SyntaxKind.DotToken).WithTriviaFrom(separator);
            return SyntaxFactory.QualifiedName(qualifier, dot, right).WithTriviaFrom(name);
        }

        private static T WithQualifierTrivia<T>(T replacement, SyntaxNode original) where T : SyntaxNode
        {
            // Tokens that cease to exist can carry comments between namespace segments or
            // around the alias operator. Keep that trivia in order before the original separator.
            var inner = original.DescendantTrivia().Where(trivia => original.Span.Contains(trivia.Span));
            return replacement.WithLeadingTrivia(original.GetLeadingTrivia())
                .WithTrailingTrivia(SyntaxFactory.TriviaList(inner).AddRange(original.GetTrailingTrivia()));
        }

        private static SimpleNameSyntax RightmostName(NameSyntax name) => name switch
        {
            QualifiedNameSyntax qualified => qualified.Right,
            AliasQualifiedNameSyntax alias => alias.Name,
            SimpleNameSyntax simple => simple,
            _ => throw InvalidOperationErrors.Internal("The selected qualified type has no simple name."),
        };

        /// <summary>
        /// Restores the bindings of the moved declaration that the projection broke. Breakage is a
        /// captured lookup that no longer binds its original symbol, or a compile error the original
        /// declaration did not have. Each enclosing namespace of the old one is trial-imported, nearest
        /// first, and kept only when it binds that namespace, reduces the breakage and changes no other
        /// binding. A destination member outranks an import, so type names still bound elsewhere are then
        /// qualified with their original container. Anything still broken refuses.
        /// </summary>
        private async Task<(Solution Solution, bool Broken)> RepairMovedDeclarationAsync(
            Solution solution, DocumentId destinationId, CancellationToken ct)
        {
            var breakage = await MovedDeclarationBreakageAsync(solution, destinationId, ct).ConfigureAwait(false);
            if (breakage == 0)
                return (solution, false);

            var current = solution;
            for (var length = _sourceNamespace.Length; length > 0 && breakage > 0; length--)
            {
                var name = string.Join(".", _sourceNamespace.Take(length));
                var (root, model) = await GetDocumentBindingAsync(
                    current.GetDocument(destinationId) ?? throw InvalidOperationErrors.Internal("The moved declaration document is unavailable."),
                    ct).ConfigureAwait(false);
                if (NamespaceMemberClassifier.FindNamespaceSymbol(model.Compilation.GlobalNamespace, _sourceNamespace.Take(length)) is null)
                    continue;

                // One marker per trial: an import kept from an earlier iteration is still in the root.
                var marker = new SyntaxAnnotation();
                var unformatted = current.WithDocumentSyntaxRoot(
                    destinationId, AddSiblingImport(root, name, destinationId == sourceDocument.Id, marker));
                var formatted = await Formatter.FormatAsync(
                    unformatted.GetDocument(destinationId) ?? throw InvalidOperationErrors.Internal("The moved declaration trial document is unavailable."),
                    marker, options: null, cancellationToken: ct).ConfigureAwait(false);
                var trial = formatted.Project.Solution;
                var (trialBoundRoot, trialModel) = await GetDocumentBindingAsync(formatted, ct).ConfigureAwait(false);
                var added = trialBoundRoot.GetAnnotatedNodes(marker).OfType<UsingDirectiveSyntax>().Single();
                if (trialModel.GetSymbolInfo(added.NamespaceOrType, ct).Symbol is not INamespaceSymbol bound ||
                    NamespaceNameIdentity.Of(bound) != name)
                {
                    continue;
                }

                var trialBreakage = await MovedDeclarationBreakageAsync(trial, destinationId, ct).ConfigureAwait(false);
                if (trialBreakage >= breakage ||
                    await ChangesUnrelatedBindingAsync(current, trial, destinationId, destinationId, ct).ConfigureAwait(false))
                {
                    continue;
                }
                current = trial;
                breakage = trialBreakage;
            }

            if (breakage > 0)
            {
                var qualified = await QualifyReboundTypeNamesAsync(current, destinationId, ct).ConfigureAwait(false);
                var qualifiedBreakage = await MovedDeclarationBreakageAsync(qualified, destinationId, ct).ConfigureAwait(false);
                if (qualifiedBreakage < breakage &&
                    !await ChangesUnrelatedBindingAsync(current, qualified, destinationId, destinationId, ct).ConfigureAwait(false))
                {
                    current = qualified;
                    breakage = qualifiedBreakage;
                }
            }

            // Still broken: the service refuses after the collision check, so a same-name collision wins.
            return (current, breakage > 0);
        }

        private async Task<Solution> QualifyReboundTypeNamesAsync(Solution solution, DocumentId destinationId, CancellationToken ct)
        {
            var document = solution.GetDocument(destinationId)
                ?? throw InvalidOperationErrors.Internal("The moved declaration document is unavailable.");
            var (root, model) = await GetDocumentBindingAsync(document, ct).ConfigureAwait(false);
            var declaration = root.GetAnnotatedNodes(Declaration).SingleOrDefault()
                ?? throw InvalidOperationErrors.Internal("The projected moved declaration could not be located.");
            var lookups = GetBindings(destinationId, destinationId).Lookups.Where(lookup => lookup.TypeName is not null);
            // Only the type's own definition counts: a generic name whose argument rebound keeps its spelling.
            var sites = MarkedNodes(root, lookups, lookup => lookup.Annotation)
                .Where(pair => CanQualify(pair.Node) && pair.Node.AncestorsAndSelf().Contains(declaration) &&
                    !(ReadBinding(model, pair.Node, ct) is { } symbol &&
                        TypeDenotedBy(pair.Node, symbol) is { } type &&
                        TypeIdentity(type.OriginalDefinition, projected: true) == pair.Item.TypeName!.Definition))
                .ToDictionary(pair => pair.Node, pair => pair.Item.TypeName!.Container);
            if (sites.Count == 0)
                return solution;
            return solution.WithDocumentSyntaxRoot(destinationId, root.ReplaceNodes(sites.Keys, (original, rewritten) =>
                Qualify(rewritten, SyntaxFactory.ParseName(sites[original]), IsExpressionName(original))));
        }

        private async Task<int> MovedDeclarationBreakageAsync(Solution solution, DocumentId destinationId, CancellationToken ct)
        {
            var document = solution.GetDocument(destinationId)
                ?? throw InvalidOperationErrors.Internal("The moved declaration document is unavailable.");
            var (root, model) = await GetDocumentBindingAsync(document, ct).ConfigureAwait(false);
            var declaration = root.GetAnnotatedNodes(Declaration).SingleOrDefault()
                ?? throw InvalidOperationErrors.Internal("The projected moved declaration could not be located.");
            var data = GetBindings(destinationId, destinationId);
            var unresolved = MarkedNodes(root, data.Lookups, lookup => lookup.Annotation)
                .Count(pair => pair.Node.AncestorsAndSelf().Contains(declaration) &&
                    !HasOriginalLookup(pair.Item, pair.Node, model, ct));
            var baseline = await OriginalDeclarationErrorIdsAsync(ct).ConfigureAwait(false);
            var extraErrors = ExtraErrorIds(ErrorIds(model, declaration.Span, ct), baseline).Count;
            return unresolved + extraErrors;
        }

        private async Task<List<string>> OriginalDeclarationErrorIdsAsync(CancellationToken ct)
        {
            var model = await sourceDocument.GetSemanticModelAsync(ct).ConfigureAwait(false)
                ?? throw InvalidOperationErrors.Internal("Semantic model could not be created for the source document.");
            var ids = new List<string>();
            foreach (var reference in selectedType.DeclaringSyntaxReferences)
            {
                if (!string.Equals(reference.SyntaxTree.FilePath, sourceDocument.FilePath, StringComparison.OrdinalIgnoreCase))
                    continue;
                ids.AddRange(ErrorIds(model, reference.GetSyntax(ct).Span, ct));
            }
            return ids;
        }

        private static List<string> ErrorIds(SemanticModel model, TextSpan span, CancellationToken ct) =>
            model.GetDiagnostics(span, ct).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                .Select(diagnostic => diagnostic.Id).ToList();

        private static List<string> ExtraErrorIds(IEnumerable<string> ids, IEnumerable<string> baseline)
        {
            var remaining = baseline.GroupBy(id => id).ToDictionary(group => group.Key, group => group.Count());
            var extra = new List<string>();
            foreach (var id in ids)
            {
                if (remaining.TryGetValue(id, out var count) && count > 0)
                    remaining[id] = count - 1;
                else
                    extra.Add(id);
            }
            return extra;
        }

        /// <summary>
        /// Adds <c>using name;</c> where the moved declaration sees it: the compilation unit for a new
        /// file, or the moved declaration's own namespace block when it shares the source file.
        /// </summary>
        private CompilationUnitSyntax AddSiblingImport(
            CompilationUnitSyntax root, string name, bool sameFile, SyntaxAnnotation marker)
        {
            var import = SyntaxFactory.UsingDirective(ReceivingNamespaceFactory.CreateName(name))
                .WithUsingKeyword(SyntaxFactory.Token(SyntaxKind.UsingKeyword).WithTrailingTrivia(SyntaxFactory.Space))
                .WithTrailingTrivia(DocumentEndOfLine(root))
                .WithAdditionalAnnotations(marker);
            if (!sameFile)
                return root.WithUsings(root.Usings.Add(import));

            var declaration = root.GetAnnotatedNodes(Declaration).SingleOrDefault()
                ?? throw InvalidOperationErrors.Internal("The projected moved declaration could not be located.");
            var block = declaration.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault()
                ?? throw InvalidOperationErrors.Internal("The moved declaration has no namespace block in its file.");
            return root.ReplaceNode(block, block.WithUsings(block.Usings.Add(import)));
        }

        private async Task<bool> ChangesUnrelatedBindingAsync(
            Solution before, Solution after, DocumentId id, DocumentId destination, CancellationToken ct)
        {
            if (before.GetDocument(id) is not { } previous || after.GetDocument(id) is not { } next ||
                (id != destination && !_documents.ContainsKey(id)))
            {
                return false;
            }
            var (previousRoot, previousModel) = await GetDocumentBindingAsync(previous, ct).ConfigureAwait(false);
            var (nextRoot, nextModel) = await GetDocumentBindingAsync(next, ct).ConfigureAwait(false);
            var lookups = GetBindings(id, destination).Lookups;
            var previousByAnnotation = MarkedNodes(previousRoot, lookups, item => item.Annotation).ToLookup(pair => pair.Item.Annotation);
            foreach (var (lookup, node) in MarkedNodes(nextRoot, lookups, item => item.Annotation))
            {
                if (HasOriginalLookup(lookup, node, nextModel, ct))
                    continue;
                if (previousByAnnotation[lookup.Annotation].Any(pair => HasOriginalLookup(lookup, pair.Node, previousModel, ct)))
                {
                    return true;
                }
            }
            return false;
        }

        private async Task<Solution> ReconcileLinkedConsumersAsync(Solution projection, DocumentId destination, CancellationToken ct)
        {
            var groups = Solution.Projects.SelectMany(project => project.Documents)
                .Where(document => document.FilePath is not null)
                .GroupBy(document => document.FilePath!, FileSystemPath.Comparer)
                .Where(group => group.Count() > 1);
            foreach (var group in groups)
            {
                var originalDocuments = group.ToArray();
                var originalText = await originalDocuments[0].GetTextAsync(ct).ConfigureAwait(false);
                var changesByDocument = new Dictionary<DocumentId, IReadOnlyList<TextChange>>();
                var sharedEdits = new HashSet<TextChange>();
                foreach (var original in originalDocuments)
                {
                    if (projection.GetDocument(original.Id) is not { } updated)
                        throw LinkedBindingConflict();
                    var oldTree = await original.GetSyntaxTreeAsync(ct).ConfigureAwait(false);
                    var projectedTree = await updated.GetSyntaxTreeAsync(ct).ConfigureAwait(false);
                    if (projectedTree is null || oldTree is null)
                        continue;
                    var changes = projectedTree.GetChanges(oldTree);
                    changesByDocument.Add(updated.Id, changes.ToArray());
                    foreach (var change in changes)
                    {
                        if (sharedEdits.Contains(change))
                            continue;
                        if (sharedEdits.Any(existing => existing.Span.IntersectsWith(change.Span)))
                            throw LinkedBindingConflict();
                        sharedEdits.Add(change);
                    }
                }
                if (sharedEdits.Count == 0)
                    continue;

                var orderedEdits = sharedEdits.OrderBy(change => change.Span.Start).ToArray();
                var mergedText = originalText.WithChanges(orderedEdits);
                foreach (var original in originalDocuments)
                {
                    if (!changesByDocument.TryGetValue(original.Id, out var localEdits))
                        continue;
                    var updated = projection.GetDocument(original.Id)!;
                    var activeText = await updated.GetTextAsync(ct).ConfigureAwait(false);
                    if (activeText.ContentEquals(mergedText))
                        continue;

                    // Coordinates of the extra, nonoverlapping edits in this view's current text.
                    var extras = orderedEdits.Except(localEdits).Select(change => new TextChange(
                        TextSpan.FromBounds(Translate(change.Span.Start, localEdits, asEnd: true),
                            Translate(change.Span.End, localEdits, asEnd: true)), change.NewText ?? "")).ToArray();
                    var candidate = updated.WithText(mergedText);
                    var oldRoot = await GetRootAsync(updated, ct).ConfigureAwait(false);
                    var newRoot = await GetRootAsync(candidate, ct).ConfigureAwait(false);
                    var bySpan = newRoot.DescendantNodes(descendIntoTrivia: true).ToLookup(node => node.Span);
                    var markers = new Dictionary<SyntaxNode, List<SyntaxAnnotation>>();
                    foreach (var node in oldRoot.GetAnnotatedNodes(AnnotationKind))
                    {
                        var span = TextSpan.FromBounds(Translate(node.SpanStart, extras, asEnd: false),
                            Translate(node.Span.End, extras, asEnd: true));
                        var matches = bySpan[span];
                        var match = matches.FirstOrDefault(item => item.RawKind == node.RawKind)
                            ?? matches.FirstOrDefault(item => IsBindingNode(node) && IsBindingNode(item));
                        if (match is null)
                            throw LinkedBindingConflict();
                        if (!markers.TryGetValue(match, out var annotations))
                            markers.Add(match, annotations = []);
                        annotations.AddRange(node.GetAnnotations(AnnotationKind));
                    }

                    newRoot = newRoot.ReplaceNodes(markers.Keys, (originalNode, rewritten) =>
                        rewritten.WithAdditionalAnnotations(markers[originalNode]));
                    var proposed = candidate.WithSyntaxRoot(newRoot).Project.Solution;
                    if (await ChangesUnrelatedBindingAsync(projection, proposed, original.Id, destination, ct).ConfigureAwait(false))
                        throw LinkedBindingConflict();
                    projection = proposed;
                }
            }
            return projection;
        }

        private static int Translate(int position, IEnumerable<TextChange> changes, bool asEnd)
        {
            var delta = 0;
            foreach (var change in changes)
            {
                if (change.Span.End < position || change.Span.End == position && (!asEnd || !change.Span.IsEmpty))
                    delta += (change.NewText?.Length ?? 0) - change.Span.Length;
                else if (change.Span.Start < position)
                    return change.Span.Start + delta + (asEnd ? change.NewText?.Length ?? 0 : 0);
            }
            return position + delta;
        }

        private static PublicInvalidOperationException LinkedBindingConflict() =>
            new("The namespace change could not preserve every binding in a linked consumer file.");

        private static PublicInvalidOperationException BindingConflict() =>
            new("The namespace change could not preserve every consumer binding. Choose another destination namespace.");

        private static bool IsBindingNode(SyntaxNode node) =>
            IsLookup(node) || ImplicitBindingReader.IsImplicitBindingNode(node);

        private static bool IsLookup(SyntaxNode node) => node switch
        {
            // The full name binds its rightmost type or member in the complete context.
            SimpleNameSyntax simple when simple.Parent is QualifiedNameSyntax qualified && qualified.Right == simple => false,
            SimpleNameSyntax simple when simple.Parent is AliasQualifiedNameSyntax alias && (alias.Name == simple || alias.Alias == simple) => false,
            SimpleNameSyntax simple when simple.Parent is MemberAccessExpressionSyntax member && member.Name == simple => false,
            SimpleNameSyntax simple when simple.Parent is NameMemberCrefSyntax cref && cref.Name == simple => false,
            SimpleNameSyntax simple when simple.Parent is AttributeSyntax attribute && attribute.Name == simple => false,
            TypeSyntax type when type.Parent is AttributeSyntax attribute && attribute.Name == type => false,
            TypeSyntax type when type.Parent is TypeCrefSyntax => false,
            MemberCrefSyntax member when member.Parent is QualifiedCrefSyntax => false,
            NameSyntax name when name.Parent is BaseNamespaceDeclarationSyntax => false,
            TypeSyntax or MemberAccessExpressionSyntax or MemberBindingExpressionSyntax or InvocationExpressionSyntax or
                AttributeSyntax or ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax or CrefSyntax => true,
            _ => false,
        };

        private static ISymbol? ReadBinding(SemanticModel model, SyntaxNode node, CancellationToken ct)
        {
            var symbol = model.GetSymbolInfo(node, ct).Symbol;
            return symbol ?? (node is TupleTypeSyntax or ArrayTypeSyntax or NullableTypeSyntax
                ? model.GetTypeInfo(node, ct).Type
                : null);
        }

        private static ITypeSymbol? TypeDenotedBy(SyntaxNode node, ISymbol symbol) => symbol switch
        {
            ITypeSymbol type => type,
            IMethodSymbol { MethodKind: MethodKind.Constructor } constructor when node is AttributeSyntax
                => constructor.ContainingType,
            _ => null,
        };

        private static bool CanQualify(SyntaxNode node) => node is NameSyntax or MemberAccessExpressionSyntax or AttributeSyntax or
            TypeCrefSyntax or NameMemberCrefSyntax or QualifiedCrefSyntax { Member: NameMemberCrefSyntax { Parameters: null } };

        private static bool IsExpressionName(SyntaxNode node) =>
            node is SimpleNameSyntax && (node.Parent is ArgumentSyntax ||
                node.Parent is MemberAccessExpressionSyntax member && member.Expression == node);

        private static bool IsShortReference(SyntaxNode node) => node switch
        {
            SimpleNameSyntax or NameMemberCrefSyntax { Name: SimpleNameSyntax } or TypeCrefSyntax { Type: SimpleNameSyntax } or
                AttributeSyntax { Name: SimpleNameSyntax } => !node.Ancestors().Any(ancestor => ancestor is UsingDirectiveSyntax),
            _ => false,
        };


        private (string Alias, UsingDirectiveSyntax Directive)? FindExternImport(SyntaxNode node, SemanticModel model, CancellationToken ct)
        {
            foreach (var scope in model.GetImportScopes(node.SpanStart, ct))
            {
                foreach (var import in scope.Imports)
                {
                    if (import.NamespaceOrType is not INamespaceSymbol target || !IsOldNamespace(target) ||
                        import.DeclaringSyntaxReference?.GetSyntax(ct).FirstAncestorOrSelf<UsingDirectiveSyntax>() is not { } directive)
                    {
                        continue;
                    }
                    var usingModel = model.Compilation.GetSemanticModel(directive.SyntaxTree);
                    if (ExternQualifier(directive.NamespaceOrType, usingModel, ct) is { } qualifier)
                        return (qualifier, directive);
                }
            }
            return null;
        }

        private SyntaxAnnotation ImportMarker(DocumentId document, UsingDirectiveSyntax directive)
        {
            if (!_importMarkers.TryGetValue((document, directive.Span), out var marker))
                _importMarkers.Add((document, directive.Span), marker = new SyntaxAnnotation(AnnotationKind));
            return marker;
        }

        /// <summary>
        /// Adds the <c>extern alias</c> directives an edited file needs for its new qualifiers: a
        /// reference reached through another file's global using alias has no directive of its own.
        /// Where a directive cannot work (a linked file whose other project lacks the alias, or a
        /// name already taken by a using alias) the final binding check refuses the preview.
        /// </summary>
        private static CompilationUnitSyntax DeclareExternAliases(CompilationUnitSyntax root, IEnumerable<string> aliases)
        {
            var endOfLine = DocumentEndOfLine(root);
            foreach (var alias in aliases.Distinct(StringComparer.Ordinal))
            {
                var directive = SyntaxFactory.ExternAliasDirective(alias)
                    .WithExternKeyword(SyntaxFactory.Token(SyntaxKind.ExternKeyword).WithTrailingTrivia(SyntaxFactory.Space))
                    .WithAliasKeyword(SyntaxFactory.Token(SyntaxKind.AliasKeyword).WithTrailingTrivia(SyntaxFactory.Space))
                    .WithTrailingTrivia(endOfLine);
                if (root.Externs.Count == 0)
                {
                    // The file header and file-wide directives stay above the new first directive.
                    var prelude = MovedDeclarationFileWriter.GetFilePrelude(root);
                    var first = root.GetFirstToken();
                    root = root.ReplaceToken(first, first.WithLeadingTrivia(first.LeadingTrivia.Skip(prelude.Count)));
                    directive = directive.WithLeadingTrivia(prelude);
                }
                root = root.AddExterns(directive);
            }
            return root;
        }

        private static bool IsExternAliasInScope(SyntaxNode node, string alias) =>
            node.Ancestors().Any(scope => (scope switch
            {
                CompilationUnitSyntax unit => unit.Externs,
                BaseNamespaceDeclarationSyntax declaration => declaration.Externs,
                _ => default,
            }).Any(directive => directive.Identifier.ValueText == alias));

        private static string? ExternQualifier(SyntaxNode node, SemanticModel model, CancellationToken ct)
        {
            var seenAliases = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            while (true)
            {
                var left = LeftmostName(node);
                if (left is not IdentifierNameSyntax name ||
                    model.GetAliasInfo(name, ct) is not { } alias || !seenAliases.Add(alias))
                {
                    return null;
                }

                var declaration = alias.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(ct);
                if (declaration is ExternAliasDirectiveSyntax)
                    return name.Identifier.Text;
                if (declaration?.FirstAncestorOrSelf<UsingDirectiveSyntax>() is not { } usingDirective)
                    return null;

                model = model.Compilation.GetSemanticModel(usingDirective.SyntaxTree);
                node = usingDirective.NamespaceOrType;
            }
        }

        private static SyntaxNode LeftmostName(SyntaxNode node) => node switch
        {
            QualifiedNameSyntax qualified => LeftmostName(qualified.Left),
            MemberAccessExpressionSyntax member => LeftmostName(member.Expression),
            AttributeSyntax attribute => LeftmostName(attribute.Name),
            TypeCrefSyntax cref => LeftmostName(cref.Type),
            NameMemberCrefSyntax cref => LeftmostName(cref.Name),
            QualifiedCrefSyntax cref => LeftmostName(cref.Container),
            AliasQualifiedNameSyntax alias => alias.Alias,
            _ => node,
        };

        private bool IsSelected(ITypeSymbol? symbol, bool projected)
        {
            if (symbol is not INamedTypeSymbol { TypeKind: not TypeKind.Error } named)
                return false;
            var definition = named.OriginalDefinition;
            return definition.Name == selectedType.Name && definition.Arity == selectedType.Arity &&
                definition.ContainingType is null && Equals(definition.ContainingAssembly?.Identity, selectedType.ContainingAssembly.Identity) &&
                NamespaceNameIdentity.Of(definition.ContainingNamespace) == (projected
                    ? NamespaceNameIdentity.Of(destinationNamespace)
                    : NamespaceNameIdentity.Of(selectedType.ContainingNamespace)) &&
                definition.DeclaringSyntaxReferences.Any(reference => FileSystemPath.Comparer.Equals(
                    reference.SyntaxTree.FilePath, projected ? _destinationPath : sourceDocument.FilePath));
        }

        // Syntactic pre-filter for the semantic capture. A reference to the moved type spells its
        // name (or attribute short name) or reaches it through an import that names the old
        // namespace; an alias declared elsewhere is global and captures its whole project.
        private bool MaySpellReference(SyntaxNode root)
        {
            const string attributeSuffix = "Attribute";
            var name = selectedType.Name;
            var shortName = name.Length > attributeSuffix.Length && name.EndsWith(attributeSuffix, StringComparison.Ordinal)
                ? name[..^attributeSuffix.Length]
                : null;
            var lastSegment = _sourceNamespace[^1];
            return root.DescendantTokens(descendIntoTrivia: true).Any(token => token.IsKind(SyntaxKind.IdentifierToken) &&
                (token.ValueText == name || token.ValueText == shortName || token.ValueText == lastSegment));
        }

        private bool IsOldNamespace(INamespaceSymbol symbol)
        {
            var assembly = symbol.ConstituentNamespaces.FirstOrDefault(part =>
                Equals(part.ContainingAssembly?.Identity, selectedType.ContainingAssembly.Identity))?.ContainingAssembly;
            if (assembly is null)
                return false;
            var original = NamespaceMemberClassifier.FindNamespaceSymbol(assembly.GlobalNamespace, _sourceNamespace);
            return original is not null && symbol.ConstituentNamespaces.Any(part =>
                SymbolEqualityComparer.Default.Equals(part, original));
        }

        private static HashSet<AssemblyIdentity> NamespaceContributors(INamespaceSymbol symbol) =>
            symbol.ConstituentNamespaces.Select(part => part.ContainingAssembly?.Identity).OfType<AssemblyIdentity>().ToHashSet();

        // Keys describe compiler symbols, including the mapped declaration within a constructed
        // type, reduced extension method, overload signature or type owned by the moved declaration.
        private string? BindingIdentity(ISymbol symbol, bool projected) => symbol switch
        {
            ITypeSymbol type => TypeIdentity(type, projected),
            IMethodSymbol method => MethodIdentity(method, projected),
            IPropertySymbol property => $"{TypeIdentity(property.ContainingType, projected)}.property {property.MetadataName}(" +
                string.Join(",", property.Parameters.Select(parameter => ParameterIdentity(parameter, projected))) +
                $"):{TypeIdentity(property.Type, projected)}",
            IFieldSymbol field => $"{TypeIdentity(field.ContainingType, projected)}.field {field.MetadataName}:{TypeIdentity(field.Type, projected)}",
            IEventSymbol @event => $"{TypeIdentity(@event.ContainingType, projected)}.event {@event.MetadataName}:{TypeIdentity(@event.Type, projected)}",
            ILocalSymbol local => $"local {local.Name}:{TypeIdentity(local.Type, projected)}",
            IParameterSymbol parameter => $"parameter {parameter.Name}:{ParameterIdentity(parameter, projected)}",
            _ => null,
        };

        private string MethodIdentity(IMethodSymbol method, bool projected)
        {
            var definition = (method.ReducedFrom ?? method).OriginalDefinition;
            var owner = definition.ContainingType is { } type ? TypeIdentity(type, projected) : "";
            var parameters = string.Join(",", definition.Parameters.Select(parameter => ParameterIdentity(parameter, projected)));
            var arguments = string.Join(",", method.TypeArguments.Select(argument => TypeIdentity(argument, projected)));
            return $"{owner}.method {definition.MetadataName}\x60{definition.Arity}({parameters})<{arguments}>:" +
                $"{TypeIdentity(method.ContainingType, projected)}:{TypeIdentity(method.ReturnType, projected)}";
        }

        private string ParameterIdentity(IParameterSymbol parameter, bool projected) =>
            $"{parameter.RefKind} {TypeIdentity(parameter.Type, projected)}";

        private string TypeIdentity(ITypeSymbol? symbol, bool projected) => symbol switch
        {
            null => "",
            IArrayTypeSymbol array => $"{TypeIdentity(array.ElementType, projected)}[{array.Rank}]",
            IPointerTypeSymbol pointer => $"{TypeIdentity(pointer.PointedAtType, projected)}*",
            IFunctionPointerTypeSymbol pointer => MethodIdentity(pointer.Signature, projected),
            ITypeParameterSymbol parameter => $"{parameter.TypeParameterKind}#{parameter.Ordinal}",
            INamedTypeSymbol named => NamedTypeIdentity(named, projected),
            _ => symbol.TypeKind.ToString(),
        };

        private string NamedTypeIdentity(INamedTypeSymbol symbol, bool projected)
        {
            // An anonymous type is declared in the moved file, so its source path changes on relocation.
            // Its shape identifies it instead.
            if (symbol.IsAnonymousType)
            {
                return "anonymous{" + string.Join(",", symbol.GetMembers().OfType<IPropertySymbol>()
                    .Select(property => property.Name + ":" + TypeIdentity(property.Type, projected))) + "}";
            }
            var definition = symbol.OriginalDefinition;
            // An extension block has a generated name; its receiver type identifies it.
            if (definition.IsExtension)
            {
                return TypeIdentity(definition.ContainingType, projected) +
                    ".extension(" + TypeIdentity(definition.ExtensionParameter?.Type, projected) + ")";
            }
            var key = IsSelected(definition, projected) ? "<selected>" : definition.MetadataName;
            if (definition.ContainingType is not null)
                key = $"{TypeIdentity(symbol.ContainingType, projected)}.{key}";
            else if (key != "<selected>")
            {
                var source = string.Join("|", definition.Locations.Where(location => location.IsInSource)
                    .Select(location => location.SourceTree?.FilePath).Distinct(FileSystemPath.Comparer));
                key = $"[{definition.ContainingAssembly?.Identity}|{source}] {NamespaceNameIdentity.Of(definition.ContainingNamespace)}.{key}";
            }
            return symbol.Arity == 0 || symbol.IsUnboundGenericType ? key :
                key + "<" + string.Join(",", symbol.TypeArguments.Select(argument => TypeIdentity(argument, projected))) + ">";
        }
    }
}
