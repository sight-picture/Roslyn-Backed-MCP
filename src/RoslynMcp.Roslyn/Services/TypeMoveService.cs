using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Roslyn.Services;

public sealed class TypeMoveService : ITypeMoveService
{
    private readonly IWorkspaceManager _workspace;
    private readonly IPreviewStore _previewStore;
    private readonly SanctionedPathValidator _validatePath;

    public TypeMoveService(IWorkspaceManager workspace, IPreviewStore previewStore, SanctionedPathValidator validatePath)
    {
        _validatePath = validatePath;
        _workspace = workspace;
        _previewStore = previewStore;
    }

    public async Task<RefactoringPreviewDto> PreviewMoveTypeToFileAsync(
        string workspaceId, string sourceFilePath, string typeName, string? targetFilePath, CancellationToken ct)
    {
        var solution = _workspace.GetCurrentSolution(workspaceId);
        var sourceDocument = SymbolResolver.FindDocument(solution, sourceFilePath)
            ?? throw new PublicInvalidOperationException("Source document was not found in the workspace. Use workspace_list and document lookup tools to select a loaded C# source file.");

        var sourceRoot = await sourceDocument.GetSyntaxRootAsync(ct).ConfigureAwait(false) as CompilationUnitSyntax
            ?? throw new PublicInvalidOperationException("Source document must be a C# compilation unit. Select a C# source file and retry.");

        var typeDecl = SelectDeclarationToMove(sourceRoot, typeName);
        await ValidateMoveContextAsync(sourceDocument, sourceRoot, typeDecl, ct).ConfigureAwait(false);
        var targetPath = ResolveTargetPath(sourceDocument, typeName, targetFilePath);
        var (newSolution, targetFileName) = await PlanTargetDocumentAsync(
            sourceDocument, sourceRoot, typeDecl, targetPath, ct).ConfigureAwait(false);

        // Compute diff
        var changes = await SolutionDiffHelper.ComputeChangesAsync(solution, newSolution, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var description = $"Move type '{typeName}' to {targetFileName}";
        // ResolveTargetPath already threw for a workspace document; this covers a file only on disk.
        if (await DestinationFileCollision.IsOccupiedWithinRootsAsync(
                _validatePath, workspaceId, solution, targetPath, ct).ConfigureAwait(false))
        {
            return new RefactoringPreviewDto(
                string.Empty,
                $"Cannot move type '{typeName}'",
                [],
                Warnings: null,
                GuidanceMessage: "Cannot move: the target file already exists on disk. " +
                    "Choose a different targetFilePath and preview again.");
        }

        if (WorkspaceWritePath.AddsDocumentWrittenElsewhere(newSolution.GetChanges(solution)))
        {
            return WorkspaceWritePath.RefusedPreview();
        }

        if (NewDocumentCompileCoverage.Refusal(
                _workspace, workspaceId, solution, sourceDocument.FilePath!, [targetPath],
                sourceDocument.Project.FilePath, ct) is { } uncovered)
        {
            return uncovered;
        }

        var token = _previewStore.Store(
            workspaceId,
            newSolution,
            _workspace.GetCurrentVersion(workspaceId),
            description,
            changes,
            PreviewKind.MoveTypeToFile);

        return new RefactoringPreviewDto(token, description, changes, null);
    }

    private static MemberDeclarationSyntax SelectDeclarationToMove(CompilationUnitSyntax sourceRoot, string typeName)
    {
        var declarations = sourceRoot.DescendantNodes()
            .Where(n => NamespaceMemberClassifier.GetTypeLikeName(n) == typeName)
            .ToArray();

        if (declarations.Length > 1)
            throw new PublicInvalidOperationException("Type name is ambiguous in the source document. Use document_symbols to select a file with one matching declaration.");

        var declaration = declarations.SingleOrDefault();
        if (declaration is not null && declaration.Parent is not (CompilationUnitSyntax or BaseNamespaceDeclarationSyntax))
            throw new PublicInvalidOperationException("Nested types cannot be moved to a top-level file without changing their identity. Select a top-level declaration with document_symbols.");

        // Every type-like kind moves: class, struct, record, interface, enum (a BaseTypeDeclarationSyntax)
        // and delegate (a plain MemberDeclarationSyntax). The lookup above only matches those kinds.
        var typeDecl = declaration as MemberDeclarationSyntax
            ?? throw new PublicInvalidOperationException("Type was not found in the source document. Use document_symbols to select a declaration from that file.");

        // Validate source file has more than one type (otherwise move is pointless)
        var typeCount = sourceRoot.DescendantNodes().Count(NamespaceMemberClassifier.IsDirectNamespaceMember);
        if (typeCount < 2)
        {
            throw new PublicInvalidOperationException(
                "Source file contains only one top-level type. " +
                "To move or rename the file, use move_file_preview instead. " +
                "move_type_to_file_preview is for extracting one type out of a file that contains multiple top-level types.");
        }

        return typeDecl;
    }

    private static string ResolveTargetPath(Document sourceDocument, string typeName, string? targetFilePath)
    {
        var sourceDir = Path.GetDirectoryName(sourceDocument.FilePath)
            ?? throw new PublicInvalidOperationException("Source document must have an on-disk path. Select a saved C# source file and retry.");
        var resolvedTargetPath = targetFilePath ?? Path.Combine(sourceDir, $"{typeName}.cs");
        resolvedTargetPath = Path.GetFullPath(resolvedTargetPath);

        // Check if target file already exists in the solution
        if (sourceDocument.Project.Solution.Projects.SelectMany(p => p.Documents)
            .Any(d => d.FilePath is not null &&
                      string.Equals(Path.GetFullPath(d.FilePath), resolvedTargetPath, StringComparison.OrdinalIgnoreCase)))
        {
            throw new PublicInvalidOperationException("Target file already exists in the workspace. Choose a different targetFilePath and retry.");
        }

        return resolvedTargetPath;
    }

    private static async Task<(Solution Solution, string TargetFileName)> PlanTargetDocumentAsync(
        Document sourceDocument,
        CompilationUnitSyntax sourceRoot,
        MemberDeclarationSyntax typeDecl,
        string resolvedTargetPath,
        CancellationToken ct)
    {
        var newFileRoot = CreateMovedCompilationUnit(sourceRoot, typeDecl);

        // NormalizeWhitespace() can introduce a stray leading blank line and may inflate the
        // separator between the using block and the first member. Canonicalize both before
        // serializing to disk.
        newFileRoot = TriviaNormalizationHelper.NormalizeLeadingTrivia(newFileRoot);
        newFileRoot = TriviaNormalizationHelper.NormalizeUsingToMemberSeparator(newFileRoot);

        // Remove the type from the source file
        var updatedSourceRoot = sourceRoot.RemoveNode(typeDecl, SyntaxRemoveOptions.KeepLeadingTrivia)
            ?? throw InvalidOperationErrors.Internal("Removing a type unexpectedly removed its compilation unit.");

        // Apply changes to solution
        var newSolution = sourceDocument.Project.Solution.WithDocumentSyntaxRoot(sourceDocument.Id, updatedSourceRoot);

        // Keep MSBuildWorkspace's document path consistent with the explicit disk write.
        var targetFileName = Path.GetFileName(resolvedTargetPath);
        var newFileText = newFileRoot.ToFullString();
        var targetProject = newSolution.GetProject(sourceDocument.Project.Id)
            ?? throw InvalidOperationErrors.Internal("The source project disappeared while preparing the type move.");
        var folders = ProjectMetadataParser.ComputeDocumentFolders(targetProject.FilePath, resolvedTargetPath);
        var newDocument = targetProject.AddDocument(targetFileName, newFileText, folders: folders, filePath: resolvedTargetPath);
        newSolution = newDocument.Project.Solution;

        // Remove unnecessary usings from the new file by checking for CS8019 diagnostics
        newSolution = await RemoveUnusedUsingsAsync(newSolution, newDocument.Id, ct).ConfigureAwait(false);
        return (newSolution, targetFileName);
    }

    private static async Task ValidateMoveContextAsync(
        Document document, CompilationUnitSyntax root, MemberDeclarationSyntax declaration, CancellationToken ct)
    {
        // Directive trivia can belong to siblings or namespace braces. Copying/removing
        // a declaration cannot safely reconstruct that context or paired directives.
        if (root.ContainsDirectives)
            throw new PublicInvalidOperationException("Source contains compiler directives whose context cannot be preserved by this type move. Move the whole file with move_file_preview or isolate the declaration's directive context first.");

        var model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false)
            ?? throw new PublicInvalidOperationException("Source semantic information is unavailable. Reload the workspace and retry the type move.");

        if (ContainsFileLocalType(model.GetDeclaredSymbol(declaration, ct) as ITypeSymbol))
            throw new PublicInvalidOperationException("File-local types cannot move to another file without changing their identity. Use move_file_preview to move the whole file.");

        // Imports are copied with the declaration, even when their names are unused.
        // A file-local alias or static import cannot bind in the destination tree.
        var imports = root.Usings.Where(u => !u.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword))
            .Concat(declaration.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().SelectMany(n => n.Usings));
        var expressions = declaration.DescendantNodes().OfType<ExpressionSyntax>()
            .Concat(imports.SelectMany(u => u.DescendantNodes().OfType<ExpressionSyntax>()));
        foreach (var expression in expressions)
        {
            ct.ThrowIfCancellationRequested();
            var symbol = model.GetSymbolInfo(expression, ct).Symbol;
            var type = symbol as ITypeSymbol ?? symbol?.ContainingType;
            if (ContainsFileLocalType(type) || ContainsFileLocalType(model.GetTypeInfo(expression, ct).Type))
                throw new PublicInvalidOperationException("Type depends on a file-local symbol that would be inaccessible after the move. Keep these declarations in the same file or remove the file-local dependency first.");
        }
    }

    private static bool ContainsFileLocalType(ITypeSymbol? type) => type switch
    {
        INamedTypeSymbol named => named.IsFileLocal || ContainsFileLocalType(named.ContainingType)
            || named.TypeArguments.Any(ContainsFileLocalType),
        IArrayTypeSymbol array => ContainsFileLocalType(array.ElementType),
        IPointerTypeSymbol pointer => ContainsFileLocalType(pointer.PointedAtType),
        IFunctionPointerTypeSymbol pointer => ContainsFileLocalType(pointer.Signature.ReturnType)
            || pointer.Signature.Parameters.Any(p => ContainsFileLocalType(p.Type)),
        _ => false,
    };

    private static CompilationUnitSyntax CreateMovedCompilationUnit(
        CompilationUnitSyntax sourceRoot, MemberDeclarationSyntax typeDecl)
    {
        // Keep each namespace scope intact: flattening names or hoisting imports changes
        // alias, relative namespace, static import, and extern-alias binding.
        MemberDeclarationSyntax member = typeDecl;
        foreach (var scope in typeDecl.Ancestors().OfType<BaseNamespaceDeclarationSyntax>())
            member = scope.WithMembers(SyntaxFactory.SingletonList(member));

        // Global (including implicit) usings already cover every document in this project.
        return SyntaxFactory.CompilationUnit()
            .WithExterns(sourceRoot.Externs)
            .WithUsings(SyntaxFactory.List(sourceRoot.Usings.Where(u => !u.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword))))
            .WithMembers(SyntaxFactory.SingletonList(member))
            .NormalizeWhitespace();
    }

    internal static async Task<Solution> RemoveUnusedUsingsAsync(Solution solution, DocumentId documentId, CancellationToken ct)
    {
        var document = solution.GetDocument(documentId);
        if (document is null) return solution;

        var compilation = await document.Project.GetCompilationAsync(ct).ConfigureAwait(false);
        if (compilation is null) return solution;

        var tree = await document.GetSyntaxTreeAsync(ct).ConfigureAwait(false);
        var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
        if (tree is null || root is null) return solution;

        var unusedUsings = compilation.GetDiagnostics(ct)
            .Where(d => d.Id == "CS8019" && d.Location.SourceTree == tree)
            .Select(d => root.FindNode(d.Location.SourceSpan))
            .OfType<UsingDirectiveSyntax>()
            .Distinct()
            .ToList();

        if (unusedUsings.Count > 0)
        {
            root = TriviaNormalizationHelper.RemoveUnusedUsings(root, unusedUsings);
            solution = solution.WithDocumentSyntaxRoot(documentId, root);
        }
        // Fail before publishing a preview; cancellation and unexpected failures retain
        // their identity for the host's established error/diagnostic boundary.
        return solution;
    }
}
