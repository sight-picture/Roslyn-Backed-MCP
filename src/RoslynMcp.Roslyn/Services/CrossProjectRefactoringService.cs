using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Text;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Contracts;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Roslyn.Services;

public sealed class CrossProjectRefactoringService : ICrossProjectRefactoringService
{
    private const string TypeResolutionCorrection =
        "The selected type could not be resolved. Select a declaration from the loaded source document and retry.";

    private const string InterfaceFileCollisionCorrection =
        "Target interface file already exists. Choose a different interface name or resolve the destination collision before previewing again.";

    private readonly IWorkspaceManager _workspace;
    private readonly SanctionedPathValidator _validatePath;
    private readonly IPreviewStore _previewStore;
    private readonly ICompilationCache _compilationCache;

    public CrossProjectRefactoringService(
        IWorkspaceManager workspace,
        IPreviewStore previewStore,
        ICompilationCache compilationCache,
        SanctionedPathValidator validatePath)
    {
        _validatePath = validatePath;
        _workspace = workspace;
        _previewStore = previewStore;
        _compilationCache = compilationCache;
    }

    public async Task<RefactoringPreviewDto> PreviewMoveTypeToProjectAsync(
        string workspaceId,
        string sourceFilePath,
        string typeName,
        string targetProjectName,
        string? targetNamespace,
        CancellationToken ct,
        bool preserveNamespace = false)
    {
        var solution = _workspace.GetCurrentSolution(workspaceId);
        var sourceDocument = SymbolResolver.FindDocument(solution, sourceFilePath)
            ?? throw new InvalidOperationException($"Document not found: {sourceFilePath}");
        var targetProject = ResolveProject(solution, targetProjectName);

        if (sourceDocument.Project.Id == targetProject.Id)
        {
            throw new PublicInvalidOperationException("Source and target projects must be different for move-type-to-project.");
        }

        var sourceRoot = await sourceDocument.GetSyntaxRootAsync(ct).ConfigureAwait(false) as CompilationUnitSyntax
            ?? throw new InvalidOperationException("Source document must be a C# compilation unit.");
        var typeDeclaration = FindMovableTypeDeclaration(sourceRoot, typeName);
        MovedDeclarationFileWriter.EnsureTopLevelDeclaration(typeDeclaration);
        var semanticModel = await sourceDocument.GetSemanticModelAsync(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Semantic model could not be created for the source document.");
        var typeSymbol = semanticModel.GetDeclaredSymbol(typeDeclaration, ct) as INamedTypeSymbol
            ?? throw new PublicInvalidOperationException(TypeResolutionCorrection);

        if (typeSymbol.DeclaringSyntaxReferences.Length > 1)
        {
            throw new PublicInvalidOperationException(
                "Moving a type with multiple declarations is unsupported. Select a type with a single declaration.");
        }

        var sourceDocumentFilePath = sourceDocument.FilePath
            ?? throw new InvalidOperationException("Source document must have a file path on disk.");
        var targetProjectDirectory = Path.GetDirectoryName(targetProject.FilePath)
            ?? throw new InvalidOperationException("Target project must have a file path on disk.");

        var currentNamespace = GetContainingNamespace(typeSymbol);
        string resolvedTargetNamespace;
        if (!string.IsNullOrWhiteSpace(targetNamespace))
        {
            resolvedTargetNamespace = targetNamespace.Trim();
        }
        else if (preserveNamespace)
        {
            resolvedTargetNamespace = currentNamespace;
        }
        else
        {
            resolvedTargetNamespace = DeriveTargetNamespace(targetProject);
        }

        var targetFilePath = Path.Combine(targetProjectDirectory, Path.GetFileName(sourceDocumentFilePath));
        DestinationFileCollision.ThrowIfOccupied(
            solution,
            targetFilePath,
            "Target file already exists. Resolve the destination collision or choose a different destination project before previewing again.");

        var destinationNamespace = ReceivingNamespaceFactory.Create(resolvedTargetNamespace,
            ReceivingNamespaceFactory.RequireCSharpOptions(targetProject.ParseOptions));
        destinationNamespace = MovedDeclarationFileWriter.FrameNamespace(destinationNamespace,
            SyntaxFactory.TriviaList(SyntaxFactory.CarriageReturnLineFeed));
        // Pass folders so MSBuildWorkspace.TryApplyChanges resolves the disk path
        // consistently with our explicit write. Without folders, Roslyn resolves cross-project
        // adds to {targetProjectDir}/{fileName} and produces a rogue project-root copy.
        var movedDocFolders = ProjectMetadataParser.ComputeDocumentFolders(targetProject.FilePath, targetFilePath);
        (Document Document, TextSpan TypeIdentifier) ProjectMovedType(IReadOnlySet<string> globalizedExternAliases)
        {
            var (movedRoot, identifier) = MovedDeclarationFileWriter.CreateCompilationUnit(sourceRoot, typeDeclaration,
                sourceRoot.Usings, destinationNamespace, semanticModel, globalizedExternAliases, ct);
            return (targetProject.AddDocument(Path.GetFileName(targetFilePath), SourceText.From(movedRoot.ToFullString()),
                folders: movedDocFolders, filePath: targetFilePath), identifier);
        }

        // Extern aliases belong to the source project's references. A receiver without the alias gets
        // global:: when that reaches the same symbols; anything else is refused.
        var (movedDocument, movedTypeIdentifier) = ProjectMovedType(new HashSet<string>());
        if (await IsCompiledOutAsync(movedDocument, movedTypeIdentifier, ct).ConfigureAwait(false))
            throw CompiledOutInDestination([targetProject.Name]);

        var unresolved = await MovedDeclarationFileWriter.FindUnresolvedExternAliasesAsync(
            sourceRoot, typeDeclaration, semanticModel, movedDocument, movedTypeIdentifier, ct).ConfigureAwait(false);
        if (unresolved.Count > 0)
        {
            (movedDocument, movedTypeIdentifier) = ProjectMovedType(unresolved);
            if ((await MovedDeclarationFileWriter.FindUnresolvedExternAliasesAsync(
                    sourceRoot, typeDeclaration, semanticModel, movedDocument, movedTypeIdentifier, ct)
                    .ConfigureAwait(false)).Count > 0)
            {
                throw new PublicInvalidOperationException(
                    "The destination project cannot resolve an extern alias that the moved declaration uses to the same " +
                    "symbols. Reference that assembly from the destination project, then preview again.");
            }
        }

        // Every compilation head of the target project file gets the moved document and its references: an added
        // project-file item is unconditional, so it has to hold for all of them.
        var targetHeads = Heads(targetProject);
        var movedText = await movedDocument.GetTextAsync(ct).ConfigureAwait(false);
        var updatedSolution = movedDocument.Project.Solution;
        var movedDocuments = new List<(ProjectId Head, DocumentId Document)> { (targetProject.Id, movedDocument.Id) };
        foreach (var head in targetHeads.Skip(1))
        {
            var documentId = DocumentId.CreateNewId(head.Id);
            updatedSolution = updatedSolution.AddDocument(documentId, movedDocument.Name, movedText,
                folders: movedDocFolders, filePath: targetFilePath);
            movedDocuments.Add((head.Id, documentId));
        }

        // The source file may be compiled by other projects (linked) or other heads (multi-targeted).
        var copies = solution.GetDocumentIdsWithFilePath(sourceDocumentFilePath)
            .Select(id => solution.GetDocument(id)!).ToArray();
        var referencingProjects = await FindProjectsNeedingTargetReferenceAsync(
            sourceDocument, copies, typeSymbol, typeDeclaration, targetProject, ct).ConfigureAwait(false);
        // A head that builds the moved declaration today has to find it in the destination head it will reference.
        // Other destination heads may compile it out, as heads of the source project may.
        var movedSourceIdentifier = NamespaceMemberClassifier.GetTypeLikeIdentifier(typeDeclaration).Span;
        var compiledOut = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var referencing in referencingProjects)
        {
            var targetHead = CompatibleHead(referencing, targetProject);
            updatedSolution = EnsureProjectReference(updatedSolution, referencing.Id, targetHead);

            var copy = copies.FirstOrDefault(document => document.Project.Id == referencing.Id);
            if (copy is null)
                continue;
            var copyRoot = await copy.GetSyntaxRootAsync(ct).ConfigureAwait(false)
                ?? throw InvalidOperationErrors.Internal("A source document has no syntax root.");
            var movedIntoHead = updatedSolution.GetDocument(movedDocuments.Single(moved => moved.Head == targetHead).Document)!;
            if (MovedDeclarationFileWriter.DeclaresTypeAt(copyRoot, movedSourceIdentifier) &&
                await IsCompiledOutAsync(movedIntoHead, movedTypeIdentifier, ct).ConfigureAwait(false))
            {
                compiledOut.Add(movedIntoHead.Project.Name);
            }
        }

        if (compiledOut.Count > 0)
            throw CompiledOutInDestination(compiledOut);

        var dependencies = await FindUnresolvedSourceTypesAsync(
            solution, targetHeads, typeSymbol, typeDeclaration, semanticModel, ct).ConfigureAwait(false);
        foreach (var head in targetHeads)
        {
            updatedSolution = await EnsureSignatureReferencesAsync(
                updatedSolution, sourceDocument.Project.Id, head.Id, dependencies, ct).ConfigureAwait(false);
        }

        updatedSolution = await RemoveFromSourceCopiesAsync(
            updatedSolution, sourceDocument, copies,
            MovedDeclarationFileWriter.RemoveDeclaration(sourceRoot, typeDeclaration), ct).ConfigureAwait(false);

        foreach (var (headId, documentId) in movedDocuments)
        {
            await MovedTypeDestinationIdentity.EnsureAvailableAsync(solution.GetProject(headId)!,
                updatedSolution.GetDocument(documentId)!, movedTypeIdentifier,
                updatedSolution, originalDeclarationInTargetProject: null, ct).ConfigureAwait(false);
        }

        await MovedTypeProjectionGate.ValidateAsync(solution, updatedSolution, ct).ConfigureAwait(false);
        var changes = await SolutionDiffHelper.ComputeChangesAsync(solution, updatedSolution, ct).ConfigureAwait(false);
        var description = $"Move type '{typeSymbol.Name}' to project '{targetProject.Name}'";
        var token = _previewStore.Store(workspaceId, updatedSolution, _workspace.GetCurrentVersion(workspaceId), description, changes);
        return new RefactoringPreviewDto(token, description, changes, null);
    }

    public async Task<RefactoringPreviewDto> PreviewExtractInterfaceAsync(
        string workspaceId,
        string filePath,
        string typeName,
        string? interfaceName,
        string? targetProjectName,
        CancellationToken ct)
    {
        var solution = _workspace.GetCurrentSolution(workspaceId);
        var (updatedSolution, afterRepin, sourceType, _, resolvedInterfaceName) = await BuildExtractInterfaceSolutionAsync(
            workspaceId, solution, filePath, typeName, interfaceName, targetProjectName,
            "extract_interface_cross_project_preview", static (_, _, _) => { }, ct).ConfigureAwait(false);
        updatedSolution = await InterfaceLinkedDocumentReconciler.ReconcileLinkedCopiesAsync(solution, afterRepin, updatedSolution,
            InterfaceLinkedDocumentReconciler.ResolveGeneratedInterfaceProjectId(solution, updatedSolution, resolvedInterfaceName),
            InterfaceLinkedDocumentReconciler.CrossProjectRemedy, ct).ConfigureAwait(false);
        await InterfacePreviewCompilationGate.ValidateAsync(solution, updatedSolution, InterfacePreviewCompilationGate.ReceivingProjectRemedy, ct).ConfigureAwait(false);
        var changes = await SolutionDiffHelper.ComputeChangesAsync(solution, updatedSolution, ct).ConfigureAwait(false);
        var description = $"Extract interface '{resolvedInterfaceName}' from '{sourceType.Name}'";
        var token = _previewStore.Store(workspaceId, updatedSolution, _workspace.GetCurrentVersion(workspaceId), description, changes);
        return new RefactoringPreviewDto(token, description, changes, null);
    }

    /// <param name="refuseSourceType">
    /// Called with the source type, the interface name and the interface's type parameters, which only the projection
    /// decides, before the name is checked against existing types: a caller's own refusal for that shape wins over the
    /// generic conflict.
    /// </param>
    /// <returns>
    /// The solution, and the same solution just after the re-pin (before the base list): documents that differ between the two
    /// are the ones this route edited in one copy only, the ones a linked-copy reconciliation has to propagate. Then the
    /// selected source type, its project, and the interface name that was used.
    /// </returns>
    internal async Task<(Solution Solution, Solution AfterRepin, INamedTypeSymbol SourceType, ProjectId SourceProjectId, string InterfaceName)>
        BuildExtractInterfaceSolutionAsync(
        string workspaceId, Solution solution, string filePath, string typeName,
        string? interfaceName, string? targetProjectName, string toolName,
        Action<INamedTypeSymbol, string, InterfaceTypeParameters> refuseSourceType, CancellationToken ct)
    {
        var sourceDocument = SymbolResolver.FindDocument(solution, filePath)
            ?? throw new PublicInvalidOperationException(
                "Document not found in the workspace. Select a C# document from the loaded workspace and retry.");
        var sourceRoot = await sourceDocument.GetSyntaxRootAsync(ct).ConfigureAwait(false) as CompilationUnitSyntax
            ?? throw new PublicInvalidOperationException("Source document must be a C# compilation unit.");
        var typeDeclaration = FindTypeDeclaration(sourceRoot, typeName, toolName, UnsupportedTypeKindRefusal.ClassAndStruct);
        var semanticModel = await sourceDocument.GetSemanticModelAsync(ct).ConfigureAwait(false)
            ?? throw InvalidOperationErrors.Internal("Semantic model could not be created for the source document.");
        var typeSymbol = semanticModel.GetDeclaredSymbol(typeDeclaration, ct) as INamedTypeSymbol
            ?? throw new PublicInvalidOperationException(TypeResolutionCorrection);

        if (typeSymbol.TypeKind is not TypeKind.Class and not TypeKind.Struct)
        {
            throw new PublicInvalidOperationException("Extract interface currently supports classes and structs only.");
        }

        var resolvedInterfaceName = string.IsNullOrWhiteSpace(interfaceName) ? $"I{typeSymbol.Name}" : interfaceName;
        IdentifierValidation.ThrowIfInvalidPublicIdentifier(resolvedInterfaceName, nameof(interfaceName), allowContextualKeywords: false);
        var targetProject = string.IsNullOrWhiteSpace(targetProjectName)
            ? sourceDocument.Project
            : ResolveProject(solution, targetProjectName);
        var targetProjectDirectory = Path.GetDirectoryName(targetProject.FilePath)
            ?? throw new PublicInvalidOperationException("Target project must have a file path on disk.");

        var isCrossProject = targetProject.Id != sourceDocument.Project.Id;

        var (interfaceDirectory, namespaceName) = ResolveInterfaceDestination(
            sourceDocument.Project, targetProject, targetProjectDirectory, typeSymbol);

        // gh #765 — the projector records every type the projected members refer to; the generated
        // interface file's using block is built from those symbols (plus applicable source
        // aliases/static/globals) instead of a text-grep that dropped source-project usings.
        var nullableProjection = new InterfaceNullableProjection();
        var projector = await InterfaceMemberProjector.CreateAsync(sourceDocument, nullableProjection, targetProject, ct).ConfigureAwait(false);
        var destinationGlobalPlainNamespaces = await UsingDirectiveSynthesizer
            .GetProjectGlobalPlainNamespacesAsync(targetProject, ct).ConfigureAwait(false);
        var (interfaceRoot, referencedTypes, typeParameters) = CreateInterfaceCompilationUnit(sourceRoot, typeDeclaration, typeSymbol, resolvedInterfaceName, namespaceName, isCrossProject,
            ReceivingNamespaceFactory.RequireCSharpOptions(targetProject.ParseOptions), projector,
            destinationGlobalPlainNamespaces, semanticModel, ct);
        refuseSourceType(typeSymbol, resolvedInterfaceName, typeParameters);
        // Only the projected contract decides the arity, and a name is taken per arity.
        await DetectExistingTypeConflictAsync(
            workspaceId, _compilationCache, solution, namespaceName, typeParameters.MetadataName(resolvedInterfaceName), ct).ConfigureAwait(false);
        var interfaceFilePath = Path.Combine(interfaceDirectory, resolvedInterfaceName + ".cs");
        // Outside the roots this throws before the probe; inside, the probe is the overwrite guard.
        await _validatePath(workspaceId, interfaceFilePath, ct).ConfigureAwait(false);
        DestinationFileCollision.ThrowIfOccupied(solution, interfaceFilePath, InterfaceFileCollisionCorrection);

        // Do not normalize whitespace on the entire compilation unit — that re-flows
        // unrelated code (collapses multi-line bodies, reshuffles format specifiers). The base list
        // is added by a targeted node replacement. The interface document and project reference are
        // added first so the base-list spelling is bound against the generated symbol, not guessed
        // from its name.

        // Pass folders so MSBuildWorkspace resolves the disk path consistently.
        var (finished, _, afterRepin) = await AddGeneratedInterfaceAndReferencesAsync(
            solution, sourceDocument, targetProject, typeDeclaration, resolvedInterfaceName,
            interfaceFilePath, interfaceRoot, nullableProjection, referencedTypes, ct).ConfigureAwait(false);
        return (finished, afterRepin, typeSymbol, sourceDocument.Project.Id, resolvedInterfaceName);
    }

    /// <summary>
    /// The same type in an edited solution, or <see langword="null"/>. A symbol-identity lookup, not a display-string
    /// metadata name: the display string escapes keyword namespace segments (`@namespace.Type`), which no metadata
    /// lookup finds.
    /// </summary>
    internal static async Task<INamedTypeSymbol?> ResolveUpdatedTypeAsync(
        Solution updated, ProjectId projectId, INamedTypeSymbol original, CancellationToken ct)
    {
        var compilation = await updated.GetProject(projectId)!.GetCompilationAsync(ct).ConfigureAwait(false);
        return compilation is null ? null : SymbolFinder.FindSimilarSymbols(original, compilation, ct).FirstOrDefault();
    }

    public async Task<RefactoringPreviewDto> PreviewDependencyInversionAsync(
        string workspaceId,
        string filePath,
        string typeName,
        string? interfaceName,
        string interfaceProjectName,
        CancellationToken ct)
    {
        var solution = _workspace.GetCurrentSolution(workspaceId);
        var sourceDocument = SymbolResolver.FindDocument(solution, filePath)
            ?? throw new InvalidOperationException($"Document not found: {filePath}");
        var sourceRoot = await sourceDocument.GetSyntaxRootAsync(ct).ConfigureAwait(false) as CompilationUnitSyntax
            ?? throw new InvalidOperationException("Source document must be a C# compilation unit.");
        var typeDeclaration = FindTypeDeclaration(sourceRoot, typeName,
            "dependency_inversion_preview", UnsupportedTypeKindRefusal.ClassAndStruct);
        var semanticModel = await sourceDocument.GetSemanticModelAsync(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Semantic model could not be created for the source document.");
        var typeSymbol = semanticModel.GetDeclaredSymbol(typeDeclaration, ct) as INamedTypeSymbol
            ?? throw new PublicInvalidOperationException(TypeResolutionCorrection);

        var resolvedInterfaceName = string.IsNullOrWhiteSpace(interfaceName) ? $"I{typeSymbol.Name}" : interfaceName;
        var (updatedSolution, interfaceDocumentId, afterRepin) = await CreateInterfaceExtractionSolutionAsync(
            workspaceId,
            _compilationCache,
            _validatePath,
            solution,
            sourceDocument,
            sourceRoot,
            typeDeclaration,
            typeSymbol,
            resolvedInterfaceName,
            interfaceProjectName,
            ct).ConfigureAwait(false);

        var updatedConcreteType = await ResolveUpdatedTypeAsync(updatedSolution, sourceDocument.Project.Id, typeSymbol, ct).ConfigureAwait(false)
            ?? throw new PublicInvalidOperationException(
                "The selected type could not be resolved after interface extraction. Check its declaration and project references before previewing again.");

        // Only documents that actually reference the extracted concrete type can hold a
        // constructor parameter typed at it. Use Roslyn's reference index (which honours the
        // project dependency graph, including transitive project references) to visit just those
        // documents instead of building a semantic model for every document in the solution.
        var references = await SymbolFinder.FindReferencesAsync(updatedConcreteType, updatedSolution, ct).ConfigureAwait(false);
        var referencingDocuments = references
            .SelectMany(reference => reference.Locations)
            .Select(location => location.Document)
            .DistinctBy(located => located.Id);

        var generatedInterface = await GeneratedInterfaceReference.ResolveGeneratedAsync(updatedSolution, interfaceDocumentId, ct).ConfigureAwait(false);
        var interfaceProjectId = interfaceDocumentId.ProjectId;

        foreach (var located in referencingDocuments)
        {
            // A source-generated document is not editable: the generator owns its text, so its constructors stay as emitted.
            var document = ReferenceDocumentResolver.ResolveEditable(updatedSolution, located);
            if (document is null)
            {
                continue;
            }

            var documentId = document.Id;
            var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false)
                ?? throw InvalidOperationErrors.Internal($"Syntax for reference document '{document.Name}' is unavailable.");
            var model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false)
                ?? throw InvalidOperationErrors.Internal($"Semantic model for reference document '{document.Name}' is unavailable.");

            var parameterSpans = root.DescendantNodes()
                .OfType<ParameterSyntax>()
                .Where(parameter => parameter.FirstAncestorOrSelf<ConstructorDeclarationSyntax>() is not null && parameter.Type is not null)
                .Where(parameter => GeneratedInterfaceReference.IsSame(model.GetTypeInfo(parameter.Type!, ct).Type, updatedConcreteType))
                .Select(parameter => parameter.Span)
                .ToArray();

            if (parameterSpans.Length == 0)
            {
                continue;
            }

            // Require the exact interface project, not an assembly with the same simple name.
            // EnsureProjectReference preserves an existing edge and makes an alias-only edge
            // globally visible for the generated interface spelling.
            var consumerProject = document.Project;
            var interfaceProject = updatedSolution.GetProject(interfaceProjectId)!;
            var withReference = SameProjectFile(consumerProject, interfaceProject)
                ? updatedSolution
                : EnsureProjectReference(updatedSolution, consumerProject.Id, CompatibleHead(consumerProject, interfaceProject));
            if (!ReferenceEquals(withReference, updatedSolution))
            {
                updatedSolution = withReference;
                document = updatedSolution.GetDocument(documentId)!;
                root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false)
                    ?? throw InvalidOperationErrors.Internal($"Syntax for reference document '{document.Name}' is unavailable.");
                model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false)
                    ?? throw InvalidOperationErrors.Internal($"Semantic model for reference document '{document.Name}' is unavailable.");
            }

            var typeParameters = InterfaceTypeParameters.Of(updatedConcreteType, generatedInterface);
            var parameters = root.DescendantNodes().OfType<ParameterSyntax>()
                .Where(parameter => parameterSpans.Contains(parameter.Span))
                .ToArray();
            var updatedRoot = root.ReplaceNodes(
                parameters,
                (original, _) =>
                {
                    // Preserve the original type node's surrounding trivia, or the
                    // trailing space between type and parameter name is lost
                    // (`IAnimalServiceservice` instead of `IAnimalService service`). The spelling is
                    // bound against the generated symbol at this parameter, not guessed from its name.
                    // A `?` around the concrete type stays around the interface.
                    var written = original.Type! is NullableTypeSyntax nullable ? nullable.ElementType : original.Type!;
                    var replacementType = typeParameters.SpellUsage(generatedInterface, model, written, written)
                        .WithTriviaFrom(written);
                    return original.ReplaceNode(written, replacementType);
                });
            updatedSolution = updatedSolution.WithDocumentSyntaxRoot(document.Id, updatedRoot);
        }

        updatedSolution = await InterfaceLinkedDocumentReconciler.ReconcileLinkedCopiesAsync(solution, afterRepin, updatedSolution,
            interfaceProjectId,
            InterfaceLinkedDocumentReconciler.CrossProjectRemedy, ct).ConfigureAwait(false);
        await InterfacePreviewCompilationGate.ValidateAsync(solution, updatedSolution, InterfacePreviewCompilationGate.ReceivingProjectRemedy, ct).ConfigureAwait(false);
        var changes = await SolutionDiffHelper.ComputeChangesAsync(solution, updatedSolution, ct).ConfigureAwait(false);
        var description = $"Extract interface '{resolvedInterfaceName}' from '{typeSymbol.Name}' and update constructor dependencies";
        var token = _previewStore.Store(workspaceId, updatedSolution, _workspace.GetCurrentVersion(workspaceId), description, changes);
        return new RefactoringPreviewDto(token, description, changes, null);
    }

    /// <summary>
    /// Whether the head that holds <paramref name="moved"/> skips the declaration under its preprocessor symbols.
    /// Text the head parses as something else is left to the compile gate, which names the compiler errors.
    /// </summary>
    private static async Task<bool> IsCompiledOutAsync(Document moved, TextSpan identifier, CancellationToken ct)
    {
        var root = await moved.GetSyntaxRootAsync(ct).ConfigureAwait(false)
            ?? throw InvalidOperationErrors.Internal("The moved document has no syntax root.");
        return root.FindTrivia(identifier.Start).IsKind(SyntaxKind.DisabledTextTrivia);
    }

    private static PublicInvalidOperationException CompiledOutInDestination(IEnumerable<string> heads) =>
        new($"The moved declaration is compiled out by conditional-compilation symbols in: {string.Join(", ", heads)}. " +
            "Define the symbol there or choose another destination, then preview again.");

    /// <summary>All compilation heads of <paramref name="project"/>'s project file, <paramref name="project"/> first.</summary>
    private static Project[] Heads(Project project) =>
        [project, .. project.Solution.Projects.Where(other => other.Id != project.Id && SameProjectFile(other, project))];

    internal static bool SameProjectFile(Project left, Project right) =>
        left.Id == right.Id || left.FilePath is not null && FileSystemPath.Comparer.Equals(left.FilePath, right.FilePath);

    /// <summary>
    /// The compilation head of <paramref name="dependency"/>'s project file that <paramref name="referencing"/> builds
    /// against: the one it already references, else the nearest framework-compatible one.
    /// </summary>
    internal static ProjectId CompatibleHead(Project referencing, Project dependency)
    {
        if (MovedTypeProjectionGate.ReferencedHead(referencing, dependency) is { } referenced)
            return referenced;

        var heads = Heads(dependency);
        var framework = TargetFrameworkOf(referencing);
        var compatible = heads
            .Select(head => (head.Id, Framework: TargetFrameworkOf(head)))
            .Where(candidate => framework is not null && candidate.Framework is not null &&
                ProjectMetadataParser.IsTargetFrameworkCompatible(framework, candidate.Framework))
            .ToArray();
        if (compatible.Length == 0)
        {
            throw new PublicInvalidOperationException(
                $"Project '{referencing.Name}' cannot reference project '{dependency.Name}': " +
                $"none of its target frameworks is known to be compatible with that of '{referencing.Name}'.");
        }

        return compatible.FirstOrDefault(best => compatible.All(other =>
            ProjectMetadataParser.IsTargetFrameworkCompatible(best.Framework!, other.Framework!)), compatible[0]).Id;
    }

    /// <summary>The framework one compilation head builds for, or null when it cannot be determined.</summary>
    internal static string? TargetFrameworkOf(Project head)
    {
        if (TargetFrameworkSuffix(head) is { Length: > 2 } suffix)
            return suffix[1..^1];

        var evaluated = ProjectMetadataParser.GetEvaluatedTargetFrameworks(head.FilePath,
            MsBuildMetadataHelper.GetWorkspaceGlobalProperties(head.Solution.Workspace), logger: null, evaluation: null);
        return evaluated is [var framework] && framework != "unknown" ? framework : null;
    }

    /// <summary>The <c>(net10.0)</c> part MSBuildWorkspace appends to a multi-targeted head's name, else empty.</summary>
    internal static string TargetFrameworkSuffix(Project project) =>
        project.Name.LastIndexOf('(') is var start and >= 0 ? project.Name[start..] : string.Empty;

    /// <summary>
    /// Every head of the source project file, plus every head of another project that links the source file and
    /// either binds the moved type itself or has a dependent that does.
    /// </summary>
    private static async Task<IReadOnlyList<Project>> FindProjectsNeedingTargetReferenceAsync(
        Document sourceDocument, IReadOnlyCollection<Document> copies, INamedTypeSymbol movedType,
        MemberDeclarationSyntax movedDeclaration, Project targetProject, CancellationToken ct)
    {
        var solution = sourceDocument.Project.Solution;
        var result = Heads(sourceDocument.Project).ToDictionary(head => head.Id);
        foreach (var copy in copies)
        {
            if (result.ContainsKey(copy.Project.Id) || SameProjectFile(copy.Project, targetProject))
                continue;

            var compilation = await copy.Project.GetCompilationAsync(ct).ConfigureAwait(false)
                ?? throw InvalidOperationErrors.Internal("A linked project has no compilation.");
            // A head can compile the file with the declaration disabled; it then declares nothing that moves.
            if (compilation.Assembly.GetTypeByMetadataName(GetMetadataName(movedType)) is null)
                continue;

            var dependents = solution.GetProjectDependencyGraph()
                .GetProjectsThatTransitivelyDependOnThisProject(copy.Project.Id)
                .Select(id => solution.GetProject(id)!);
            if (await BindsTypeAsync(dependents.Prepend(copy.Project), compilation.Assembly.Name, movedType,
                    copy.FilePath!, movedDeclaration.FullSpan, ct).ConfigureAwait(false))
            {
                foreach (var head in Heads(copy.Project))
                    result.TryAdd(head.Id, head);
            }
        }

        return [.. result.Values];
    }

    private static async Task<bool> BindsTypeAsync(
        IEnumerable<Project> projects, string declaringAssembly, INamedTypeSymbol movedType,
        string sourceFilePath, TextSpan movedSpan, CancellationToken ct)
    {
        var shortName = movedType.Name.EndsWith("Attribute", StringComparison.Ordinal)
            ? movedType.Name[..^"Attribute".Length]
            : movedType.Name;
        foreach (var document in projects.SelectMany(project => project.Documents))
        {
            var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
            var names = root?.DescendantNodes().OfType<SimpleNameSyntax>()
                .Where(name => name.Identifier.ValueText == movedType.Name || name.Identifier.ValueText == shortName)
                // The declaration's own self-references move with it.
                .Where(name => !FileSystemPath.Comparer.Equals(document.FilePath, sourceFilePath) || !movedSpan.Contains(name.Span))
                .ToArray();
            if (names is null || names.Length == 0)
                continue;

            var model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false)
                ?? throw InvalidOperationErrors.Internal("A referencing document has no semantic model.");
            if (names.Any(name => GetBoundType(model, name, ct) is { } bound && bound.Name == movedType.Name &&
                    bound.ContainingAssembly?.Name == declaringAssembly))
                return true;
        }

        return false;
    }

    /// <summary>The top-level type a name binds to, directly or through one of its members.</summary>
    private static INamedTypeSymbol? GetBoundType(SemanticModel model, SimpleNameSyntax name, CancellationToken ct)
    {
        var symbol = model.GetSymbolInfo(name, ct).Symbol;
        var type = symbol as INamedTypeSymbol ?? symbol?.ContainingType;
        while (type?.ContainingType is not null)
            type = type.ContainingType;
        return type?.OriginalDefinition;
    }

    private static string GetMetadataName(INamedTypeSymbol type) => type.ContainingNamespace.IsGlobalNamespace
        ? type.MetadataName
        : type.ContainingNamespace.ToDisplayString(new SymbolDisplayFormat(
            typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces)) +
          "." + type.MetadataName;

    /// <summary>
    /// The source-declared types the moved declaration binds that some target head cannot already resolve (through a
    /// reference, a linked file, a generator or another framework flavour). A head that resolves the name to an
    /// unrelated type is refused rather than silently rebound.
    /// </summary>
    private static async Task<IReadOnlyCollection<ITypeSymbol>> FindUnresolvedSourceTypesAsync(
        Solution solution, IReadOnlyList<Project> targetHeads, INamedTypeSymbol movedType,
        MemberDeclarationSyntax movedDeclaration, SemanticModel semanticModel, CancellationToken ct)
    {
        var bound = movedDeclaration.DescendantNodes().OfType<SimpleNameSyntax>()
            .Select(name => GetBoundType(semanticModel, name, ct))
            .OfType<INamedTypeSymbol>()
            .Where(type => type.TypeKind != TypeKind.Error && !SymbolEqualityComparer.Default.Equals(type, movedType))
            .Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default)
            .ToArray();

        var unresolved = new List<ITypeSymbol>();
        foreach (var type in bound)
        {
            var definition = type.DeclaringSyntaxReferences.Length > 0
                ? type
                : await SymbolFinder.FindSourceDefinitionAsync(type, solution, ct).ConfigureAwait(false) as INamedTypeSymbol;
            var owner = definition?.DeclaringSyntaxReferences
                .Select(reference => solution.GetDocument(reference.SyntaxTree))
                .FirstOrDefault(document => document is not null)?.Project;
            if (definition is null || owner is null || SameProjectFile(owner, targetHeads[0]))
                continue;

            foreach (var head in targetHeads)
            {
                var compilation = await head.GetCompilationAsync(ct).ConfigureAwait(false)
                    ?? throw InvalidOperationErrors.Internal("The destination project has no compilation.");
                var candidates = compilation.GetTypesByMetadataName(GetMetadataName(definition))
                    .Where(candidate => compilation.IsSymbolAccessibleWithin(candidate, compilation.Assembly))
                    .ToArray();
                if (candidates.Any(candidate => IsSameType(solution, candidate, definition)))
                    continue;

                if (candidates.Length > 0)
                {
                    // An internal type cannot be referenced from here at all, so a compatible internal
                    // destination polyfill is the only case where the moved code keeps the same meaning.
                    if (!IsReachableFrom(definition, compilation.Assembly) &&
                        candidates is [{ } candidate] &&
                        IsCompatibleDestinationPolyfill(definition, candidate))
                    {
                        continue;
                    }

                    throw new PublicInvalidOperationException(
                        $"The moved declaration uses a type owned by project '{owner.Name}', but project '{head.Name}' " +
                        $"already resolves '{definition.ToDisplayString()}' to a different type. " +
                        "Rename or remove one of them, then preview again.");
                }

                unresolved.Add(definition);
                break;
            }
        }

        return unresolved;
    }

    private static bool IsSameType(Solution solution, INamedTypeSymbol candidate, INamedTypeSymbol definition)
    {
        if (candidate.DeclaringSyntaxReferences.Length == 0)
            return candidate.ContainingAssembly.Name == definition.ContainingAssembly.Name;

        var declared = definition.DeclaringSyntaxReferences.Select(reference => reference.SyntaxTree.FilePath)
            .ToHashSet(FileSystemPath.Comparer);
        return candidate.DeclaringSyntaxReferences.Any(reference =>
            declared.Contains(reference.SyntaxTree.FilePath) ||
            solution.GetDocument(reference.SyntaxTree) is SourceGeneratedDocument);
    }

    private static bool IsReachableFrom(INamedTypeSymbol type, IAssemblySymbol assembly) =>
        type.DeclaredAccessibility == Accessibility.Public || type.ContainingAssembly.GivesAccessTo(assembly);

    private static bool IsCompatibleDestinationPolyfill(INamedTypeSymbol source, INamedTypeSymbol destination)
    {
        if (source.DeclaredAccessibility != Accessibility.Internal ||
            destination.DeclaredAccessibility != Accessibility.Internal ||
            source.IsFileLocal ||
            destination.IsFileLocal ||
            source.TypeKind != destination.TypeKind ||
            source.IsStatic != destination.IsStatic ||
            source.IsAbstract != destination.IsAbstract ||
            source.IsSealed != destination.IsSealed ||
            source.IsRecord != destination.IsRecord ||
            source.IsReadOnly != destination.IsReadOnly ||
            source.IsRefLikeType != destination.IsRefLikeType ||
            source.Arity != destination.Arity)
        {
            return false;
        }

        if (!TypeIdentityMatches(source.BaseType, destination.BaseType))
            return false;

        if (!TypeParametersMatch(source.TypeParameters, destination.TypeParameters))
            return false;

        var sourceInterfaces = source.Interfaces.Select(FormatTypeIdentity).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        var destinationInterfaces = destination.Interfaces.Select(FormatTypeIdentity).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        if (!sourceInterfaces.SequenceEqual(destinationInterfaces, StringComparer.Ordinal))
            return false;

        var sourceMembers = GetPolyfillMemberSignatures(source);
        var destinationMembers = GetPolyfillMemberSignatures(destination);
        return sourceMembers.SequenceEqual(destinationMembers, StringComparer.Ordinal);
    }

    private static bool TypeIdentityMatches(ITypeSymbol? source, ITypeSymbol? destination) =>
        (source, destination) switch
        {
            (null, null) => true,
            (null, _) or (_, null) => false,
            _ => string.Equals(FormatTypeIdentity(source), FormatTypeIdentity(destination), StringComparison.Ordinal),
        };

    private static string FormatTypeIdentity(ITypeSymbol type)
    {
        if (type is ITypeParameterSymbol typeParameter)
        {
            var scope = typeParameter.TypeParameterKind == TypeParameterKind.Method ? "M" : "T";
            return $"!{scope}{typeParameter.Ordinal}";
        }

        if (type is IArrayTypeSymbol array)
            return $"{FormatTypeIdentity(array.ElementType)}[{new string(',', array.Rank - 1)}]";

        if (type is IPointerTypeSymbol pointer)
            return $"{FormatTypeIdentity(pointer.PointedAtType)}*";

        if (type is INamedTypeSymbol named)
        {
            var prefix = named.ContainingType is not null
                ? $"{FormatTypeIdentity(named.ContainingType)}+"
                : named.ContainingNamespace is { IsGlobalNamespace: false } ns
                    ? $"{ns.ToDisplayString()}."
                    : string.Empty;
            var baseName = $"{prefix}{named.MetadataName}";
            if (!named.IsGenericType || named.TypeArguments.Length == 0)
                return baseName;

            var args = string.Join(",", named.TypeArguments.Select(FormatTypeIdentity));
            return $"{baseName}<{args}>";
        }

        return type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
    }

    private static bool TypeParametersMatch(
        ImmutableArray<ITypeParameterSymbol> source,
        ImmutableArray<ITypeParameterSymbol> destination)
    {
        if (source.Length != destination.Length)
            return false;

        for (var i = 0; i < source.Length; i++)
        {
            var s = source[i];
            var d = destination[i];
            if (s.Variance != d.Variance ||
                s.HasReferenceTypeConstraint != d.HasReferenceTypeConstraint ||
                s.HasValueTypeConstraint != d.HasValueTypeConstraint ||
                s.HasUnmanagedTypeConstraint != d.HasUnmanagedTypeConstraint ||
                s.HasNotNullConstraint != d.HasNotNullConstraint ||
                s.HasConstructorConstraint != d.HasConstructorConstraint)
            {
                return false;
            }

            var sConstraints = s.ConstraintTypes.Select(FormatTypeIdentity).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            var dConstraints = d.ConstraintTypes.Select(FormatTypeIdentity).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            if (!sConstraints.SequenceEqual(dConstraints, StringComparer.Ordinal))
                return false;
        }

        return true;
    }

    private static string[] GetPolyfillMemberSignatures(INamedTypeSymbol type)
    {
        return type.GetMembers()
            .Where(member => member.DeclaredAccessibility != Accessibility.Private)
            .Where(member => member is not IMethodSymbol method ||
                             (method.MethodKind is not MethodKind.PropertyGet
                                 and not MethodKind.PropertySet
                                 and not MethodKind.EventAdd
                                 and not MethodKind.EventRemove
                                 and not MethodKind.EventRaise &&
                              (!method.IsImplicitlyDeclared || method.MethodKind == MethodKind.Constructor)))
            .Where(member => member is IMethodSymbol or not { IsImplicitlyDeclared: true })
            .Where(member => member is not INamedTypeSymbol)
            .Select(FormatMemberSignature)
            .OrderBy(signature => signature, StringComparer.Ordinal)
            .ToArray();
    }

    private static string FormatMemberSignature(ISymbol member)
    {
        var modifiers = $"{member.DeclaredAccessibility}:static={member.IsStatic}:virtual={member.IsVirtual}:abstract={member.IsAbstract}:override={member.IsOverride}:sealed={member.IsSealed}";
        return member switch
        {
            IFieldSymbol field =>
                $"F:{modifiers}:{field.Name}:{field.IsConst}:{field.IsReadOnly}:{field.ConstantValue}:{FormatTypeIdentity(field.Type)}",
            IPropertySymbol property =>
                $"P:{modifiers}:{property.Name}:{property.IsIndexer}:{property.RefKind}:{FormatTypeIdentity(property.Type)}:" +
                $"{property.GetMethod is not null}:{property.SetMethod is not null}:{property.SetMethod?.IsInitOnly == true}:" +
                $"({string.Join(",", property.Parameters.Select(FormatParameterSignature))})",
            IEventSymbol @event =>
                $"E:{modifiers}:{@event.Name}:{FormatTypeIdentity(@event.Type)}",
            IMethodSymbol method =>
                $"M:{modifiers}:{method.MethodKind}:{method.Name}:{method.Arity}:{method.IsReadOnly}:{method.RefKind}:{FormatTypeIdentity(method.ReturnType)}:" +
                $"({string.Join(",", method.TypeParameters.Select(tp => $"{tp.Variance}:{tp.HasReferenceTypeConstraint}:{tp.HasValueTypeConstraint}:{tp.HasUnmanagedTypeConstraint}:{tp.HasNotNullConstraint}:{tp.HasConstructorConstraint}:{string.Join("|", tp.ConstraintTypes.Select(FormatTypeIdentity).OrderBy(x => x, StringComparer.Ordinal))}"))}) :" +
                $"({string.Join(",", method.Parameters.Select(FormatParameterSignature))})",
            _ => $"{member.Kind}:{modifiers}:{member.MetadataName}",
        };
    }

    private static string FormatParameterSignature(IParameterSymbol parameter) =>
        $"{parameter.RefKind}:{parameter.IsParams}:{parameter.IsOptional}:{FormatTypeIdentity(parameter.Type)}";

    /// <summary>
    /// Removes the moved declaration from every project that compiles the source file, so none keeps a second
    /// declaration. A deleted file's literal Compile items are dropped by <see cref="ProjectReferenceMutationRenderer"/>.
    /// </summary>
    private static async Task<Solution> RemoveFromSourceCopiesAsync(
        Solution updated, Document sourceDocument, IReadOnlyCollection<Document> copies,
        CompilationUnitSyntax updatedSourceRoot, CancellationToken ct)
    {
        var originalText = await sourceDocument.GetTextAsync(ct).ConfigureAwait(false);
        foreach (var copy in copies)
        {
            if (!originalText.ContentEquals(await copy.GetTextAsync(ct).ConfigureAwait(false)))
            {
                throw new PublicInvalidOperationException(
                    "The projects that compile the source file hold different text for it. Reload the workspace, then preview again.");
            }
        }

        if (!NamespaceMemberClassifier.HasRemainingContent(updatedSourceRoot))
        {
            return updated.RemoveDocuments([.. copies.Select(copy => copy.Id)]);
        }

        updated = updated.WithDocumentSyntaxRoot(sourceDocument.Id, updatedSourceRoot);
        var updatedText = await updated.GetDocument(sourceDocument.Id)!.GetTextAsync(ct).ConfigureAwait(false);
        foreach (var copy in copies)
        {
            updated = updated.WithDocumentText(copy.Id, updatedText);
        }

        return updated;
    }

    private static (string Directory, string Namespace) ResolveInterfaceDestination(
        Project sourceProject, Project targetProject, string projectDirectory, INamedTypeSymbol sourceType)
    {
        if (sourceProject.Id == targetProject.Id)
        {
            return (projectDirectory, GetContainingNamespace(sourceType));
        }

        var directory = ResolvePreferredInterfaceSubdirectory(targetProject, projectDirectory);
        return (directory, DeriveTargetNamespaceForPath(targetProject, projectDirectory, directory));
    }

    private static string ResolvePreferredInterfaceSubdirectory(Project targetProject, string projectDirectory)
    {
        var conventional = new[] { "Interfaces", "Abstractions", "Contracts" };
        foreach (var dir in conventional)
        {
            var path = Path.Combine(projectDirectory, dir);
            if (Directory.Exists(path))
                return path;
        }

        foreach (var doc in targetProject.Documents)
        {
            if (doc.FilePath is null || !FileSystemPath.IsStrictDescendant(projectDirectory, doc.FilePath))
                continue;

            var rel = Path.GetRelativePath(projectDirectory, doc.FilePath);
            var firstSegment = rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();
            if (firstSegment is not null &&
                conventional.Any(s => string.Equals(s, firstSegment, StringComparison.OrdinalIgnoreCase)))
            {
                return Path.Combine(projectDirectory, firstSegment);
            }
        }

        return projectDirectory;
    }

    private static Project ResolveProject(Solution solution, string targetProjectName)
    {
        return solution.Projects.FirstOrDefault(project =>
                   string.Equals(project.Name, targetProjectName, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(project.FilePath, targetProjectName, StringComparison.OrdinalIgnoreCase))
               ?? throw WorkspaceProjectResolver.NotFound(solution.Projects.Select(project => project.Name));
    }

    /// <summary>
    /// Finds the class/struct/record/interface declaration <paramref name="typeName"/> names. A same-named
    /// enum or delegate is refused by kind (not reported as missing), and only when no type declaration matched.
    /// </summary>
    private static TypeDeclarationSyntax FindTypeDeclaration(
        CompilationUnitSyntax root, string typeName, string toolName, string supportedKinds)
    {
        var matches = FindTypeLikeDeclarations(root, typeName);
        return TypeDeclarationSelector.SingleType(matches.OfType<TypeDeclarationSyntax>().ToArray())
            ?? throw (matches.Count > 0
                ? UnsupportedTypeKindRefusal.Create(matches[0].Kind(), toolName, supportedKinds)
                : TypeNotFound());
    }

    /// <summary>
    /// Finds the type-like declaration (class, struct, record, interface, enum or delegate) <paramref name="typeName"/>
    /// names: every kind the move route can relocate. Only a top-level type can move, so top-level matches hide nested
    /// namesakes; with none, a nested match is returned for the nested-type refusal.
    /// </summary>
    private static MemberDeclarationSyntax FindMovableTypeDeclaration(CompilationUnitSyntax root, string typeName)
    {
        var matches = FindTypeLikeDeclarations(root, typeName);
        var topLevel = matches.Where(NamespaceMemberClassifier.IsDirectNamespaceMember).ToArray();
        return (topLevel.Length > 0 ? TypeDeclarationSelector.SingleType(topLevel) : matches.FirstOrDefault())
            ?? throw TypeNotFound();
    }

    private static IReadOnlyList<MemberDeclarationSyntax> FindTypeLikeDeclarations(CompilationUnitSyntax root, string typeName) =>
        TypeDeclarationSelector.Matching(
            root.DescendantNodes().Where(NamespaceMemberClassifier.IsTypeLike).Cast<MemberDeclarationSyntax>(), typeName);

    private static PublicInvalidOperationException TypeNotFound() =>
        new("Type was not found in the source document. Select a declaration from that document and retry.");

    private static string GetContainingNamespace(INamedTypeSymbol typeSymbol)
    {
        return typeSymbol.ContainingNamespace.IsGlobalNamespace
            ? string.Empty
            : typeSymbol.ContainingNamespace.ToDisplayString();
    }

    private static string DeriveTargetNamespace(Project targetProject)
    {
        // Use the project's default namespace if available, otherwise fall back to the project name
        return targetProject.DefaultNamespace
            ?? targetProject.AssemblyName
            ?? targetProject.Name;
    }

    /// <summary>
    /// Derive a namespace that matches the file's on-disk location relative to the
    /// project root. If the interface is being placed in a subdirectory like <c>Interfaces/</c>,
    /// the returned namespace becomes <c>{base}.Interfaces</c> so the new file is consistent with
    /// the conventional sibling files in the same folder.
    /// </summary>
    private static string DeriveTargetNamespaceForPath(Project targetProject, string projectDirectory, string interfaceDirectory)
    {
        var baseNamespace = DeriveTargetNamespace(targetProject);
        if (string.IsNullOrWhiteSpace(projectDirectory) ||
            string.IsNullOrWhiteSpace(interfaceDirectory) ||
            string.Equals(projectDirectory, interfaceDirectory, StringComparison.OrdinalIgnoreCase))
        {
            return baseNamespace;
        }

        var relative = Path.GetRelativePath(projectDirectory, interfaceDirectory);
        if (string.IsNullOrWhiteSpace(relative) || relative == ".")
        {
            return baseNamespace;
        }

        var segments = relative
            .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(segment => !string.Equals(segment, ".", StringComparison.Ordinal))
            .Select(segment => segment.Replace(' ', '_'))
            .ToArray();

        if (segments.Length == 0)
        {
            return baseNamespace;
        }

        var suffix = string.Join('.', segments);
        return string.IsNullOrWhiteSpace(baseNamespace) ? suffix : $"{baseNamespace}.{suffix}";
    }

    internal static async Task DetectExistingTypeConflictAsync(
        string workspaceId, ICompilationCache compilationCache,
        Solution solution, string namespaceName, string typeName, CancellationToken ct)
    {
        var fullyQualifiedName = string.IsNullOrWhiteSpace(namespaceName)
            ? typeName
            : $"{namespaceName}.{typeName}";

        foreach (var project in solution.Projects)
        {
            var compilation = await InterfaceConflictCompilation.RequireAsync(
                workspaceId, compilationCache, project, ct).ConfigureAwait(false);
            if (compilation.GetTypeByMetadataName(fullyQualifiedName) is not null)
            {
                throw new PublicInvalidOperationException(
                    $"The requested interface name already exists in project '{project.Name}' " +
                    $"(namespace '{namespaceName}'). Choose a different interface name to avoid conflicts.");
            }
        }
    }

    private static (CompilationUnitSyntax Root, IReadOnlyCollection<ITypeSymbol> ReferencedTypes, InterfaceTypeParameters TypeParameters)
        CreateInterfaceCompilationUnit(
        CompilationUnitSyntax sourceRoot,
        TypeDeclarationSyntax typeDeclaration,
        INamedTypeSymbol typeSymbol,
        string interfaceName,
        string namespaceName,
        bool isCrossProject,
        CSharpParseOptions receivingOptions,
        InterfaceMemberProjector projector,
        IReadOnlyCollection<string> destinationGlobalPlainNamespaces,
        SemanticModel sourceSemanticModel,
        CancellationToken ct)
    {
        var projection = projector.Project(typeSymbol.GetMembers().Where(InterfaceMemberProjector.IsProjectable).ToArray());

        if (projection.Members.Count == 0)
        {
            throw new PublicInvalidOperationException($"Type '{typeSymbol.Name}' does not have public instance members that can be extracted.");
        }

        // Match the source type's accessibility. A cross-project extraction MUST stay
        // public because the interface is moved into a different assembly and an internal
        // interface would not be visible to consumers; for in-project extraction we honor
        // internal/private types so we don't accidentally widen visibility.
        var accessibilityToken = isCrossProject
            ? SyntaxFactory.Token(SyntaxKind.PublicKeyword)
            : GetAccessibilityToken(typeSymbol.DeclaredAccessibility);
        var interfaceDeclaration = projection.Declare(interfaceName, accessibilityToken);

        var (sourceUsings, qualifiedNamespaceUsings) = UsingDirectiveSynthesizer.SelectVisibleAliasUsings(
            sourceRoot, typeDeclaration, projection.SourceDeclarations, projection.ReferencedUsingAliases,
            projection.ReceivingAliasNames, projection.ReferencedUnqualifiedTypes, sourceSemanticModel, ct);
        var usings = UsingDirectiveSynthesizer.BuildUsingDirectives(
            sourceUsings, projection.RequiredNamespaces(string.IsNullOrWhiteSpace(namespaceName) ? null : namespaceName),
            preserveGlobalUsings: isCrossProject,
            destinationGlobalPlainNamespaces: destinationGlobalPlainNamespaces,
            sourceSemanticModel: sourceSemanticModel, ct: ct);
        var cleanUsings = SyntaxFactory.List(usings.Concat(qualifiedNamespaceUsings).Select(u => u.WithoutTrivia()));
        var externs = UsingDirectiveSynthesizer.BuildRequiredExternAliases(
            typeDeclaration, projection.SourceDeclarations, [interfaceDeclaration], cleanUsings);
        var destinationNamespace = ReceivingNamespaceFactory.Create(namespaceName, receivingOptions);
        MemberDeclarationSyntax wrappedMember = destinationNamespace is null
            ? interfaceDeclaration
            : destinationNamespace.WithMembers(SyntaxFactory.SingletonList<MemberDeclarationSyntax>(interfaceDeclaration));
        // Synthesized declarations have no original body layout to preserve.
        var root = SyntaxFactory.CompilationUnit().WithExterns(externs).WithUsings(cleanUsings)
            .WithMembers(SyntaxFactory.SingletonList(wrappedMember)).NormalizeWhitespace();
        return (root, projection.ReferencedTypes, projection.TypeParameters);
    }

    /// <summary>
    /// Maps a Roslyn <see cref="Accessibility"/> to a C# modifier token used on generated
    /// interface declarations. Mirrors <c>InterfaceExtractionService.GetAccessibilityToken</c>.
    /// </summary>
    private static SyntaxToken GetAccessibilityToken(Accessibility accessibility) => accessibility switch
    {
        Accessibility.Internal => SyntaxFactory.Token(SyntaxKind.InternalKeyword),
        Accessibility.ProtectedAndInternal => SyntaxFactory.Token(SyntaxKind.InternalKeyword),
        Accessibility.ProtectedOrInternal => SyntaxFactory.Token(SyntaxKind.InternalKeyword),
        _ => SyntaxFactory.Token(SyntaxKind.PublicKeyword),
    };

    private static async Task<Solution> EnsureSignatureReferencesAsync(
        Solution solution, ProjectId sourceProjectId, ProjectId receivingProjectId,
        IReadOnlyCollection<ITypeSymbol> signatureTypes, CancellationToken ct)
    {
        var sourceProject = solution.GetProject(sourceProjectId)
            ?? throw InvalidOperationErrors.Internal("Interface source project is unavailable.");
        foreach (var type in signatureTypes.OfType<INamedTypeSymbol>())
        {
            var definition = type.OriginalDefinition;
            var declaringDocument = definition.DeclaringSyntaxReferences
                .Select(reference => solution.GetDocument(reference.SyntaxTree))
                .FirstOrDefault(document => document is not null);
            if (declaringDocument is null)
            {
                var sourceDefinition = await SymbolFinder.FindSourceDefinitionAsync(definition, solution, ct).ConfigureAwait(false);
                declaringDocument = sourceDefinition?.DeclaringSyntaxReferences
                    .Select(reference => solution.GetDocument(reference.SyntaxTree))
                    .FirstOrDefault(document => document is not null);
            }

            if (declaringDocument is null || declaringDocument.Project.Id == receivingProjectId)
            {
                // Metadata references have no project owner to add; the dependent compile-gate
                // slice diagnoses missing external metadata. A receiver already owns its types.
                continue;
            }

            var receivingProject = solution.GetProject(receivingProjectId)
                ?? throw InvalidOperationErrors.Internal("Interface receiving project is unavailable.");
            var ownerProject = solution.GetProject(declaringDocument.Project.Id)!;
            ownerProject = solution.GetProject(CompatibleHead(receivingProject, ownerProject))!;
            if (ProjectGraphHelpers.WouldCreateProjectReferenceCycle(receivingProject, ownerProject))
            {
                throw new PublicInvalidOperationException(
                    $"Type '{type.ToDisplayString()}', used by the destination declaration, is owned by project '{ownerProject.Name}'; " +
                    $"project '{receivingProject.Name}' cannot reference it without a circular dependency.");
            }

            var sourceReference = sourceProject.ProjectReferences.FirstOrDefault(reference => reference.ProjectId == declaringDocument.Project.Id);
            var required = sourceReference is null
                ? new ProjectReference(ownerProject.Id)
                : new ProjectReference(ownerProject.Id, sourceReference.Aliases, sourceReference.EmbedInteropTypes);
            var existing = receivingProject.ProjectReferences.FirstOrDefault(reference => reference.ProjectId == ownerProject.Id);
            if (sourceReference is not null && existing is not null && existing.EmbedInteropTypes != sourceReference.EmbedInteropTypes)
            {
                throw new PublicInvalidOperationException(
                    $"Project reference from '{receivingProject.Name}' to '{ownerProject.Name}' has incompatible embedded interop metadata.");
            }

            solution = EnsureProjectReference(solution, receivingProjectId, required);
        }

        return solution;
    }

    internal static Solution EnsureProjectReference(Solution solution, ProjectId sourceProjectId, ProjectId targetProjectId) =>
        EnsureProjectReference(solution, sourceProjectId, new ProjectReference(targetProjectId));

    private static Solution EnsureProjectReference(Solution solution, ProjectId sourceProjectId, ProjectReference requiredReference)
    {
        var sourceProject = solution.GetProject(sourceProjectId)
            ?? throw InvalidOperationErrors.Internal("Source project was not found in the updated solution.");
        var targetProjectId = requiredReference.ProjectId;

        var existingReference = sourceProject.ProjectReferences.FirstOrDefault(reference => reference.ProjectId == targetProjectId);
        if (existingReference is not null)
        {
            if (existingReference.Aliases.IsDefaultOrEmpty && requiredReference.Aliases.IsDefaultOrEmpty)
            {
                return solution;
            }

            var aliases = existingReference.Aliases.IsDefaultOrEmpty
                ? ["global"]
                : existingReference.Aliases.ToArray();
            var requiredAliases = requiredReference.Aliases.IsDefaultOrEmpty
                ? ["global"]
                : requiredReference.Aliases.ToArray();
            var combined = aliases.Concat(requiredAliases).Distinct(StringComparer.Ordinal).ToImmutableArray();
            if (existingReference.Aliases.SequenceEqual(combined)) return solution;
            return solution.RemoveProjectReference(sourceProjectId, existingReference)
                .AddProjectReference(sourceProjectId, new ProjectReference(targetProjectId, combined, existingReference.EmbedInteropTypes));
        }

        var targetProject = solution.GetProject(targetProjectId)
            ?? throw InvalidOperationErrors.Internal("Target project was not found in the updated solution.");

        if (ProjectGraphHelpers.WouldCreateProjectReferenceCycle(sourceProject, targetProject))
        {
            throw new PublicInvalidOperationException(
                $"Adding project reference from '{sourceProject.Name}' to '{targetProject.Name}' would create a circular dependency.");
        }

        return solution.AddProjectReference(sourceProjectId, requiredReference);
    }

    private static async Task<(Solution Solution, DocumentId InterfaceDocumentId, Solution AfterRepin)> CreateInterfaceExtractionSolutionAsync(
        string workspaceId,
        ICompilationCache compilationCache,
        SanctionedPathValidator validatePath,
        Solution solution,
        Document sourceDocument,
        CompilationUnitSyntax sourceRoot,
        TypeDeclarationSyntax typeDeclaration,
        INamedTypeSymbol typeSymbol,
        string interfaceName,
        string targetProjectName,
        CancellationToken ct)
    {
        IdentifierValidation.ThrowIfInvalidPublicIdentifier(interfaceName, nameof(interfaceName), allowContextualKeywords: false);
        var targetProject = ResolveProject(solution, targetProjectName);
        var targetProjectDirectory = Path.GetDirectoryName(targetProject.FilePath)
            ?? throw InvalidOperationErrors.Internal("Target project must have a file path on disk.");
        var isCrossProject = targetProject.Id != sourceDocument.Project.Id;
        var (interfaceDirectory, namespaceName) = ResolveInterfaceDestination(
            sourceDocument.Project, targetProject, targetProjectDirectory, typeSymbol);

        // gh #765 — project members and collect required namespaces semantically (see
        // PreviewExtractInterfaceAsync). The DI-inversion path routes through here too.
        var nullableProjection = new InterfaceNullableProjection();
        var projector = await InterfaceMemberProjector.CreateAsync(sourceDocument, nullableProjection, targetProject, ct).ConfigureAwait(false);
        var destinationGlobalPlainNamespaces = await UsingDirectiveSynthesizer
            .GetProjectGlobalPlainNamespacesAsync(targetProject, ct).ConfigureAwait(false);
        var sourceSemanticModel = await sourceDocument.GetSemanticModelAsync(ct).ConfigureAwait(false)
            ?? throw InvalidOperationErrors.Internal("Source semantic model is unavailable.");
        var (interfaceRoot, referencedTypes, typeParameters) = CreateInterfaceCompilationUnit(sourceRoot, typeDeclaration, typeSymbol, interfaceName, namespaceName, isCrossProject,
            ReceivingNamespaceFactory.RequireCSharpOptions(targetProject.ParseOptions), projector,
            destinationGlobalPlainNamespaces, sourceSemanticModel, ct);
        await DetectExistingTypeConflictAsync(
            workspaceId, compilationCache, solution, namespaceName, typeParameters.MetadataName(interfaceName), ct).ConfigureAwait(false);
        var interfaceFilePath = Path.Combine(interfaceDirectory, interfaceName + ".cs");
        await validatePath(workspaceId, interfaceFilePath, ct).ConfigureAwait(false);
        DestinationFileCollision.ThrowIfOccupied(solution, interfaceFilePath, InterfaceFileCollisionCorrection);

        // Do NOT
        // NormalizeWhitespace() the entire source compilation unit — that re-flows every node
        // in the file (collapses multi-line bodies, strips intentional spacing, reshuffles
        // indentation). The targeted `: IName\n{` edit keeps surrounding source layout. Mirrors
        // PreviewExtractInterfaceAsync: the interface document and project reference exist before
        // the base list is spelled, so it binds to the generated symbol.

        // Pass folders so MSBuildWorkspace resolves the disk path consistently.
        return await AddGeneratedInterfaceAndReferencesAsync(
            solution, sourceDocument, targetProject, typeDeclaration, interfaceName,
            interfaceFilePath, interfaceRoot, nullableProjection, referencedTypes, ct).ConfigureAwait(false);
    }

    private static async Task<(Solution Solution, DocumentId InterfaceDocumentId, Solution AfterRepin)> AddGeneratedInterfaceAndReferencesAsync(
        Solution solution,
        Document sourceDocument,
        Project targetProject,
        TypeDeclarationSyntax typeDeclaration,
        string resolvedInterfaceName,
        string interfaceFilePath,
        CompilationUnitSyntax interfaceRoot,
        InterfaceNullableProjection nullableProjection,
        IReadOnlyCollection<ITypeSymbol> referencedTypes,
        CancellationToken ct)
    {
        var isCrossProject = !SameProjectFile(sourceDocument.Project, targetProject);
        var targetHeads = Heads(targetProject);
        var receivingHeadId = isCrossProject
            ? CompatibleHead(sourceDocument.Project, targetProject)
            : targetProject.Id;
        var interfaceFolders = ProjectMetadataParser.ComputeDocumentFolders(targetProject.FilePath, interfaceFilePath);
        var interfaceDocumentId = DocumentId.CreateNewId(receivingHeadId);
        var updatedSolution = solution.AddDocument(
            interfaceDocumentId,
            resolvedInterfaceName + ".cs",
            SourceText.From(interfaceRoot.ToFullString()),
            folders: interfaceFolders,
            filePath: interfaceFilePath);

        if (isCrossProject)
        {
            updatedSolution = EnsureProjectReference(updatedSolution, sourceDocument.Project.Id, receivingHeadId);
            foreach (var head in targetHeads)
            {
                updatedSolution = await EnsureSignatureReferencesAsync(
                    updatedSolution, sourceDocument.Project.Id, head.Id, referencedTypes, ct).ConfigureAwait(false);
            }
        }

        var (finished, afterRepin) = await ApplyGeneratedInterfaceAsync(
            updatedSolution, nullableProjection, interfaceDocumentId, interfaceRoot, sourceDocument, typeDeclaration, ct).ConfigureAwait(false);

        if (targetHeads.Length > 1)
        {
            var interfaceText = await finished.GetDocument(interfaceDocumentId)!.GetTextAsync(ct).ConfigureAwait(false);
            foreach (var head in targetHeads)
            {
                if (head.Id == receivingHeadId)
                    continue;
                var headDocId = DocumentId.CreateNewId(head.Id);
                finished = finished.AddDocument(
                    headDocId,
                    resolvedInterfaceName + ".cs",
                    interfaceText,
                    folders: interfaceFolders,
                    filePath: interfaceFilePath);
                afterRepin = afterRepin.AddDocument(
                    headDocId,
                    resolvedInterfaceName + ".cs",
                    interfaceText,
                    folders: interfaceFolders,
                    filePath: interfaceFilePath);
            }
        }

        return (finished, interfaceDocumentId, afterRepin);
    }

    /// <summary>
    /// The one finishing step both cross-project producers share: decorate and language-check the generated interface document
    /// against the receiving project (before any token is stored), pin every reference the new interface's name would capture
    /// (<see cref="SiblingInterfaceRepin"/>), then spell the source type's base list against it.
    /// </summary>
    private static async Task<(Solution Solution, Solution AfterRepin)> ApplyGeneratedInterfaceAsync(
        Solution solution, InterfaceNullableProjection nullableProjection, DocumentId interfaceDocumentId,
        CompilationUnitSyntax interfaceRoot, Document sourceDocument, TypeDeclarationSyntax typeDeclaration, CancellationToken ct)
    {
        solution = await nullableProjection.ApplyAsync(solution.GetDocument(interfaceDocumentId)
            ?? throw InvalidOperationErrors.Internal("Generated interface document is unavailable."), interfaceRoot,
            ReceivingNamespaceFactory.RequireCSharpOptions(sourceDocument.Project.ParseOptions), ct).ConfigureAwait(false);
        var repin = await SiblingInterfaceRepin.RepinAsync(
            solution, interfaceDocumentId, sourceDocument.Id, typeDeclaration.Span, ct).ConfigureAwait(false);
        var withBaseList = await GeneratedInterfaceReference.AddToBaseListAsync(
            repin.Solution, sourceDocument.Id, repin.TypeMark, interfaceDocumentId, multilineContinuation: true, ct).ConfigureAwait(false);
        return (withBaseList, repin.Solution);
    }

}
