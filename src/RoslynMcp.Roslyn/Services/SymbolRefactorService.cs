using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Text;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Contracts;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Roslyn.Services;

/// <summary>
/// Walks the supplied operation list sequentially. Each operation
/// produces a delta against the accumulating Solution; the final file mutations are stored
/// once via <see cref="ICompositePreviewStore"/> so a single token covers the whole batch.
///
/// <para>
/// Operations are atomic at preview time: the first op that fails aborts the entire preview
/// (no partial token is issued). Order matters — later ops see the rewritten text from earlier
/// ops, which is documented in the operation kind table on <see cref="ISymbolRefactorService"/>.
/// </para>
/// </summary>
public sealed class SymbolRefactorService : ISymbolRefactorService
{
    private const int MaxOperations = 25;
    private const int MaxFilesAffected = 500;

    private readonly IWorkspaceManager _workspace;
    private readonly ICompositePreviewStore _compositePreviewStore;
    private readonly SanctionedPathValidator _validatePath;

    // symbol-refactor-preview-auto-applies-without-explicit-apply-call: in-memory
    // composite chaining needs the concrete services' Solution-threading overloads.
    private readonly RefactoringService _refactoringServiceConcrete;
    private readonly EditService _editServiceConcrete;
    private readonly RestructureService _restructureServiceConcrete;

    public SymbolRefactorService(
        IWorkspaceManager workspace,
        RefactoringService refactoringService,
        EditService editService,
        RestructureService restructureService,
        ICompositePreviewStore compositePreviewStore,
        SanctionedPathValidator validatePath)
    {
        _validatePath = validatePath;
        _workspace = workspace;
        _compositePreviewStore = compositePreviewStore;
        _refactoringServiceConcrete = refactoringService;
        _editServiceConcrete = editService;
        _restructureServiceConcrete = restructureService;
    }

    /// <summary>
    /// Chains rename / edit / restructure operations in-memory and stores the accumulated
    /// per-file mutations under one composite-preview token. The pre-fix implementation
    /// auto-applied each sub-operation's preview to disk between steps so the next step's
    /// service call could read the rewritten state from the live workspace — a side-effect
    /// that wrote files and recorded ledger entries before the agent ever called
    /// <c>apply_composite</c> (gh #770). The current implementation threads a single
    /// <see cref="Solution"/> snapshot through the loop via the concrete services'
    /// <c>Preview*OnSolutionAsync</c> internal overloads, so no disk write or change-tracker
    /// entry occurs at preview time. The composite token is stored in
    /// <see cref="ICompositePreviewStore"/> (NOT <see cref="IPreviewStore"/>) so that
    /// <c>apply_composite</c>'s file-mutation replay path can redeem it.
    /// </summary>
    public async Task<RefactoringPreviewDto> PreviewAsync(
        string workspaceId, IReadOnlyList<SymbolRefactorOperation> operations, CancellationToken ct)
    {
        if (operations is null || operations.Count == 0)
            throw new PublicInvalidOperationException("symbol_refactor_preview requires at least one operation.");
        if (operations.Count > MaxOperations)
            throw new PublicInvalidOperationException(
                $"symbol_refactor_preview accepts at most {MaxOperations} operations per call.");

        var touchedPaths = new HashSet<string>(FileSystemPath.Comparer);
        var descriptions = new List<string>();
        var initialSolution = _workspace.GetCurrentSolution(workspaceId);
        var accumulator = initialSolution;

        for (var i = 0; i < operations.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var op = operations[i];
            try
            {
                if (op is null)
                    throw new PublicArgumentException("Each operation must be non-null.", nameof(operations));

                var (nextSolution, stepDescription) =
                    await ExecuteOperationOnSolutionAsync(accumulator, op, ct).ConfigureAwait(false);

                descriptions.Add($"[{i + 1}/{operations.Count}] {op.Kind}: {stepDescription}");
                var stepPaths = CompositeSolutionMutationPlanner.GetTouchedPaths(accumulator, nextSolution)
                    .Select(Path.GetFullPath).Distinct(FileSystemPath.Comparer).ToArray();
                touchedPaths.UnionWith(stepPaths);
                if (touchedPaths.Count > MaxFilesAffected) break;

                accumulator = await CompositeSolutionMutationPlanner.PropagateLinkedEditsAsync(accumulator, nextSolution, stepPaths, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IPublicMessageException refusal)
            {
                throw new PublicInvalidOperationException(
                    $"symbol_refactor_preview operation #{i + 1} failed: {refusal.PublicMessage}", ex);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new InvalidOperationException(
                    $"symbol_refactor_preview operation #{i + 1} ({op.Kind}) failed: {ex.Message}", ex);
            }
        }

        if (touchedPaths.Count > MaxFilesAffected)
        {
            throw new PublicInvalidOperationException(
                $"symbol_refactor_preview exceeded the {MaxFilesAffected}-file diff cap. Split the operation list.");
        }

        // Materialize the accumulated solution delta as file intents for apply_composite.
        var edits = await CompositeSolutionMutationPlanner.BuildAsync(initialSolution, accumulator, [], ct).ConfigureAwait(false);
        var changes = CompositeSolutionMutationPlanner.RenderReview(edits, ct);
        var mutations = edits.Select(edit => edit.Mutation).ToArray();

        var description = "Composite refactor:\n  " + string.Join("\n  ", descriptions);
        var token = _compositePreviewStore.Store(
            workspaceId, _workspace.GetCurrentVersion(workspaceId), description, mutations);

        return new RefactoringPreviewDto(
            PreviewToken: token,
            Description: description,
            Changes: changes,
            Warnings: null);
    }

    private async Task<(Solution NewSolution, string Description)>
        ExecuteOperationOnSolutionAsync(Solution inputSolution, SymbolRefactorOperation op, CancellationToken ct)
    {
        return op.Kind?.ToLowerInvariant() switch
        {
            "rename" => await ExecuteRenameOnSolutionAsync(inputSolution, op, ct).ConfigureAwait(false),
            "edit" => await ExecuteEditOnSolutionAsync(inputSolution, op, ct).ConfigureAwait(false),
            "restructure" => await ExecuteRestructureOnSolutionAsync(inputSolution, op, ct).ConfigureAwait(false),
            _ => throw new PublicArgumentException(
                "Unsupported operation Kind. Valid kinds: rename, edit, restructure.", nameof(op.Kind)),
        };
    }

    private Task<(Solution NewSolution, string Description)>
        ExecuteRenameOnSolutionAsync(Solution inputSolution, SymbolRefactorOperation op, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(op.NewName))
            throw new PublicArgumentException("kind='rename' requires NewName.", nameof(op.NewName));
        var locator = new SymbolLocator(op.FilePath, op.Line, op.Column, op.SymbolHandle, op.MetadataName);
        locator.Validate();
        return _refactoringServiceConcrete.PreviewRenameOnSolutionAsync(inputSolution, locator, op.NewName, ct);
    }

    private async Task<(Solution NewSolution, string Description)>
        ExecuteEditOnSolutionAsync(Solution inputSolution, SymbolRefactorOperation op, CancellationToken ct)
    {
        if (op.FileEdits is null || op.FileEdits.Count == 0)
            throw new PublicArgumentException("kind='edit' requires FileEdits.", nameof(op.FileEdits));
        var (solution, _, description) = await _editServiceConcrete.PreviewMultiFileTextEditsOnSolutionAsync(
            inputSolution, op.FileEdits, ct, skipSyntaxCheck: false).ConfigureAwait(false);
        return (solution, description);
    }

    private async Task<(Solution NewSolution, string Description)>
        ExecuteRestructureOnSolutionAsync(Solution inputSolution, SymbolRefactorOperation op, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(op.Pattern))
            throw new PublicArgumentException("kind='restructure' requires a non-empty Pattern.", nameof(op.Pattern));
        if (op.Goal is null)
            throw new PublicArgumentException("kind='restructure' requires Goal.", nameof(op.Goal));
        var (solution, _, description) = await _restructureServiceConcrete.PreviewRestructureOnSolutionAsync(
            inputSolution, op.Pattern, op.Goal,
            new RestructureScope(op.ScopeFilePath, op.ScopeProjectName), ct).ConfigureAwait(false);
        return (solution, description);
    }

    /// <summary>
    /// Splits <paramref name="sourceType"/> into partition classes and rewrites it into a forwarding
    /// facade that keeps its constructor signature and creates the partitions itself, in one
    /// composite preview. DI registrations are not touched.
    /// </summary>
    public async Task<RefactoringPreviewDto> PreviewSplitServiceWithDiAsync(
        string workspaceId,
        string sourceFilePath,
        string sourceType,
        IReadOnlyList<SplitServicePartition> partitions,
        CancellationToken ct)
    {
        ValidateSplitServiceArgs(sourceFilePath, sourceType, partitions);

        var context = await ResolveSplitServiceContextAsync(workspaceId, sourceFilePath, sourceType, partitions, ct).ConfigureAwait(false);

        var edits = new List<CompositeSolutionMutationPlanner.FileEdit>();

        await EmitPartitionFilesAsync(workspaceId, context, partitions, edits, ct).ConfigureAwait(false);
        await EmitFacadeFileAsync(context, sourceFilePath, sourceType, partitions, edits, ct).ConfigureAwait(false);

        var description = $"Split service '{sourceType}' into {partitions.Count} partition(s) with forwarding facade";
        // Refuses, before a token exists, a diff that cannot show every write.
        var changes = CompositeSolutionMutationPlanner.RenderReview(edits, ct);
        var token = _compositePreviewStore.Store(workspaceId, _workspace.GetCurrentVersion(workspaceId), description,
            edits.Select(edit => edit.Mutation).ToArray());

        return new RefactoringPreviewDto(
            PreviewToken: token,
            Description: description,
            Changes: changes,
            Warnings: null);
    }

    private static void ValidateSplitServiceArgs(string sourceFilePath, string sourceType, IReadOnlyList<SplitServicePartition> partitions)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath))
            throw new PublicArgumentException("sourceFilePath is required.", nameof(sourceFilePath));
        if (string.IsNullOrWhiteSpace(sourceType))
            throw new PublicArgumentException("sourceType is required.", nameof(sourceType));
        if (partitions is null || partitions.Count == 0)
            throw new PublicArgumentException("At least one partition is required.", nameof(partitions));
        if (partitions.Any(partition => partition is null || string.IsNullOrWhiteSpace(partition.TypeName)
            || partition.MemberNames is null || partition.MemberNames.Count == 0
            || partition.MemberNames.Any(string.IsNullOrWhiteSpace)))
            throw new PublicArgumentException("Each partition must be non-null and requires TypeName and at least one non-empty MemberName.", nameof(partitions));

        foreach (var partition in partitions)
        {
            IdentifierValidation.ThrowIfInvalidPublicIdentifier(partition.TypeName, nameof(partitions), allowContextualKeywords: false);
        }

        var duplicatedMembers = partitions
            .SelectMany(partition => partition.MemberNames)
            .GroupBy(memberName => memberName, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToArray();
        if (duplicatedMembers.Length > 0)
        {
            throw new PublicArgumentException(
                "Each member must appear in exactly one partition; remove duplicate member assignments.",
                nameof(partitions));
        }
    }

    /// <summary>
    /// Resolved context for a split-service preview: the target type declaration, its methods
    /// and fields, the per-member partition mapping, and formatting scaffolding (namespace,
    /// directory, usings). Field declarations are needed so that partition files include any
    /// instance fields referenced by their migrated methods (split-service-with-di-broken-output).
    /// </summary>
    private sealed record SplitServiceContext(
        Document Document,
        CompilationUnitSyntax Root,
        TypeDeclarationSyntax TypeDeclaration,
        IReadOnlyList<MethodDeclarationSyntax> MethodDeclarations,
        IReadOnlyList<FieldDeclarationSyntax> FieldDeclarations,
        IReadOnlyDictionary<string, SplitServicePartition> MemberToPartition,
        IReadOnlyList<ConstructorInjection> ConstructorInjections,
        NamespaceHeader Namespace,
        string SourceDirectory,
        SyntaxList<ExternAliasDirectiveSyntax> Externs,
        SyntaxList<UsingDirectiveSyntax> Usings,
        IReadOnlyList<SyntaxTrivia> ImportsTail,
        SemanticModel SemanticModel);

    /// <summary>
    /// One <c>field = parameter</c> copy from the source type's constructor, in statement order.
    /// <see cref="Value"/> is the original right-hand side, so a <c>?? throw</c> guard survives.
    /// <see cref="CopyName"/> names the local and the partition constructor parameter that carry
    /// the value into a partition.
    /// </summary>
    private sealed record ConstructorInjection(
        SyntaxToken Field,
        TypeSyntax FieldType,
        ExpressionSyntax Value,
        StatementSyntax Statement,
        string CopyName);

    private async Task<SplitServiceContext> ResolveSplitServiceContextAsync(
        string workspaceId,
        string sourceFilePath,
        string sourceType,
        IReadOnlyList<SplitServicePartition> partitions,
        CancellationToken ct)
    {
        var solution = _workspace.GetCurrentSolution(workspaceId);
        var document = SymbolResolver.FindDocument(solution, sourceFilePath)
            ?? throw new PublicInvalidOperationException(
                "Document not found in the workspace: check sourceFilePath, or call workspace_reload if the file is new.");
        var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false) as CompilationUnitSyntax
            ?? throw new PublicInvalidOperationException("Source document must be a C# compilation unit.");
        var typeDeclaration = root.DescendantNodes().OfType<TypeDeclarationSyntax>()
            .FirstOrDefault(candidate => string.Equals(candidate.Identifier.ValueText, sourceType, StringComparison.Ordinal))
            ?? throw new PublicInvalidOperationException("The type named by sourceType was not found in the source file.");

        // Validate every requested member exists and is a method (facade forwarding supports
        // methods cleanly; we keep the first version intentionally method-only to avoid writing
        // a richer generator for properties / fields in scope).
        var methodDeclarations = typeDeclaration.Members.OfType<MethodDeclarationSyntax>().ToArray();

        // split-service-with-di-broken-output: also collect instance field declarations so each
        // partition file can migrate the fields its methods reference. Without this, partition
        // classes emit field-less and any `_field.Member(...)` reference in the migrated method
        // body fails to compile (gh #766).
        var fieldDeclarations = typeDeclaration.Members.OfType<FieldDeclarationSyntax>()
            .Where(field => !field.Modifiers.Any(token => token.IsKind(SyntaxKind.StaticKeyword)))
            .ToArray();

        var memberToPartition = new Dictionary<string, SplitServicePartition>(StringComparer.Ordinal);
        foreach (var partition in partitions)
        {
            foreach (var memberName in partition.MemberNames)
            {
                memberToPartition[memberName] = partition;
            }
        }

        var methodNames = methodDeclarations.Select(method => method.Identifier.ValueText).ToHashSet(StringComparer.Ordinal);
        var missingMembers = partitions
            .SelectMany((partition, partitionIndex) => partition.MemberNames.Select(
                (name, memberIndex) => (Name: name, Position: $"partitions[{partitionIndex}].memberNames[{memberIndex}]")))
            .Where(member => !methodNames.Contains(member.Name))
            .Select(member => member.Position)
            .ToArray();
        if (missingMembers.Length > 0)
        {
            throw new PublicInvalidOperationException(
                $"Method(s) not found on '{sourceType}': {string.Join(", ", missingMembers)}.");
        }

        // Another part of a partial type may declare constructors and members this declaration
        // cannot see, so the facade would end up with two constructors or clashing members.
        if (typeDeclaration.Modifiers.Any(token => token.IsKind(SyntaxKind.PartialKeyword)))
        {
            throw new PublicInvalidOperationException(
                $"'{sourceType}' is a partial type, which split_service_with_di_preview does not support: another part may declare " +
                "constructors or members the facade would duplicate. Merge the parts into one declaration, then split.");
        }

        // The facade rewrites the one instance constructor's body. A primary constructor or a chained
        // `: base(...)` / `: this(...)` initializer is not supported.
        if (typeDeclaration.ParameterList is not null)
        {
            throw new PublicInvalidOperationException(
                $"'{sourceType}' declares a primary constructor, which split_service_with_di_preview does not support. " +
                "Convert it to a regular constructor, then split.");
        }

        var chainedConstructor = typeDeclaration.Members.OfType<ConstructorDeclarationSyntax>()
            .FirstOrDefault(ctor => !IsStatic(ctor.Modifiers) && ctor.Initializer is { } initializer &&
                (initializer.IsKind(SyntaxKind.ThisConstructorInitializer) || initializer.ArgumentList.Arguments.Count > 0));
        if (chainedConstructor is not null)
        {
            throw new PublicInvalidOperationException(
                $"A constructor of '{sourceType}' chains to '{chainedConstructor.Initializer!.ThisOrBaseKeyword.ValueText}(...)', which " +
                "split_service_with_di_preview cannot carry onto the facade constructor. Remove the chained initializer, then split.");
        }

        RefuseSourceMembersNamedLikeFacadeFields(typeDeclaration, sourceType, partitions);

        var constructorInjections = CollectConstructorInjections(typeDeclaration, sourceType, fieldDeclarations);

        var sourceDirectory = Path.GetDirectoryName(sourceFilePath)
            ?? throw new InvalidOperationException($"Source file '{sourceFilePath}' must have a parent directory.");

        var namespaceHeader = NamespaceMemberClassifier.ReadContainingNamespaceHeader(typeDeclaration);
        if (namespaceHeader.Unrepresentable)
        {
            throw new PublicInvalidOperationException(NamespaceHeader.RefusalMessage);
        }

        var (externs, usings, importsTail) = TriviaNormalizationHelper.CopyFileImports(root);

        return new SplitServiceContext(
            document,
            root,
            typeDeclaration,
            methodDeclarations,
            fieldDeclarations,
            memberToPartition,
            constructorInjections,
            namespaceHeader,
            sourceDirectory,
            externs,
            usings,
            importsTail,
            await document.GetSemanticModelAsync(ct).ConfigureAwait(false)
                ?? throw InvalidOperationErrors.Internal("The split-service source document has no semantic model."));
    }

    // 1) Create partition files. Each partition file emits the requested methods PLUS any
    //    instance fields those methods reference (split-service-with-di-broken-output). When
    //    the source constructor copied parameters into any of those fields, BuildPartitionFile
    //    also emits a constructor reproducing exactly those copies.
    private async Task EmitPartitionFilesAsync(
        string workspaceId,
        SplitServiceContext context,
        IReadOnlyList<SplitServicePartition> partitions,
        List<CompositeSolutionMutationPlanner.FileEdit> edits,
        CancellationToken ct)
    {
        var receivingOptions = ReceivingNamespaceFactory.RequireCSharpOptions(context.Document.Project.ParseOptions);
        // Ignores case on every platform: `Foo` and `foo` would both declare the facade field `_foo` (CS0102).
        var claimedPartitionFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var partition in partitions)
        {
            var rawPartitionMethods = context.MethodDeclarations
                .Where(method => partition.MemberNames.Contains(method.Identifier.ValueText, StringComparer.Ordinal))
                .ToArray();

            var partitionMethods = rawPartitionMethods
                .Select(method => NormalizeForPartition(method))
                .ToArray();

            var referencedFields = ResolveFieldsReferencedByMethods(context.FieldDeclarations, rawPartitionMethods);

            var partitionFilePath = Path.Combine(context.SourceDirectory, $"{partition.TypeName}.cs");
            await RefusePartitionFileCollisionAsync(
                workspaceId, context, partition.TypeName, partitionFilePath, claimedPartitionFiles, ct).ConfigureAwait(false);
            var referencedNames = DeclaredNames(referencedFields);
            var partitionInjections = context.ConstructorInjections
                .Where(injection => referencedNames.Contains(injection.Field.ValueText))
                .ToArray();
            RefuseFieldTypesNamingNestedTypes(context.TypeDeclaration, partition.TypeName, referencedFields);

            var partitionContent = BuildPartitionFile(
                context, partition.TypeName, referencedFields, partitionInjections, partitionMethods, receivingOptions);
            edits.Add(new(new(partitionFilePath, partitionContent, CompositeFileMutationMode.Create), null));
        }
    }

    /// <summary>
    /// Walks every method body and scans descendant <see cref="IdentifierNameSyntax"/> nodes
    /// against the supplied field-name set. Any field whose declarator-name appears anywhere
    /// in a method body is included in the returned set so the partition can carry it.
    /// </summary>
    private static IReadOnlyList<FieldDeclarationSyntax> ResolveFieldsReferencedByMethods(
        IReadOnlyList<FieldDeclarationSyntax> candidateFields,
        IReadOnlyList<MethodDeclarationSyntax> methods)
    {
        if (candidateFields.Count == 0 || methods.Count == 0)
        {
            return Array.Empty<FieldDeclarationSyntax>();
        }

        // Index every field by each declarator name so a multi-declarator field (`int x, y;`)
        // is matched when either name appears in a method body.
        var nameToField = new Dictionary<string, FieldDeclarationSyntax>(StringComparer.Ordinal);
        foreach (var field in candidateFields)
        {
            foreach (var declarator in field.Declaration.Variables)
            {
                nameToField[declarator.Identifier.ValueText] = field;
            }
        }

        var referenced = new HashSet<FieldDeclarationSyntax>();
        foreach (var method in methods)
        {
            foreach (var identifier in method.DescendantNodes().OfType<IdentifierNameSyntax>())
            {
                if (nameToField.TryGetValue(identifier.Identifier.ValueText, out var field))
                {
                    referenced.Add(field);
                }
            }
        }

        // Preserve the original declaration order so the migrated file reads top-to-bottom
        // in source order rather than a hash-randomized layout.
        return candidateFields.Where(referenced.Contains).ToArray();
    }

    // 2) Rewrite the original file: the source type becomes a forwarding facade whose
    //    members delegate to partition implementations it creates and holds in private fields.
    //    split-service-with-di-facade-drops-sibling-types: the facade replaces ONLY the source
    //    type's declaration node inside the original compilation unit, so sibling types, the
    //    type's attributes / base list / constraints, and non-method members survive. Only the
    //    synthesized nodes carry Formatter.Annotation, so unrelated formatting is untouched.
    private static async Task EmitFacadeFileAsync(
        SplitServiceContext context,
        string sourceFilePath,
        string sourceType,
        IReadOnlyList<SplitServicePartition> partitions,
        List<CompositeSolutionMutationPlanner.FileEdit> edits,
        CancellationToken ct)
    {
        var originalContent = (await context.Document.GetTextAsync(ct).ConfigureAwait(false)).ToString();
        var facadeRoot = BuildFacadeRoot(context, sourceType, partitions);

        var formattedDocument = await AnnotatedFormatting.FormatAsync(
            context.Document.WithSyntaxRoot(facadeRoot), originalContent, ct).ConfigureAwait(false);
        var facadeContent = (await formattedDocument.GetTextAsync(ct).ConfigureAwait(false)).ToString();
        // RefusePartitionFileCollisionAsync keeps every partition off the source path.
        edits.Add(new(new(sourceFilePath, facadeContent, CompositeFileMutationMode.Edit), originalContent));
    }

    /// <summary>
    /// Strips attribute lists and resets leading/trailing trivia so a migrated member (method or
    /// field) sits cleanly in the generated partition file. Attributes on the source declaration
    /// are kept on the facade's forwarding stub if the user needs them; the authoritative
    /// implementation on the partition gets a neutral decoration. Field initializers are preserved
    /// verbatim — they may carry trailing trivia we don't want to disturb
    /// (e.g. <c>= new(); // configured at construction</c>).
    /// </summary>
    private static T NormalizeForPartition<T>(T member) where T : MemberDeclarationSyntax
    {
        // WithAttributeLists on the MemberDeclarationSyntax base returns the base type; the
        // WithLeading/TrailingTrivia extensions are generic over the node type. Roslyn's Update
        // preserves the concrete runtime node type through the whole chain, so the cast back to T
        // is safe.
        return (T)member
            .WithAttributeLists(SyntaxFactory.List<AttributeListSyntax>())
            .WithLeadingTrivia(SyntaxFactory.TriviaList(SyntaxFactory.ElasticCarriageReturnLineFeed))
            .WithTrailingTrivia(SyntaxFactory.TriviaList(SyntaxFactory.ElasticCarriageReturnLineFeed));
    }

    private static string BuildPartitionFile(
        SplitServiceContext context,
        string partitionTypeName,
        IReadOnlyList<FieldDeclarationSyntax> referencedFields,
        IReadOnlyList<ConstructorInjection> partitionInjections,
        IReadOnlyList<MethodDeclarationSyntax> methods,
        CSharpParseOptions receivingOptions)
    {
        // split-service-with-di-broken-output: assemble fields + (optional) ctor + methods so the
        // partition file compiles when its migrated methods reference instance fields.
        // split-service-with-di-ctor-injection-precision: the partition constructor reproduces
        // exactly the source constructor's copies into the migrated fields. A field the source
        // constructor never assigned stays unassigned here too, rather than becoming a DI
        // parameter nothing can resolve. No copies means no constructor (implicit default).
        var partitionMembers = new List<MemberDeclarationSyntax>();
        partitionMembers.AddRange(referencedFields.Select(field => NormalizeForPartition(field)));

        if (partitionInjections.Count > 0)
        {
            partitionMembers.Add(BuildPartitionConstructor(partitionTypeName, partitionInjections));
        }

        partitionMembers.AddRange(methods);

        var classDecl = SyntaxFactory.ClassDeclaration(partitionTypeName)
            .WithModifiers(SyntaxFactory.TokenList(SyntaxFactory.Token(SyntaxKind.PublicKeyword)))
            .WithMembers(SyntaxFactory.List(partitionMembers));

        var compilationUnit = SyntaxFactory.CompilationUnit().WithExterns(context.Externs).WithUsings(context.Usings);
        var (scopedExterns, scopedTail) = TriviaNormalizationHelper.CopyNamespaceExterns(context.TypeDeclaration, context.Root);
        compilationUnit = WrapInNamespace(compilationUnit, context.Namespace.Name, scopedExterns,
            TriviaNormalizationHelper.Prefix(classDecl, scopedTail), receivingOptions);
        var wrapped = compilationUnit.Members[0];
        compilationUnit = compilationUnit.ReplaceNode(
            wrapped, TriviaNormalizationHelper.Prefix(wrapped, context.ImportsTail)).NormalizeWhitespace();
        if (context.Namespace.Text is not null)
            compilationUnit = UseConditionalHeader(compilationUnit, context, receivingOptions);
        return TriviaNormalizationHelper.CarrySymbolDefinitions(context.Root, compilationUnit)
            .ToFullString() + Environment.NewLine;
    }

    /// <summary>
    /// The partition receives each value the facade's constructor copied. <c>internal</c>: a field
    /// type less accessible than the public partition cannot appear on a public constructor (CS0051).
    /// </summary>
    private static ConstructorDeclarationSyntax BuildPartitionConstructor(
        string typeName, IReadOnlyList<ConstructorInjection> injections) =>
        SyntaxFactory.ConstructorDeclaration(typeName)
            .AddModifiers(SyntaxFactory.Token(SyntaxKind.InternalKeyword))
            .AddParameterListParameters(injections
                .Select(injection => SyntaxFactory.Parameter(SyntaxFactory.Identifier(injection.CopyName))
                    .WithType(injection.FieldType.WithoutTrivia()))
                .ToArray())
            .WithBody(SyntaxFactory.Block(injections.Select(injection =>
                AssignThisMember(injection.Field.WithoutTrivia(), SyntaxFactory.IdentifierName(injection.CopyName)))));

    private static StatementSyntax AssignThisMember(SyntaxToken member, ExpressionSyntax value) =>
        SyntaxFactory.ExpressionStatement(SyntaxFactory.AssignmentExpression(
            SyntaxKind.SimpleAssignmentExpression,
            SyntaxFactory.MemberAccessExpression(
                SyntaxKind.SimpleMemberAccessExpression,
                SyntaxFactory.ThisExpression(),
                SyntaxFactory.IdentifierName(member)),
            value));

    // The facade's private partition fields; the initializer is used when there is no source constructor.
    private static IEnumerable<MemberDeclarationSyntax> BuildPartitionFields(
        IReadOnlyList<SplitServicePartition> partitions, bool createInInitializer) =>
        partitions.Select(partition =>
        {
            var declarator = SyntaxFactory.VariableDeclarator(FacadePartitionFieldName(partition.TypeName));
            if (createInInitializer)
            {
                declarator = declarator.WithInitializer(SyntaxFactory.EqualsValueClause(
                    SyntaxFactory.ParseExpression($"new {partition.TypeName}()")));
            }

            return (MemberDeclarationSyntax)SyntaxFactory.FieldDeclaration(
                    SyntaxFactory.VariableDeclaration(SyntaxFactory.ParseTypeName(partition.TypeName))
                        .AddVariables(declarator))
                .AddModifiers(
                    SyntaxFactory.Token(SyntaxKind.PrivateKeyword),
                    SyntaxFactory.Token(SyntaxKind.ReadOnlyKeyword))
                .WithAdditionalAnnotations(Formatter.Annotation);
        });

    /// <summary>
    /// The source constructor with its signature, attributes and statement order kept. A value a
    /// partition needs is evaluated once into a local of the field's type (so a converting or boxing
    /// copy yields one instance), and the partitions are created after every original guard has run.
    /// </summary>
    private static ConstructorDeclarationSyntax BuildFacadeConstructor(
        SplitServiceContext context,
        ConstructorDeclarationSyntax original,
        IReadOnlyList<SplitServicePartition> partitions,
        IReadOnlyDictionary<string, HashSet<string>> partitionFieldNames,
        IReadOnlySet<string> retainedFieldNames)
    {
        var statements = new List<StatementSyntax>();
        foreach (var injection in context.ConstructorInjections)
        {
            var fieldName = injection.Field.ValueText;
            if (!partitionFieldNames.Values.Any(names => names.Contains(fieldName)))
            {
                statements.Add(injection.Statement);
                continue;
            }

            statements.Add(SyntaxFactory.LocalDeclarationStatement(
                    SyntaxFactory.VariableDeclaration(injection.FieldType.WithoutTrivia())
                        .AddVariables(SyntaxFactory.VariableDeclarator(injection.CopyName)
                            .WithInitializer(SyntaxFactory.EqualsValueClause(injection.Value.WithoutTrivia()))))
                .WithLeadingTrivia(injection.Statement.GetLeadingTrivia()));
            if (retainedFieldNames.Contains(fieldName))
            {
                statements.Add(AssignThisMember(injection.Field.WithoutTrivia(), SyntaxFactory.IdentifierName(injection.CopyName)));
            }
        }

        foreach (var partition in partitions)
        {
            var arguments = context.ConstructorInjections
                .Where(injection => partitionFieldNames[partition.TypeName].Contains(injection.Field.ValueText))
                .Select(injection => injection.CopyName);
            statements.Add(AssignThisMember(
                SyntaxFactory.Identifier(FacadePartitionFieldName(partition.TypeName)),
                SyntaxFactory.ParseExpression($"new {partition.TypeName}({string.Join(", ", arguments)})")));
        }

        var body = (original.Body ?? SyntaxFactory.Block()).WithStatements(SyntaxFactory.List(statements));
        return original
            .WithExpressionBody(null)
            .WithSemicolonToken(default)
            .WithBody(body)
            .WithAdditionalAnnotations(Formatter.Annotation);
    }

    private static HashSet<string> DeclaredNames(IEnumerable<FieldDeclarationSyntax> fields) =>
        fields.SelectMany(field => field.Declaration.Variables)
            .Select(declarator => declarator.Identifier.ValueText)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Builds the facade by replacing only the source type's declaration node within the
    /// original compilation unit. The type keeps its attributes, modifiers, base list,
    /// constraints, and every non-method member (constants, static members, properties,
    /// events, nested types). Changes to its members:
    /// <list type="bullet">
    /// <item>partitioned methods become forwarding stubs in their original positions;</item>
    /// <item>the instance constructor keeps its signature and also creates the partitions;</item>
    /// <item>private instance fields migrated to a partition are dropped when no retained member
    /// still references them (state belongs to the partitions).</item>
    /// </list>
    /// </summary>
    private static CompilationUnitSyntax BuildFacadeRoot(
        SplitServiceContext context,
        string sourceType,
        IReadOnlyList<SplitServicePartition> partitions)
    {
        var originalDeclaration = context.TypeDeclaration;
        var memberToPartition = context.MemberToPartition;

        var partitionedMethods = context.MethodDeclarations
            .Where(method => memberToPartition.ContainsKey(method.Identifier.ValueText))
            .ToArray();
        var migratedFieldNames = ResolveFieldsReferencedByMethods(context.FieldDeclarations, partitionedMethods)
            .SelectMany(field => field.Declaration.Variables)
            .Select(declarator => declarator.Identifier.ValueText)
            .ToHashSet(StringComparer.Ordinal);

        // Identifiers used by members that stay on the facade verbatim. A migrated field still
        // referenced here must stay too, or the retained member stops compiling.
        var identifiersInRetainedMembers = originalDeclaration.Members
            .Where(member => member switch
            {
                MethodDeclarationSyntax method => !memberToPartition.ContainsKey(method.Identifier.ValueText),
                ConstructorDeclarationSyntax ctor => IsStatic(ctor.Modifiers),
                FieldDeclarationSyntax field => !IsDroppableFacadeField(field),
                _ => true,
            })
            .SelectMany(member => member.DescendantNodes().OfType<IdentifierNameSyntax>())
            .Select(identifier => identifier.Identifier.ValueText)
            .ToHashSet(StringComparer.Ordinal);

        bool IsDroppedField(FieldDeclarationSyntax field) =>
            IsDroppableFacadeField(field) && field.Declaration.Variables.All(declarator =>
                migratedFieldNames.Contains(declarator.Identifier.ValueText) &&
                !identifiersInRetainedMembers.Contains(declarator.Identifier.ValueText));

        // Every owner of a field gets its own copy: each partition whose moved methods use it, plus
        // the facade when the field stays there (a kept member uses it, or it is non-private/static
        // and so part of the type's surface). Copies of mutable state diverge, and so do copies of
        // an initializer (`= new()` yields one object per owner, splitting locks and collections).
        // A readonly field with no initializer is safe: the facade's constructor hands every owner
        // the same value.
        var fieldOwners = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var partitionFieldNames = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var partition in partitions)
        {
            var methods = partitionedMethods
                .Where(method => memberToPartition[method.Identifier.ValueText].TypeName == partition.TypeName)
                .ToArray();
            partitionFieldNames[partition.TypeName] =
                DeclaredNames(ResolveFieldsReferencedByMethods(context.FieldDeclarations, methods));
            foreach (var name in partitionFieldNames[partition.TypeName])
            {
                if (!fieldOwners.TryGetValue(name, out var owners))
                {
                    fieldOwners[name] = owners = new HashSet<string>(StringComparer.Ordinal);
                }

                owners.Add(partition.TypeName);
            }
        }

        foreach (var field in context.FieldDeclarations.Where(field => !IsDroppedField(field)))
        {
            foreach (var declarator in field.Declaration.Variables)
            {
                if (fieldOwners.TryGetValue(declarator.Identifier.ValueText, out var owners))
                {
                    owners.Add(sourceType);
                }
            }
        }

        var duplicatedState = context.FieldDeclarations
            .Where(field => !field.Modifiers.Any(token => token.IsKind(SyntaxKind.ConstKeyword)))
            .SelectMany(field => field.Declaration.Variables.Select(declarator => (
                Name: declarator.Identifier.ValueText,
                IsShareable: field.Modifiers.Any(token => token.IsKind(SyntaxKind.ReadOnlyKeyword)) && declarator.Initializer is null)))
            .FirstOrDefault(entry => !entry.IsShareable &&
                fieldOwners.TryGetValue(entry.Name, out var owners) && owners.Count > 1);
        if (duplicatedState.Name is not null)
        {
            throw new PublicInvalidOperationException(
                $"Field '{duplicatedState.Name}' would be copied into {string.Join(" and ", fieldOwners[duplicatedState.Name].Order(StringComparer.Ordinal))}; " +
                "it is mutable or has an initializer, so each copy would hold separate state. " +
                "Move every member that uses it into the same partition, or make it a readonly field assigned from a constructor parameter.");
        }

        var retainedFieldNames = DeclaredNames(context.FieldDeclarations.Where(field => !IsDroppedField(field)));
        RefuseCopyValuesNamingMovedMembers(context, sourceType, DeclaredNames(context.FieldDeclarations.Where(IsDroppedField)));

        var hasSourceConstructor = originalDeclaration.Members.OfType<ConstructorDeclarationSyntax>()
            .Any(ctor => !IsStatic(ctor.Modifiers));
        var facadeMembers = BuildPartitionFields(partitions, createInInitializer: !hasSourceConstructor).ToList();
        // A struct with field initializers must declare a constructor (CS8983).
        if (!hasSourceConstructor &&
            originalDeclaration.Kind() is SyntaxKind.StructDeclaration or SyntaxKind.RecordStructDeclaration)
        {
            facadeMembers.Add(SyntaxFactory.ConstructorDeclaration(sourceType)
                .AddModifiers(SyntaxFactory.Token(SyntaxKind.PublicKeyword))
                .WithBody(SyntaxFactory.Block())
                .WithAdditionalAnnotations(Formatter.Annotation));
        }

        var droppedField = new SyntaxAnnotation();
        foreach (var member in originalDeclaration.Members)
        {
            switch (member)
            {
                case MethodDeclarationSyntax method
                    when memberToPartition.TryGetValue(method.Identifier.ValueText, out var partition):
                    facadeMembers.Add(BuildForwardingMethod(method, partition.TypeName)
                        .WithAttributeLists(method.AttributeLists)
                        .WithLeadingTrivia(method.GetLeadingTrivia())
                        .WithTrailingTrivia(method.GetTrailingTrivia())
                        .WithAdditionalAnnotations(Formatter.Annotation));
                    break;
                case ConstructorDeclarationSyntax ctor when !IsStatic(ctor.Modifiers):
                    facadeMembers.Add(BuildFacadeConstructor(context, ctor, partitions, partitionFieldNames, retainedFieldNames));
                    break;
                case FieldDeclarationSyntax field when IsDroppedField(field):
                    facadeMembers.Add(field.WithAdditionalAnnotations(droppedField));
                    break;
                default:
                    facadeMembers.Add(member);
                    break;
            }
        }

        // A dropped field's trivia can hold one half of a #region or #if whose other half stays.
        var facadeDeclaration = originalDeclaration.WithMembers(SyntaxFactory.List(facadeMembers));
        facadeDeclaration = facadeDeclaration.RemoveNodes(
            facadeDeclaration.GetAnnotatedNodes(droppedField), SyntaxRemoveOptions.KeepUnbalancedDirectives)!;
        return context.Root.ReplaceNode(originalDeclaration, facadeDeclaration);
    }

    /// <summary>
    /// The facade rewrites the instance constructor and hands its values to the partitions, so the
    /// split can only reproduce a single constructor that does nothing but copy parameters into
    /// instance fields (<c>_x = x;</c> or <c>_x = x ?? throw ...;</c>). Returns those copies in
    /// statement order; throws on constructor overloads and on any other constructor logic (guard
    /// clauses, computed values, property assignments, event subscriptions).
    /// </summary>
    private static List<ConstructorInjection> CollectConstructorInjections(
        TypeDeclarationSyntax typeDeclaration,
        string sourceType,
        IReadOnlyList<FieldDeclarationSyntax> instanceFields)
    {
        var injections = new List<ConstructorInjection>();
        var copiedFields = new HashSet<string>(StringComparer.Ordinal);
        var takenNames = typeDeclaration.DescendantTokens()
            .Where(token => token.IsKind(SyntaxKind.IdentifierToken))
            .Select(token => token.ValueText)
            .ToHashSet(StringComparer.Ordinal);
        var instanceConstructors = typeDeclaration.Members.OfType<ConstructorDeclarationSyntax>()
            .Where(ctor => !IsStatic(ctor.Modifiers))
            .ToArray();
        if (instanceConstructors.Length > 1)
        {
            throw new PublicInvalidOperationException(
                $"'{sourceType}' declares {instanceConstructors.Length} instance constructors; split_service_with_di_preview " +
                "rewrites a single constructor and cannot preserve an overload set. Reduce it to one constructor, then split.");
        }

        if (instanceConstructors.Length == 0)
        {
            return injections;
        }

        var ctor = instanceConstructors[0];
        // The partition construction is appended after the last statement, where a directive region
        // that closes on the brace would swallow it.
        if (ctor.DescendantTrivia().Any(trivia => trivia.SpanStart > ctor.ParameterList.SpanStart &&
                trivia.Kind() is SyntaxKind.IfDirectiveTrivia or SyntaxKind.ElifDirectiveTrivia
                    or SyntaxKind.ElseDirectiveTrivia or SyntaxKind.EndIfDirectiveTrivia))
        {
            throw new PublicInvalidOperationException(
                $"The constructor of '{sourceType}' contains preprocessor conditional directives, which " +
                "split_service_with_di_preview cannot keep around the partition construction. Remove them, then split.");
        }

        var declarators = instanceFields
            .SelectMany(field => field.Declaration.Variables)
            .ToDictionary(declarator => declarator.Identifier.ValueText, StringComparer.Ordinal);
        var parameters = ctor.ParameterList.Parameters;
        IEnumerable<(SyntaxNode Node, ExpressionSyntax? Expression)> statements = ctor.ExpressionBody is { } arrow
            ? [(arrow.Expression, arrow.Expression)]
            : (ctor.Body?.Statements ?? default).Select(
                statement => ((SyntaxNode)statement, (statement as ExpressionStatementSyntax)?.Expression));

        foreach (var (node, expression) in statements)
        {
            var parameterIndex = -1;
            var target = expression is AssignmentExpressionSyntax { RawKind: (int)SyntaxKind.SimpleAssignmentExpression } assignment &&
                (parameterIndex = CopiedParameterIndex(assignment.Right, parameters)) >= 0
                    ? assignment.Left switch
                    {
                        // An unqualified name that matches a parameter IS the parameter (`x = x;`
                        // is a CS1717 self-assignment), not a copy into a same-named field.
                        IdentifierNameSyntax identifier when CopiedParameterIndex(identifier, parameters) < 0 =>
                            identifier.Identifier.ValueText,
                        MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } access => access.Name.Identifier.ValueText,
                        _ => null,
                    }
                    : null;
            if (target is null || !declarators.TryGetValue(target, out var declarator) || copiedFields.Contains(target))
            {
                var location = node.GetLocation().GetLineSpan();
                throw new PublicInvalidOperationException(
                    $"A constructor of '{sourceType}' does more than copy parameters into fields (statement {injections.Count + 1} at " +
                    $"{Path.GetFileName(location.Path)}:{location.StartLinePosition.Line + 1}); " +
                    "split_service_with_di_preview carries only parameter-to-field copies into the facade constructor. " +
                    "Reduce the constructor to one assignment per field from a parameter, then split.");
            }

            // A partition keeps the field's initializer and also receives the constructor's value,
            // so a copy over an initializer is not reproduced; refuse it.
            if (declarator.Initializer is not null)
            {
                throw new PublicInvalidOperationException(
                    $"A constructor of '{sourceType}' assigns field '{target}', which also has an initializer; " +
                    "the split cannot reproduce an initializer overridden by the constructor. " +
                    "Remove the initializer or the constructor assignment, then split.");
            }

            copiedFields.Add(target);
            injections.Add(new ConstructorInjection(
                declarator.Identifier,
                ((VariableDeclarationSyntax)declarator.Parent!).Type,
                ((AssignmentExpressionSyntax)expression!).Right,
                node as StatementSyntax ?? SyntaxFactory.ExpressionStatement(expression!.WithoutTrivia()),
                UnusedCopyName(target, takenNames)));
        }

        return injections;
    }

    /// <summary>
    /// A copy value runs in the facade constructor before the partitions exist, and the facade no
    /// longer declares a dropped field. Refuses a value that binds to such a field or to a listed
    /// method (CS0103, CS0120, or a forwarding stub over a null partition).
    /// </summary>
    private static void RefuseCopyValuesNamingMovedMembers(
        SplitServiceContext context, string sourceType, IReadOnlySet<string> droppedFieldNames)
    {
        var declaredType = context.SemanticModel.GetDeclaredSymbol(context.TypeDeclaration);
        foreach (var injection in context.ConstructorInjections)
        {
            var moved = injection.Value.DescendantNodesAndSelf().OfType<SimpleNameSyntax>()
                .SelectMany(name =>
                {
                    var info = context.SemanticModel.GetSymbolInfo(name);
                    return info.Symbol is { } symbol ? [symbol] : info.CandidateSymbols;
                })
                .FirstOrDefault(symbol => SymbolEqualityComparer.Default.Equals(symbol.ContainingType, declaredType) &&
                    (symbol is IFieldSymbol && droppedFieldNames.Contains(symbol.Name) ||
                     symbol is IMethodSymbol && context.MemberToPartition.ContainsKey(symbol.Name)));
            if (moved is not null)
            {
                throw new PublicInvalidOperationException(
                    $"The constructor copy into '{injection.Field.ValueText}' of '{sourceType}' names '{moved.Name}', which the " +
                    "split moves off the facade. Remove that reference from the constructor, then split.");
            }
        }
    }

    // "copied" + field name, suffixed until no identifier in the source type spells it.
    private static string UnusedCopyName(string fieldName, HashSet<string> takenNames)
    {
        var stem = fieldName.TrimStart('_');
        var name = "copied" + (stem.Length == 0 ? "Value" : char.ToUpperInvariant(stem[0]) + stem[1..]);
        var candidate = name;
        for (var suffix = 2; !takenNames.Add(candidate); suffix++)
        {
            candidate = name + suffix;
        }

        return candidate;
    }

    /// <summary>
    /// Refuses a partition whose generated file would overwrite something: the source file
    /// (the facade mutation targets it), a file already on disk, a document already in the
    /// workspace, or the file of an earlier partition in the same preview (duplicate TypeName).
    /// The composite apply writes each mutation unconditionally, so a collision destroys content.
    /// </summary>
    private async Task RefusePartitionFileCollisionAsync(
        string workspaceId,
        SplitServiceContext context,
        string partitionTypeName,
        string partitionFilePath,
        Dictionary<string, string> claimedPartitionFiles,
        CancellationToken ct)
    {
        var fullPath = Path.GetFullPath(partitionFilePath);
        if (claimedPartitionFiles.TryGetValue(fullPath, out var earlier))
        {
            throw new PublicInvalidOperationException(
                $"Partitions '{earlier}' and '{partitionTypeName}' would both be written to the same file name (compared ignoring case). " +
                "Give each partition a distinct TypeName.");
        }

        claimedPartitionFiles[fullPath] = partitionTypeName;

        var sourcePath = context.Document.FilePath;
        if (sourcePath is not null && string.Equals(Path.GetFullPath(sourcePath), fullPath, FileSystemPath.Comparison))
        {
            throw new PublicInvalidOperationException(
                $"Partition '{partitionTypeName}' would be written to the source file, which the facade rewrite also targets. " +
                "Choose a partition TypeName that differs from the source file name.");
        }

        // A write destination outside the roots is refused here, before the disk is probed.
        await _validatePath(workspaceId, fullPath, ct).ConfigureAwait(false);

        DestinationFileCollision.ThrowIfOccupied(
            context.Document.Project.Solution,
            fullPath,
            $"Partition '{partitionTypeName}' would overwrite the existing file '{partitionTypeName}.cs'. " +
            "Choose an unused partition TypeName or remove the file, then split.");
    }

    /// <summary>
    /// The facade declares a private <c>_{partition}</c> field per partition; a source member with
    /// the same name would make the facade fail with CS0102. Refuses instead of emitting that.
    /// </summary>
    private static void RefuseSourceMembersNamedLikeFacadeFields(
        TypeDeclarationSyntax sourceDeclaration,
        string sourceType,
        IReadOnlyList<SplitServicePartition> partitions)
    {
        var sourceMemberNames = CollectSourceMemberNames(sourceDeclaration);
        foreach (var partition in partitions)
        {
            var fieldName = FacadePartitionFieldName(partition.TypeName);
            if (sourceMemberNames.Contains(fieldName))
            {
                throw new PublicInvalidOperationException(
                    $"'{sourceType}' already declares a member named '{fieldName}', which the facade would also declare to hold partition " +
                    $"'{partition.TypeName}' (CS0102). Rename that member or the partition type, then split.");
            }
        }
    }

    private static string FacadePartitionFieldName(string partitionTypeName) => $"_{LowerFirst(partitionTypeName)}";

    // Names of the fields, methods, properties, events, nested types and delegates a type declares.
    private static HashSet<string> CollectSourceMemberNames(TypeDeclarationSyntax declaration) =>
        declaration.Members
            .SelectMany(member => member switch
            {
                BaseFieldDeclarationSyntax field => field.Declaration.Variables.Select(declarator => declarator.Identifier.ValueText),
                MethodDeclarationSyntax method => [method.Identifier.ValueText],
                PropertyDeclarationSyntax property => [property.Identifier.ValueText],
                EventDeclarationSyntax @event => [@event.Identifier.ValueText],
                BaseTypeDeclarationSyntax nested => [nested.Identifier.ValueText],
                DelegateDeclarationSyntax @delegate => [@delegate.Identifier.ValueText],
                _ => [],
            })
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// A partition declares the migrated fields but not the source type's nested types, so a field
    /// type that names one would not compile there (CS0246).
    /// </summary>
    private static void RefuseFieldTypesNamingNestedTypes(
        TypeDeclarationSyntax sourceDeclaration,
        string partitionTypeName,
        IReadOnlyList<FieldDeclarationSyntax> migratedFields)
    {
        var nestedTypeNames = sourceDeclaration.Members
            .Select(member => member switch
            {
                BaseTypeDeclarationSyntax nested => nested.Identifier.ValueText,
                DelegateDeclarationSyntax @delegate => @delegate.Identifier.ValueText,
                _ => null,
            })
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);

        foreach (var field in migratedFields)
        {
            var nestedType = field.Declaration.Type.DescendantNodesAndSelf().OfType<SimpleNameSyntax>()
                .Select(name => name.Identifier.ValueText)
                .FirstOrDefault(nestedTypeNames.Contains);
            if (nestedType is not null)
            {
                throw new PublicInvalidOperationException(
                    $"The type of field '{field.Declaration.Variables[0].Identifier.ValueText}' names '{nestedType}', a nested type " +
                    $"of the source type that partition '{partitionTypeName}' would not contain. " +
                    "Move that type out of the source type, then split.");
            }
        }
    }

    /// <summary>
    /// Index of the constructor parameter a right-hand side copies (<c>x</c> or
    /// <c>x ?? throw ...</c>), or -1 when the value is anything else.
    /// </summary>
    private static int CopiedParameterIndex(ExpressionSyntax value, SeparatedSyntaxList<ParameterSyntax> parameters)
    {
        var copied = value switch
        {
            IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
            BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression, Left: IdentifierNameSyntax left, Right: ThrowExpressionSyntax } =>
                left.Identifier.ValueText,
            _ => null,
        };
        if (copied is null)
        {
            return -1;
        }

        for (var index = 0; index < parameters.Count; index++)
        {
            if (string.Equals(parameters[index].Identifier.ValueText, copied, StringComparison.Ordinal))
            {
                return index;
            }
        }

        return -1;
    }

    private static bool IsStatic(SyntaxTokenList modifiers) =>
        modifiers.Any(token => token.IsKind(SyntaxKind.StaticKeyword));

    // Only private (or implicitly private) mutable-state instance fields may leave the facade;
    // constants, static fields, and non-private fields are part of the type's surface.
    private static bool IsDroppableFacadeField(FieldDeclarationSyntax field) =>
        !field.Modifiers.Any(token => token.Kind() is SyntaxKind.StaticKeyword or SyntaxKind.ConstKeyword
            or SyntaxKind.PublicKeyword or SyntaxKind.ProtectedKeyword or SyntaxKind.InternalKeyword);

    private static MethodDeclarationSyntax BuildForwardingMethod(MethodDeclarationSyntax original, string partitionTypeName)
    {
        var invocation = SyntaxFactory.InvocationExpression(
            SyntaxFactory.MemberAccessExpression(
                SyntaxKind.SimpleMemberAccessExpression,
                SyntaxFactory.IdentifierName(FacadePartitionFieldName(partitionTypeName)),
                SyntaxFactory.IdentifierName(original.Identifier.ValueText)),
            SyntaxFactory.ArgumentList(SyntaxFactory.SeparatedList(
                original.ParameterList.Parameters.Select(parameter =>
                    SyntaxFactory.Argument(SyntaxFactory.IdentifierName(parameter.Identifier))))));

        var body = IsVoidReturn(original.ReturnType)
            ? SyntaxFactory.Block(SyntaxFactory.ExpressionStatement(invocation))
            : SyntaxFactory.Block(SyntaxFactory.ReturnStatement(invocation));

        // split-service-with-di-broken-output: strip `async` from the forwarding stub. The stub
        // body is a sync `return _field.Method(args)` (no `await`); copying `async` verbatim
        // from the source method triggers CS4016 on `Task` / `ValueTask` return types because
        // the compiler expects an awaited expression in an async method. Returning the Task
        // synchronously is the correct delegation pattern here — the partition method retains
        // its `async` modifier and does the awaiting; the facade simply forwards the Task.
        var modifiers = SyntaxFactory.TokenList(
            original.Modifiers.Where(token => !token.IsKind(SyntaxKind.AsyncKeyword)));

        return SyntaxFactory.MethodDeclaration(original.ReturnType, original.Identifier)
            .WithModifiers(modifiers)
            .WithTypeParameterList(original.TypeParameterList)
            .WithParameterList(original.ParameterList)
            .WithBody(body);
    }

    private static bool IsVoidReturn(TypeSyntax returnType)
    {
        return returnType is PredefinedTypeSyntax predefined &&
               predefined.Keyword.IsKind(SyntaxKind.VoidKeyword);
    }

    private static CompilationUnitSyntax WrapInNamespace(
        CompilationUnitSyntax compilationUnit,
        string namespaceName,
        SyntaxList<ExternAliasDirectiveSyntax> externs,
        MemberDeclarationSyntax member,
        CSharpParseOptions receivingOptions)
    {
        var namespaceDeclaration = ReceivingNamespaceFactory.Create(namespaceName, receivingOptions);
        if (namespaceDeclaration is null)
        {
            return compilationUnit.WithMembers(SyntaxFactory.SingletonList(member));
        }

        var nsDecl = namespaceDeclaration.WithExterns(externs).WithMembers(SyntaxFactory.SingletonList(member));
        return compilationUnit.WithMembers(SyntaxFactory.SingletonList<MemberDeclarationSyntax>(nsDecl));
    }

    /// <summary>
    /// Replaces the normalized loaded-configuration namespace header with the source's conditional
    /// one. It comes after normalization because the parsed directive lines must stay as written.
    /// </summary>
    private static CompilationUnitSyntax UseConditionalHeader(
        CompilationUnitSyntax compilationUnit, SplitServiceContext context, CSharpParseOptions receivingOptions)
    {
        var (conditional, beforeMembers) = ReceivingNamespaceFactory.CreateConditional(
            context.Namespace, TriviaNormalizationHelper.GetSymbolDefinitions(context.Root), receivingOptions);
        var normalized = compilationUnit.Members.Single();
        // A header in the global namespace of this configuration has no namespace node to replace.
        var scope = normalized as BaseNamespaceDeclarationSyntax
            ?? throw InvalidOperationErrors.Internal("A conditional namespace needs a normalized namespace to replace.");
        var externs = scope.Externs;
        var members = scope.Members;
        if (externs.Count > 0)
            externs = externs.Replace(externs[0], TriviaNormalizationHelper.Prefix(externs[0], beforeMembers));
        else
            members = members.Replace(members[0], TriviaNormalizationHelper.Prefix(members[0], beforeMembers));
        return compilationUnit.ReplaceNode(scope, TriviaNormalizationHelper
            .Prefix(conditional, scope.GetLeadingTrivia())
            .WithExterns(externs)
            .WithMembers(members));
    }

    private static string LowerFirst(string value)
    {
        return string.IsNullOrEmpty(value) ? value : char.ToLowerInvariant(value[0]) + value[1..];
    }

    // ═══════════════════════════════════════════════════════════════════════════════════
    // record-field-add-satellite-member-sync: synthesizes satellite-member edits when a
    // record/class gains a new field. Strategy:
    //   1) Resolve the target type and enumerate its existing fields/properties.
    //   2) For each existing field, scan the target type's declaring document (and the
    //      sibling types declared alongside it) for satellite-site kinds — a sibling
    //      mirror type (Snapshot/Dto/Builder) property with the same name, a Clone/With
    //      method that assigns the field, an Increment{Field} method, a ToJson-style
    //      switch case literal, etc.
    //   3) Build per-field coverage sets. Require ≥2 sibling fields with identical
    //      coverage before declaring the set as "the pattern" — keeps us conservative.
    //   4) For each pattern kind, synthesize edits at syntax-node boundaries.
    //   5) Wrap the edits into a composite-preview token so callers can apply via the
    //      same apply_composite tool used by sibling SymbolRefactor* previews.
    // ═══════════════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Satellite-site kinds the detector recognizes. Each kind corresponds to a structural
    /// pattern the user wants kept in sync when a new field is added. Names match the
    /// documented <c>InferredPattern</c> strings on <see cref="RecordFieldAddSatelliteDto"/>.
    /// </summary>
    private static class SatelliteKind
    {
        public const string SnapshotTypeField = "SnapshotType.Field";
        public const string CloneMethodBody = "CloneMethodBody";
        public const string WithMethodAssignment = "WithMethod.Assignment";
        public const string IncrementMethod = "IncrementMethod";
        public const string ToJsonCase = "ToJson.Case";
        public const string SnapshotTuple = "Snapshot.Tuple";
        public const string ResetMethodBody = "ResetMethodBody";
    }

    /// <inheritdoc />
    public async Task<RecordFieldAddSatelliteDto> PreviewRecordFieldAddWithSatellitesAsync(
        string workspaceId,
        string typeMetadataName,
        string newFieldName,
        string newFieldType,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(typeMetadataName);
        if (string.IsNullOrWhiteSpace(typeMetadataName))
            throw new PublicArgumentException("typeMetadataName is required and must be non-empty.", nameof(typeMetadataName));
        ArgumentNullException.ThrowIfNull(newFieldName);
        if (string.IsNullOrWhiteSpace(newFieldName))
            throw new PublicArgumentException("newFieldName is required and must be non-empty.", nameof(newFieldName));
        ArgumentNullException.ThrowIfNull(newFieldType);
        if (string.IsNullOrWhiteSpace(newFieldType))
            throw new PublicArgumentException("newFieldType is required and must be non-empty.", nameof(newFieldType));

        var solution = _workspace.GetCurrentSolution(workspaceId);
        var symbol = await SymbolResolver.ResolveByMetadataNameAsync(solution, typeMetadataName, ct).ConfigureAwait(false);
        if (symbol is not INamedTypeSymbol typeSymbol)
        {
            throw new KeyNotFoundException($"No type resolved for metadata name '{typeMetadataName}'.");
        }

        var newField = new NewSatelliteFieldDto(newFieldName, newFieldType);

        // Pull the primary declaration file. Satellite patterns live alongside the target
        // type (same file or same project) — we do not go cross-solution because that would
        // produce noise and slow the inference. The plan example from b-155/b-156 is a
        // single-file pattern: a struct with a counter method + a mirror snapshot struct
        // together in one file.
        var declaringSyntaxRef = typeSymbol.DeclaringSyntaxReferences.FirstOrDefault();
        if (declaringSyntaxRef is null)
        {
            return EmptyResult(typeSymbol, newField,
                "Target type has no source declaration (metadata-only).",
                "No satellite edits — target type is metadata-only.");
        }

        var syntax = await declaringSyntaxRef.GetSyntaxAsync(ct).ConfigureAwait(false);
        var declaringRoot = await syntax.SyntaxTree.GetRootAsync(ct).ConfigureAwait(false);
        var declaringTree = syntax.SyntaxTree;
        var declaringDoc = solution.GetDocument(declaringTree)
            ?? throw new InvalidOperationException($"Could not map declaring syntax tree to a Document for '{typeMetadataName}'.");

        // Existing fields = every instance field/property on the target type that has a
        // source declaration. We use the names to locate satellite sites — metadata-only
        // members cannot participate in source-text pattern-matching.
        var existingFields = ExtractExistingFieldNames(typeSymbol);
        if (existingFields.Count == 0)
        {
            return EmptyResult(typeSymbol, newField,
                "Target type has no existing fields/properties — no sibling pattern to infer from.",
                "No satellite edits — target type has no existing fields.");
        }

        // The pattern must be inferred from ≥2 sibling fields. A single-field type can't
        // establish "the pattern" because there is nothing to compare against.
        if (existingFields.Count < 2)
        {
            return EmptyResult(typeSymbol, newField,
                $"Only 1 existing field ('{existingFields[0]}') — pattern requires ≥2 sibling fields with identical satellite coverage.",
                $"No satellite edits — only 1 existing field ('{existingFields[0]}').");
        }

        // Scan the declaring document for sibling types + satellite method bodies. We
        // include the whole compilation-unit root because mirror types (Snapshot / Dto /
        // Builder) frequently live next to the target type in the same file, and the
        // plan's example explicitly mirrors this: `ParseCounters` + `ParseMetricsSnapshot`
        // in one file.
        var sourceText = await declaringTree.GetTextAsync(ct).ConfigureAwait(false);
        var semanticModel = await declaringDoc.GetSemanticModelAsync(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Could not obtain a SemanticModel for '{declaringDoc.FilePath}'.");
        var analysis = SatelliteAnalysis.Analyze(declaringRoot, typeSymbol, existingFields);

        if (analysis.InferredPattern.Count == 0)
        {
            return EmptyResult(typeSymbol, newField,
                analysis.DetectionReason,
                $"No satellite edits — {analysis.DetectionReason.ToLowerInvariant()}");
        }

        // Synthesize syntax-bound insertions. Tuple snapshots need one insertion in the
        // return signature and another in the returned expression.
        var edits = new List<RecordFieldAddSatelliteEditDto>();
        var mutationsByFile = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var filePath = declaringDoc.FilePath
            ?? throw new InvalidOperationException($"Declaring document for '{typeMetadataName}' has no file path.");
        var originalText = sourceText.ToString();
        mutationsByFile[filePath] = originalText;

        foreach (var pattern in analysis.InferredPattern)
        {
            IReadOnlyList<RecordFieldAddSatelliteEditDto> patternEdits = pattern switch
            {
                SatelliteKind.SnapshotTuple => SynthesizeSnapshotTupleEdits(analysis, newField, filePath, sourceText),
                SatelliteKind.CloneMethodBody => SynthesizeCloneAssignmentEdits(analysis, newField, filePath, sourceText, semanticModel, typeSymbol),
                SatelliteKind.ResetMethodBody => SynthesizeResetAssignmentEdits(analysis, newField, filePath, sourceText, semanticModel, typeSymbol),
                SatelliteKind.ToJsonCase => SynthesizeToJsonCaseEdits(analysis, newField, filePath, sourceText),
                _ => SynthesizeEditForPattern(pattern, analysis, newField, filePath, sourceText) is { } edit
                    ? [edit]
                    : Array.Empty<RecordFieldAddSatelliteEditDto>()
            };
            if (patternEdits.Count == 0)
            {
                return EmptyResult(typeSymbol, newField,
                    $"The inferred {pattern} satellite uses unsupported syntax; no edits were staged.",
                    $"No satellite edits — unsupported {pattern} syntax.");
            }
            edits.AddRange(patternEdits);
        }

        if (edits.Count == 0)
        {
            return EmptyResult(typeSymbol, newField,
                "Pattern inferred but no insertion anchor could be located for any pattern kind.",
                "No satellite edits — pattern inferred but no insertion anchors resolved.");
        }

        // Every DTO position is anchored to the original syntax tree. Apply from the end
        // of the original file so multiple sites on one source line cannot shift each other.
        foreach (var edit in edits.OrderByDescending(candidate =>
                     ComputeCharOffset(sourceText, candidate.Line, candidate.Column)))
        {
            var offset = ComputeCharOffset(sourceText, edit.Line, edit.Column);
            mutationsByFile[filePath] = mutationsByFile[filePath].Insert(offset, edit.NewText);
        }

        var mutations = mutationsByFile
            .Select(kvp => new CompositeFileMutation(kvp.Key, kvp.Value, CompositeFileMutationMode.Edit))
            .ToList();

        var description = $"Add '{newField.Name}' ({newField.Type}) satellite edits: {edits.Count} site(s) across {mutations.Count} file(s).";
        var token = _compositePreviewStore.Store(workspaceId, _workspace.GetCurrentVersion(workspaceId), description, mutations);

        var summary =
            $"{edits.Count} satellite edit(s) spanning {string.Join(", ", analysis.InferredPattern)}.";

        return new RecordFieldAddSatelliteDto(
            TargetTypeDisplay: typeSymbol.ToDisplayString(),
            NewField: newField,
            InferredPattern: analysis.InferredPattern,
            PatternDetectionReason: string.Empty,
            ProposedEdits: edits,
            PreviewToken: token,
            Summary: summary);
    }

    private static RecordFieldAddSatelliteDto EmptyResult(
        INamedTypeSymbol typeSymbol,
        NewSatelliteFieldDto newField,
        string reason,
        string summary)
    {
        return new RecordFieldAddSatelliteDto(
            TargetTypeDisplay: typeSymbol.ToDisplayString(),
            NewField: newField,
            InferredPattern: Array.Empty<string>(),
            PatternDetectionReason: reason,
            ProposedEdits: Array.Empty<RecordFieldAddSatelliteEditDto>(),
            PreviewToken: null,
            Summary: summary);
    }

    private static IReadOnlyList<string> ExtractExistingFieldNames(INamedTypeSymbol typeSymbol)
    {
        // Include both properties (the canonical source-declared name for positional record
        // parameters and `{ get; init; }` properties) and instance fields. Skip compiler-
        // generated, static, and private-implementation members — the pattern cares about
        // the visible surface.
        var names = new List<string>();
        foreach (var member in typeSymbol.GetMembers())
        {
            if (member.IsImplicitlyDeclared || member.IsStatic) continue;
            switch (member)
            {
                case IPropertySymbol prop when prop.DeclaredAccessibility == Accessibility.Public:
                    names.Add(prop.Name);
                    break;
                case IFieldSymbol field when field.DeclaredAccessibility == Accessibility.Public &&
                                              !field.Name.StartsWith('<'):
                    names.Add(field.Name);
                    break;
            }
        }
        // Deduplicate while preserving declaration order — record primary ctor params also
        // surface as auto-properties in InstanceMembers, but GetMembers sometimes reports
        // backing fields. Canonical field-name list is what we need.
        return names.Distinct(StringComparer.Ordinal).ToList();
    }

    private static RecordFieldAddSatelliteEditDto? SynthesizeEditForPattern(
        string patternKind,
        SatelliteAnalysis analysis,
        NewSatelliteFieldDto newField,
        string filePath,
        SourceText sourceText)
    {
        return patternKind switch
        {
            SatelliteKind.SnapshotTypeField => SynthesizeSnapshotFieldEdit(analysis, newField, filePath, sourceText),
            SatelliteKind.WithMethodAssignment => SynthesizeWithAssignmentEdit(analysis, newField, filePath, sourceText),
            SatelliteKind.IncrementMethod => SynthesizeIncrementMethodEdit(analysis, newField, filePath, sourceText),
            _ => null
        };
    }

    private static RecordFieldAddSatelliteEditDto? SynthesizeSnapshotFieldEdit(
        SatelliteAnalysis analysis,
        NewSatelliteFieldDto newField,
        string filePath,
        SourceText sourceText)
    {
        var anchor = analysis.SnapshotFieldAnchors.LastOrDefault();
        if (anchor is null) return null;

        // Place the new mirror-type property on the line after the last existing sibling
        // declaration. Indentation is sampled from the anchor so the new line fits in.
        var indent = ExtractIndent(sourceText, anchor.StartLine);
        return CreateSatelliteInsertion(filePath, sourceText, anchor.Node.Span.End,
            $"{LineBreakFor(sourceText)}{indent}public {newField.Type} {newField.Name} {{ get; init; }}",
            SatelliteKind.SnapshotTypeField,
            $"Add '{newField.Name}' property to satellite mirror type '{anchor.ContainingTypeName}'.");
    }

    private static IReadOnlyList<RecordFieldAddSatelliteEditDto> SynthesizeCloneAssignmentEdits(
        SatelliteAnalysis analysis,
        NewSatelliteFieldDto newField,
        string filePath,
        SourceText sourceText,
        SemanticModel semanticModel,
        INamedTypeSymbol targetType)
    {
        var methodAnchors = analysis.CloneAssignmentAnchors
            .GroupBy(anchor => anchor.Node.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault()?.SpanStart)
            .Where(group => group.Key is not null)
            .Select(group => group.Last())
            .ToList();
        var copyAnchor = methodAnchors.LastOrDefault(anchor =>
        {
            var method = anchor.Node.Ancestors().OfType<MethodDeclarationSyntax>().First();
            return method.Identifier.ValueText == "Copy" + anchor.FieldName;
        });
        var edits = new List<RecordFieldAddSatelliteEditDto>();
        foreach (var anchor in methodAnchors)
        {
            var method = anchor.Node.Ancestors().OfType<MethodDeclarationSyntax>().First();
            if (method.Identifier.ValueText.StartsWith("Copy", StringComparison.Ordinal))
            {
                if (method.Identifier.ValueText != "Copy" + anchor.FieldName)
                    return Array.Empty<RecordFieldAddSatelliteEditDto>();
                if (anchor != copyAnchor) continue;
                var copyEdit = SynthesizeSuffixedMethodEdit(anchor, newField, filePath, sourceText,
                    SatelliteKind.CloneMethodBody, "Copy");
                if (copyEdit is null) return Array.Empty<RecordFieldAddSatelliteEditDto>();
                edits.Add(copyEdit);
            }
            else
            {
                var cloneEdit = SynthesizeAssignmentEdit(anchor, newField,
                    filePath, sourceText, SatelliteKind.CloneMethodBody, method.Identifier.ValueText,
                    semanticModel, targetType);
                if (cloneEdit is null) return Array.Empty<RecordFieldAddSatelliteEditDto>();
                edits.Add(cloneEdit);
            }
        }
        return edits;
    }

    private static RecordFieldAddSatelliteEditDto? SynthesizeWithAssignmentEdit(
        SatelliteAnalysis analysis,
        NewSatelliteFieldDto newField,
        string filePath,
        SourceText sourceText)
    {
        var anchor = analysis.WithAssignmentAnchors.LastOrDefault();
        if (anchor is null) return null;

        return SynthesizeSuffixedMethodEdit(anchor, newField, filePath, sourceText,
            SatelliteKind.WithMethodAssignment, "With");
    }

    private static RecordFieldAddSatelliteEditDto? SynthesizeSuffixedMethodEdit(
        SatelliteAnchor anchor, NewSatelliteFieldDto newField, string filePath,
        SourceText sourceText, string siteKind, string prefix)
    {
        var method = anchor.Node as MethodDeclarationSyntax ??
            anchor.Node.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault();
        if (method is null || method.Identifier.ValueText != prefix + anchor.FieldName)
        {
            return null;
        }
        var matchingTokens = method.DescendantTokens().Where(token =>
            token.IsKind(SyntaxKind.IdentifierToken) &&
            (token.ValueText == anchor.FieldName || token.ValueText == method.Identifier.ValueText)).ToList();
        if (method.DescendantNodes().OfType<VariableDeclaratorSyntax>()
                .Any(declarator => declarator.Identifier.ValueText == anchor.FieldName) ||
            matchingTokens.Any(token => token != method.Identifier &&
                !IsSafeSuffixedFieldReference(token)))
        {
            return null;
        }
        var replacement = method.ReplaceTokens(
            matchingTokens,
            (original, _) => SyntaxFactory.Identifier(original.LeadingTrivia,
                original.ValueText == method.Identifier.ValueText
                    ? method.Identifier.ValueText[..^anchor.FieldName.Length] + newField.Name
                    : newField.Name,
                original.TrailingTrivia));
        var indent = ExtractIndent(sourceText, sourceText.Lines.GetLineFromPosition(method.SpanStart).LineNumber + 1);
        return CreateSatelliteInsertion(filePath, sourceText, method.Span.End,
            $"{LineBreakFor(sourceText)}{indent}{replacement}", siteKind,
            $"Add {prefix}{newField.Name} method mirroring {prefix}{anchor.FieldName}.");
    }

    private static bool IsSafeSuffixedFieldReference(SyntaxToken token)
    {
        if (token.Parent is not IdentifierNameSyntax identifier) return false;
        if (identifier.Parent is MemberAccessExpressionSyntax member && member.Name == identifier)
            return member.Expression is ThisExpressionSyntax;
        return identifier.Parent is AssignmentExpressionSyntax assignment && assignment.Left == identifier ||
            identifier.Parent is PostfixUnaryExpressionSyntax postfix && postfix.Operand == identifier ||
            identifier.Parent is PrefixUnaryExpressionSyntax prefix && prefix.Operand == identifier;
    }

    private static RecordFieldAddSatelliteEditDto? SynthesizeIncrementMethodEdit(
        SatelliteAnalysis analysis,
        NewSatelliteFieldDto newField,
        string filePath,
        SourceText sourceText)
    {
        var anchor = analysis.IncrementMethodAnchors.LastOrDefault();
        if (anchor is null) return null;

        return SynthesizeSuffixedMethodEdit(anchor, newField, filePath, sourceText,
            SatelliteKind.IncrementMethod, "Increment");
    }

    private static IReadOnlyList<RecordFieldAddSatelliteEditDto> SynthesizeToJsonCaseEdits(
        SatelliteAnalysis analysis,
        NewSatelliteFieldDto newField,
        string filePath,
        SourceText sourceText)
    {
        var edits = new List<RecordFieldAddSatelliteEditDto>();
        foreach (var anchor in analysis.ToJsonCaseAnchors
                     .GroupBy(candidate => candidate.Node.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault()?.SpanStart)
                     .Where(group => group.Key is not null).Select(group => group.Last()))
        {
            if (anchor.Node is not ExpressionStatementSyntax statement) return [];
            var method = statement.Ancestors().OfType<MethodDeclarationSyntax>().First();
            var fieldWord = $@"\b{Regex.Escape(anchor.FieldName)}\b";
            var relevantTokens = statement.DescendantTokens()
                .Where(token => Regex.IsMatch(token.ValueText, fieldWord)).ToList();
            var oldJsonKey = $"\"{anchor.FieldName}\":";
            if (method.ParameterList.Parameters.Any(parameter => parameter.Identifier.ValueText == anchor.FieldName) ||
                method.DescendantNodes().OfType<VariableDeclaratorSyntax>()
                    .Any(variable => variable.Identifier.ValueText == anchor.FieldName) ||
                !relevantTokens.Any(token => token.IsKind(SyntaxKind.IdentifierToken) &&
                    token.ValueText == anchor.FieldName) ||
                relevantTokens.Any(token => token.IsKind(SyntaxKind.IdentifierToken)
                    ? token.ValueText != anchor.FieldName || !IsSafeToJsonFieldReference(token)
                    : !token.IsKind(SyntaxKind.StringLiteralToken) || token.ValueText != oldJsonKey))
            {
                return [];
            }
            var indent = ExtractIndent(sourceText, anchor.StartLine);
            var bodyLine = statement.ReplaceTokens(relevantTokens, (original, _) =>
                original.IsKind(SyntaxKind.IdentifierToken)
                    ? SyntaxFactory.Identifier(original.LeadingTrivia, newField.Name, original.TrailingTrivia)
                    : SyntaxFactory.Literal($"\"{newField.Name}\":")
                        .WithLeadingTrivia(original.LeadingTrivia).WithTrailingTrivia(original.TrailingTrivia)).ToString();
            edits.Add(CreateSatelliteInsertion(filePath, sourceText, statement.Span.End,
                $"{LineBreakFor(sourceText)}{indent}{bodyLine}", SatelliteKind.ToJsonCase,
                $"Add '{newField.Name}' case to ToJson/Serialize method."));
        }
        return edits;
    }

    private static bool IsSafeToJsonFieldReference(SyntaxToken token)
    {
        if (token.Parent is not IdentifierNameSyntax identifier) return false;
        if (identifier.Parent is MemberAccessExpressionSyntax member && member.Name == identifier)
            return member.Expression is ThisExpressionSyntax;
        return identifier.Parent is ArgumentSyntax;
    }

    private static IReadOnlyList<RecordFieldAddSatelliteEditDto> SynthesizeResetAssignmentEdits(
        SatelliteAnalysis analysis, NewSatelliteFieldDto newField, string filePath,
        SourceText sourceText, SemanticModel semanticModel, INamedTypeSymbol targetType)
    {
        var edits = new List<RecordFieldAddSatelliteEditDto>();
        foreach (var anchor in analysis.ResetAssignmentAnchors
                     .GroupBy(candidate => candidate.Node.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault()?.SpanStart)
                     .Where(group => group.Key is not null).Select(group => group.Last()))
        {
            var edit = SynthesizeAssignmentEdit(anchor, newField,
                filePath, sourceText, SatelliteKind.ResetMethodBody, "Reset", semanticModel, targetType);
            if (edit is null) return [];
            edits.Add(edit);
        }
        return edits;
    }

    private static RecordFieldAddSatelliteEditDto? SynthesizeAssignmentEdit(
        SatelliteAnchor anchor, NewSatelliteFieldDto newField, string filePath,
        SourceText sourceText, string siteKind, string methodName,
        SemanticModel semanticModel, INamedTypeSymbol targetType)
    {
        if (anchor.Node is not AssignmentExpressionSyntax assignment) return null;
        var matchingTokens = assignment.DescendantTokens().Where(token =>
            token.IsKind(SyntaxKind.IdentifierToken) && token.ValueText == anchor.FieldName).ToList();
        if (matchingTokens.Any(token => token.Parent is not IdentifierNameSyntax identifier ||
            semanticModel.GetSymbolInfo(identifier).Symbol is not ISymbol symbol ||
            !SymbolEqualityComparer.Default.Equals(symbol.ContainingType, targetType))) return null;
        var rewritten = assignment.ReplaceTokens(
            matchingTokens,
            (original, _) => SyntaxFactory.Identifier(original.LeadingTrivia,
                newField.Name, original.TrailingTrivia));
        if (assignment.Parent is InitializerExpressionSyntax initializer &&
            initializer.Expressions.Contains(assignment))
        {
            var hasTrailingComma = initializer.Expressions.GetSeparators().Count() == initializer.Expressions.Count;
            var prefix = initializer.Expressions.Count == 0 || hasTrailingComma ? " " : ", ";
            var suffix = hasTrailingComma ? "," : string.Empty;
            return CreateSatelliteInsertion(filePath, sourceText, initializer.CloseBraceToken.SpanStart,
                $"{prefix}{rewritten}{suffix}", siteKind,
                $"Add '{newField.Name}' inside {methodName} initializer.");
        }

        if (assignment.Parent is not ExpressionStatementSyntax statement ||
            statement.Parent is not BlockSyntax)
        {
            return null;
        }
        var indent = ExtractIndent(sourceText, anchor.StartLine);
        return CreateSatelliteInsertion(filePath, sourceText, statement.Span.End,
            $"{LineBreakFor(sourceText)}{indent}{rewritten};", siteKind,
            $"Add '{newField.Name}' assignment to {methodName} body.");
    }

    private static IReadOnlyList<RecordFieldAddSatelliteEditDto> SynthesizeSnapshotTupleEdits(
        SatelliteAnalysis analysis, NewSatelliteFieldDto newField, string filePath, SourceText sourceText)
    {
        var edits = new List<RecordFieldAddSatelliteEditDto>();
        foreach (var method in analysis.SnapshotTupleAnchors.Select(anchor => anchor.Node)
                     .OfType<MethodDeclarationSyntax>().DistinctBy(method => method.SpanStart))
        {
            var methodEdits = SynthesizeSnapshotTupleEditsForMethod(method, newField, filePath, sourceText);
            if (methodEdits.Count == 0) return [];
            edits.AddRange(methodEdits);
        }
        return edits;
    }

    private static IReadOnlyList<RecordFieldAddSatelliteEditDto> SynthesizeSnapshotTupleEditsForMethod(
        MethodDeclarationSyntax method, NewSatelliteFieldDto newField, string filePath, SourceText sourceText)
    {
        if (method?.ReturnType is not TupleTypeSyntax tupleType) return [];
        var tuple = method.ExpressionBody?.Expression as TupleExpressionSyntax ??
            method.Body?.DescendantNodes().OfType<ReturnStatementSyntax>()
                .Select(statement => statement.Expression).OfType<TupleExpressionSyntax>().FirstOrDefault();
        if (tuple is null || tuple.Arguments.Count < 2 || tupleType.Elements.Count != tuple.Arguments.Count)
        {
            return [];
        }

        var arguments = tuple.Arguments.Select(argument => argument.Expression).ToList();
        string newExpression;
        if (arguments.All(argument => argument is IdentifierNameSyntax))
        {
            newExpression = newField.Name;
        }
        else if (arguments.All(argument => argument is MemberAccessExpressionSyntax) &&
                 arguments.Cast<MemberAccessExpressionSyntax>()
                     .Select(member => member.Expression.ToString()).Distinct(StringComparer.Ordinal).Count() == 1)
        {
            newExpression = arguments.Cast<MemberAccessExpressionSyntax>().First().Expression + "." + newField.Name;
        }
        else
        {
            return [];
        }
        var named = tuple.Arguments.All(argument => argument.NameColon is not null);
        var expression = named ? $", {newField.Name}: {newExpression}" : $", {newExpression}";
        return
        [
            CreateSatelliteInsertion(filePath, sourceText, tupleType.CloseParenToken.SpanStart,
                $", {newField.Type} {newField.Name}", SatelliteKind.SnapshotTuple,
                $"Add '{newField.Name}' to Snapshot tuple return type."),
            CreateSatelliteInsertion(filePath, sourceText, tuple.CloseParenToken.SpanStart,
                expression, SatelliteKind.SnapshotTuple,
                $"Add '{newField.Name}' to Snapshot tuple expression.")
        ];
    }

    private static RecordFieldAddSatelliteEditDto CreateSatelliteInsertion(
        string filePath, SourceText sourceText, int offset, string newText, string siteKind, string description)
    {
        var line = sourceText.Lines.GetLineFromPosition(offset);
        return new RecordFieldAddSatelliteEditDto(filePath, line.LineNumber + 1,
            offset - line.Start + 1, newText, siteKind, description);
    }

    private static string LineBreakFor(SourceText sourceText)
    {
        foreach (var line in sourceText.Lines)
        {
            if (line.EndIncludingLineBreak > line.End)
            {
                return sourceText.ToString(TextSpan.FromBounds(line.End, line.EndIncludingLineBreak));
            }
        }
        return Environment.NewLine;
    }

    private static string ExtractIndent(SourceText sourceText, int oneBasedLine)
    {
        if (oneBasedLine <= 0 || oneBasedLine > sourceText.Lines.Count) return string.Empty;
        var line = sourceText.Lines[oneBasedLine - 1];
        var text = line.ToString();
        var count = 0;
        while (count < text.Length && (text[count] == ' ' || text[count] == '\t')) count++;
        return text[..count];
    }

    private static int ComputeCharOffset(SourceText sourceText, int oneBasedLine, int oneBasedColumn)
    {
        if (oneBasedLine > sourceText.Lines.Count) return sourceText.Length;
        var line = sourceText.Lines[oneBasedLine - 1];
        return line.Start + Math.Max(0, oneBasedColumn - 1);
    }

    /// <summary>
    /// Result of the satellite-site scan: per-field coverage sets, the inferred pattern
    /// (intersection of coverage sets when ≥2 fields agree), and per-kind anchors that the
    /// edit synthesizer uses to place new lines.
    /// </summary>
    private sealed record SatelliteAnalysis(
        IReadOnlyList<string> InferredPattern,
        string DetectionReason,
        IReadOnlyList<SatelliteAnchor> SnapshotFieldAnchors,
        IReadOnlyList<SatelliteAnchor> CloneAssignmentAnchors,
        IReadOnlyList<SatelliteAnchor> WithAssignmentAnchors,
        IReadOnlyList<SatelliteAnchor> IncrementMethodAnchors,
        IReadOnlyList<SatelliteAnchor> ToJsonCaseAnchors,
        IReadOnlyList<SatelliteAnchor> SnapshotTupleAnchors,
        IReadOnlyList<SatelliteAnchor> ResetAssignmentAnchors)
    {
        public static SatelliteAnalysis Analyze(
            SyntaxNode declaringRoot,
            INamedTypeSymbol targetType,
            IReadOnlyList<string> existingFields)
        {
            // Per-field coverage: which satellite kinds did we observe the field participate in?
            var coverageByField = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var name in existingFields) coverageByField[name] = new HashSet<string>(StringComparer.Ordinal);

            var snapshotFieldAnchors = new List<SatelliteAnchor>();
            var cloneAnchors = new List<SatelliteAnchor>();
            var withAnchors = new List<SatelliteAnchor>();
            var incrementAnchors = new List<SatelliteAnchor>();
            var toJsonAnchors = new List<SatelliteAnchor>();
            var snapshotTupleAnchors = new List<SatelliteAnchor>();
            var resetAnchors = new List<SatelliteAnchor>();


            // 1) Mirror-type detection (phase 1).
            DetectMirrorTypeFields(declaringRoot, targetType, coverageByField, snapshotFieldAnchors);

            // 2) Method-level scans on the target type (phase 2).
            ScanMethodsForCloneWithIncrementToJson(
                declaringRoot, targetType, existingFields,
                coverageByField, cloneAnchors, withAnchors, incrementAnchors, toJsonAnchors,
                snapshotTupleAnchors, resetAnchors);

            // 3) Infer pattern and build the final analysis record (phase 3).
            return ComputeInferredPattern(
                coverageByField,
                snapshotFieldAnchors, cloneAnchors, withAnchors, incrementAnchors, toJsonAnchors,
                snapshotTupleAnchors, resetAnchors);
        }

        /// <summary>
        /// Phase 1 of <see cref="Analyze"/>: sibling types in the same compilation unit whose name
        /// ends in Snapshot / Dto / Builder / Mirror / Projection / State AND whose member names
        /// overlap the target type's fields are treated as mirror types. Each overlapping member
        /// contributes a <see cref="SatelliteKind.SnapshotTypeField"/> coverage entry and a
        /// <see cref="SatelliteAnchor"/>. Mutates <paramref name="coverageByField"/> and
        /// <paramref name="snapshotFieldAnchors"/> in place.
        /// </summary>
        private static void DetectMirrorTypeFields(
            SyntaxNode declaringRoot,
            INamedTypeSymbol targetType,
            Dictionary<string, HashSet<string>> coverageByField,
            List<SatelliteAnchor> snapshotFieldAnchors)
        {
            foreach (var typeDecl in declaringRoot.DescendantNodes().OfType<TypeDeclarationSyntax>())
            {
                if (typeDecl.Identifier.ValueText == targetType.Name) continue;
                if (!LooksLikeMirrorType(typeDecl.Identifier.ValueText, targetType.Name)) continue;

                foreach (var member in typeDecl.Members)
                {
                    var memberName = GetMemberName(member);
                    if (memberName is null) continue;
                    if (!coverageByField.TryGetValue(memberName, out var coverage)) continue;

                    coverage.Add(SatelliteKind.SnapshotTypeField);
                    var lineSpan = member.GetLocation().GetLineSpan();
                    snapshotFieldAnchors.Add(new SatelliteAnchor(
                        StartLine: lineSpan.StartLinePosition.Line + 1,
                        ContainingTypeName: typeDecl.Identifier.ValueText,
                        FieldName: memberName,
                        Node: member));
                }
            }
        }

        /// <summary>
        /// Phase 2 of <see cref="Analyze"/>: classify target methods as Clone/Copy,
        /// With*, Snapshot tuple, Reset, Increment*, or ToJson-style satellites and
        /// record per-field syntax anchors and coverage.
        /// </summary>
        private static void ScanMethodsForCloneWithIncrementToJson(
            SyntaxNode declaringRoot,
            INamedTypeSymbol targetType,
            IReadOnlyList<string> existingFields,
            Dictionary<string, HashSet<string>> coverageByField,
            List<SatelliteAnchor> cloneAnchors,
            List<SatelliteAnchor> withAnchors,
            List<SatelliteAnchor> incrementAnchors,
            List<SatelliteAnchor> toJsonAnchors,
            List<SatelliteAnchor> snapshotTupleAnchors,
            List<SatelliteAnchor> resetAnchors)
        {
            var targetDecls = declaringRoot.DescendantNodes().OfType<TypeDeclarationSyntax>()
                .Where(t => t.Identifier.ValueText == targetType.Name)
                .ToList();

            foreach (var typeDecl in targetDecls)
            {
                foreach (var method in typeDecl.Members.OfType<MethodDeclarationSyntax>())
                {
                    var name = method.Identifier.ValueText;

                    if (string.Equals(name, "Clone", StringComparison.Ordinal)
                        || name.StartsWith("Copy", StringComparison.Ordinal))
                    {
                        RecordCloneFieldAssignments(
                            method, existingFields, coverageByField, cloneAnchors);
                    }
                    if (name.StartsWith("With", StringComparison.Ordinal) && name != "WithCancellation")
                    {
                        RecordWithFieldAssignments(
                            method, existingFields, coverageByField, withAnchors);
                    }
                    if (name == "Snapshot")
                    {
                        RecordSnapshotTuple(method, existingFields, coverageByField, snapshotTupleAnchors);
                    }
                    if (name == "Reset")
                    {
                        RecordResetAssignments(method, existingFields, coverageByField, resetAnchors);
                    }
                    var incrementForField = ExtractIncrementFieldName(name, existingFields);
                    if (incrementForField is not null)
                    {
                        RecordIncrementMethod(
                            method, typeDecl, incrementForField,
                            coverageByField, incrementAnchors);
                    }
                    if (string.Equals(name, "ToJson", StringComparison.Ordinal)
                        || string.Equals(name, "WriteJson", StringComparison.Ordinal)
                        || string.Equals(name, "Serialize", StringComparison.Ordinal)
                        || name.StartsWith("WriteTo", StringComparison.Ordinal))
                    {
                        RecordToJsonFieldCases(
                            method, existingFields,
                            coverageByField, toJsonAnchors);
                    }
                }
            }
        }

        /// <summary>Record Clone/Copy per-field assignments in <paramref name="coverageByField"/>.</summary>
        private static void RecordCloneFieldAssignments(
            MethodDeclarationSyntax method,
            IReadOnlyList<string> existingFields,
            Dictionary<string, HashSet<string>> coverageByField,
            List<SatelliteAnchor> cloneAnchors)
        {
            foreach (var fieldName in existingFields)
            {
                var assignmentLine = FindAssignmentLineFor(method, fieldName);
                if (assignmentLine is null) continue;
                coverageByField[fieldName].Add(SatelliteKind.CloneMethodBody);
                cloneAnchors.Add(assignmentLine);
            }
        }

        /// <summary>Record With&lt;*&gt; per-field assignments — same shape as
        /// <see cref="RecordCloneFieldAssignments"/> but under the <see cref="SatelliteKind.WithMethodAssignment"/>
        /// bucket and writing to <paramref name="withAnchors"/>.</summary>
        private static void RecordWithFieldAssignments(
            MethodDeclarationSyntax method,
            IReadOnlyList<string> existingFields,
            Dictionary<string, HashSet<string>> coverageByField,
            List<SatelliteAnchor> withAnchors)
        {
            foreach (var fieldName in existingFields)
            {
                var assignmentLine = FindAssignmentLineFor(method, fieldName);
                if (assignmentLine is null) continue;
                coverageByField[fieldName].Add(SatelliteKind.WithMethodAssignment);
                withAnchors.Add(assignmentLine);
            }
        }

        private static void RecordSnapshotTuple(
            MethodDeclarationSyntax method, IReadOnlyList<string> existingFields,
            Dictionary<string, HashSet<string>> coverageByField,
            List<SatelliteAnchor> anchors)
        {
            if (method.ReturnType is not TupleTypeSyntax returnType) return;
            var tuple = method.ExpressionBody?.Expression as TupleExpressionSyntax ??
                method.Body?.DescendantNodes().OfType<ReturnStatementSyntax>()
                    .Select(statement => statement.Expression).OfType<TupleExpressionSyntax>().FirstOrDefault();
            if (tuple is null || tuple.Arguments.Count != returnType.Elements.Count) return;

            foreach (var fieldName in existingFields)
            {
                if (!tuple.Arguments.Any(argument => argument.NameColon?.Name.Identifier.ValueText == fieldName ||
                    argument.Expression is IdentifierNameSyntax identifier && identifier.Identifier.ValueText == fieldName ||
                    argument.Expression is MemberAccessExpressionSyntax member && member.Name.Identifier.ValueText == fieldName))
                {
                    continue;
                }
                coverageByField[fieldName].Add(SatelliteKind.SnapshotTuple);
                var lineSpan = method.GetLocation().GetLineSpan();
                anchors.Add(new SatelliteAnchor(lineSpan.StartLinePosition.Line + 1,
                    string.Empty, fieldName, method));
            }
        }

        private static void RecordResetAssignments(
            MethodDeclarationSyntax method, IReadOnlyList<string> existingFields,
            Dictionary<string, HashSet<string>> coverageByField,
            List<SatelliteAnchor> anchors)
        {
            foreach (var fieldName in existingFields)
            {
                var anchor = FindAssignmentLineFor(method, fieldName);
                if (anchor is null) continue;
                coverageByField[fieldName].Add(SatelliteKind.ResetMethodBody);
                anchors.Add(anchor);
            }
        }

        /// <summary>Record an Increment&lt;Field&gt; method anchor for the already-identified
        /// <paramref name="incrementForField"/>.</summary>
        private static void RecordIncrementMethod(
            MethodDeclarationSyntax method,
            TypeDeclarationSyntax typeDecl,
            string incrementForField,
            Dictionary<string, HashSet<string>> coverageByField,
            List<SatelliteAnchor> incrementAnchors)
        {
            coverageByField[incrementForField].Add(SatelliteKind.IncrementMethod);
            var lineSpan = method.GetLocation().GetLineSpan();
            incrementAnchors.Add(new SatelliteAnchor(
                StartLine: lineSpan.StartLinePosition.Line + 1,
                ContainingTypeName: typeDecl.Identifier.ValueText,
                FieldName: incrementForField,
                Node: method));
        }

        /// <summary>Record ToJson / WriteJson / Serialize / WriteTo* per-field case anchors.</summary>
        private static void RecordToJsonFieldCases(
            MethodDeclarationSyntax method,
            IReadOnlyList<string> existingFields,
            Dictionary<string, HashSet<string>> coverageByField,
            List<SatelliteAnchor> toJsonAnchors)
        {
            foreach (var fieldName in existingFields)
            {
                var caseAnchor = FindToJsonCaseLineFor(method, fieldName);
                if (caseAnchor is null) continue;
                coverageByField[fieldName].Add(SatelliteKind.ToJsonCase);
                toJsonAnchors.Add(caseAnchor);
            }
        }

        /// <summary>
        /// Phase 3 of <see cref="Analyze"/>: given the populated coverage map and per-kind anchor
        /// lists, infer the dominant satellite pattern and materialize the final
        /// <see cref="SatelliteAnalysis"/>. A kind belongs to "the pattern" only if ≥2 fields share
        /// it. When ≥2 fields have *identical* coverage, prefer that shared set (tightest signal);
        /// otherwise fall back to "any kind ≥2 fields agreed on." Returns an empty-pattern result
        /// with an explanatory <c>DetectionReason</c> when neither rule finds a pattern.
        /// </summary>
        private static SatelliteAnalysis ComputeInferredPattern(
            Dictionary<string, HashSet<string>> coverageByField,
            List<SatelliteAnchor> snapshotFieldAnchors,
            List<SatelliteAnchor> cloneAnchors,
            List<SatelliteAnchor> withAnchors,
            List<SatelliteAnchor> incrementAnchors,
            List<SatelliteAnchor> toJsonAnchors,
            List<SatelliteAnchor> snapshotTupleAnchors,
            List<SatelliteAnchor> resetAnchors)
        {
            var kindCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (_, coverage) in coverageByField)
            {
                foreach (var k in coverage)
                {
                    kindCounts[k] = kindCounts.TryGetValue(k, out var existing) ? existing + 1 : 1;
                }
            }

            // Ensure ≥2 sibling fields agree on the set — we also require those fields to
            // have *identical* coverage. A field that participates in (A, B) combined with
            // another that participates in (A, C) is a false-positive hazard: the shared
            // intersection {A} could be coincidence. The safer rule is: at least one pair
            // of fields has identical coverage, and the pattern is that intersection.
            var identicalPairs = FindFieldsWithIdenticalCoverage(coverageByField);

            if (identicalPairs.Count < 2)
            {
                // Fallback: if the kind-count says ≥2 fields share a given kind, that's a
                // safe signal even if their full coverage sets differ slightly. But we
                // scope the pattern to only kinds that ≥2 fields agreed on.
                var sharedKinds = kindCounts
                    .Where(kvp => kvp.Value >= 2)
                    .Select(kvp => kvp.Key)
                    .OrderBy(k => k, StringComparer.Ordinal)
                    .ToList();

                if (sharedKinds.Count == 0)
                {
                    var reason = coverageByField.Values.All(c => c.Count == 0)
                        ? "No satellite coverage detected for any existing field — the target type does not exhibit a mirror pattern."
                        : "Existing fields have divergent satellite coverage — no ≥2-field consensus to infer a pattern from.";
                    return new SatelliteAnalysis(
                        InferredPattern: Array.Empty<string>(),
                        DetectionReason: reason,
                        SnapshotFieldAnchors: snapshotFieldAnchors,
                        CloneAssignmentAnchors: cloneAnchors,
                        WithAssignmentAnchors: withAnchors,
                        IncrementMethodAnchors: incrementAnchors,
                        ToJsonCaseAnchors: toJsonAnchors,
                        SnapshotTupleAnchors: snapshotTupleAnchors,
                        ResetAssignmentAnchors: resetAnchors);
                }

                return new SatelliteAnalysis(
                    InferredPattern: sharedKinds,
                    DetectionReason: string.Empty,
                    SnapshotFieldAnchors: snapshotFieldAnchors,
                    CloneAssignmentAnchors: cloneAnchors,
                    WithAssignmentAnchors: withAnchors,
                    IncrementMethodAnchors: incrementAnchors,
                    ToJsonCaseAnchors: toJsonAnchors,
                    SnapshotTupleAnchors: snapshotTupleAnchors,
                    ResetAssignmentAnchors: resetAnchors);
            }

            // We have ≥2 fields with *identical* coverage — that shared set is the pattern.
            var inferred = identicalPairs[0].OrderBy(k => k, StringComparer.Ordinal).ToList();
            return new SatelliteAnalysis(
                InferredPattern: inferred,
                DetectionReason: string.Empty,
                SnapshotFieldAnchors: snapshotFieldAnchors,
                CloneAssignmentAnchors: cloneAnchors,
                WithAssignmentAnchors: withAnchors,
                IncrementMethodAnchors: incrementAnchors,
                ToJsonCaseAnchors: toJsonAnchors,
                SnapshotTupleAnchors: snapshotTupleAnchors,
                ResetAssignmentAnchors: resetAnchors);
        }

        private static List<HashSet<string>> FindFieldsWithIdenticalCoverage(
            Dictionary<string, HashSet<string>> coverageByField)
        {
            // Group fields by their coverage set (as a sorted-and-joined string). Any group
            // of size ≥2 contributes that coverage set to the "identical-coverage" list.
            var groups = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (_, coverage) in coverageByField)
            {
                if (coverage.Count == 0) continue;
                var key = string.Join(",", coverage.OrderBy(k => k, StringComparer.Ordinal));
                groups[key] = coverage;
                counts[key] = counts.TryGetValue(key, out var existing) ? existing + 1 : 1;
            }
            return counts.Where(kvp => kvp.Value >= 2)
                .Select(kvp => groups[kvp.Key])
                .ToList();
        }

        private static bool LooksLikeMirrorType(string candidate, string targetName)
        {
            // Common suffixes for mirror types that sit alongside the target and intentionally
            // track its shape. The candidate must NOT equal the target name and MUST end with
            // one of these suffixes (case-sensitive).
            string[] suffixes = { "Snapshot", "Dto", "Builder", "Mirror", "Projection", "State" };
            if (!candidate.StartsWith(targetName, StringComparison.Ordinal) &&
                !suffixes.Any(s => candidate.EndsWith(s, StringComparison.Ordinal)))
            {
                return false;
            }
            return suffixes.Any(s => candidate.EndsWith(s, StringComparison.Ordinal));
        }

        private static string? GetMemberName(MemberDeclarationSyntax member)
        {
            return member switch
            {
                PropertyDeclarationSyntax prop => prop.Identifier.ValueText,
                FieldDeclarationSyntax field => field.Declaration.Variables.FirstOrDefault()?.Identifier.ValueText,
                _ => null
            };
        }

        private static SatelliteAnchor? FindAssignmentLineFor(MethodDeclarationSyntax method, string fieldName)
        {
            // Look for any assignment in the method body whose LHS names the field. Accept
            // three shapes because the plan's satellite patterns materialize in all of them:
            //   (a) `FieldName = expr` — bare identifier on LHS (object-initializer / direct
            //       self-assignment in With methods).
            //   (b) `target.FieldName = expr` — member-access on LHS (typical Clone body
            //       style, e.g. `result.A = source.A`).
            //   (c) `{ FieldName = expr }` — an AssignmentExpressionSyntax inside an
            //       InitializerExpressionSyntax (record/object initializer).
            // All three signal that the method mirrors the field.
            var body = method.Body ?? (SyntaxNode?)method.ExpressionBody;
            if (body is null) return null;

            foreach (var node in body.DescendantNodes())
            {
                if (node is not AssignmentExpressionSyntax asn) continue;

                var matches = asn.Left switch
                {
                    IdentifierNameSyntax bareId => bareId.Identifier.ValueText == fieldName,
                    MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText == fieldName,
                    _ => false
                };

                if (matches)
                {
                    var lineSpan = node.GetLocation().GetLineSpan();
                    return new SatelliteAnchor(
                        StartLine: lineSpan.StartLinePosition.Line + 1,
                        ContainingTypeName: string.Empty,
                        FieldName: fieldName,
                        Node: node);
                }
            }
            return null;
        }

        private static string? ExtractIncrementFieldName(string methodName, IReadOnlyList<string> existingFields)
        {
            const string prefix = "Increment";
            if (!methodName.StartsWith(prefix, StringComparison.Ordinal)) return null;
            var remainder = methodName[prefix.Length..];
            // Remove common suffix words like "Count" / "Failures" only if the exact field
            // name doesn't match first.
            if (existingFields.Contains(remainder, StringComparer.Ordinal)) return remainder;
            return null;
        }

        private static SatelliteAnchor? FindToJsonCaseLineFor(
            MethodDeclarationSyntax method,
            string fieldName)
        {
            // A ToJson/Serialize method that names the field can take several shapes — the
            // key signal is "the line mentions the field name as an identifier or string".
            // We anchor on the innermost statement that contains the field reference.
            var body = method.Body ?? (SyntaxNode?)method.ExpressionBody;
            if (body is null) return null;

            foreach (var stmt in body.DescendantNodes().OfType<ExpressionStatementSyntax>())
            {
                var tokens = stmt.DescendantTokens();
                if (tokens.Any(t => t.ValueText == fieldName))
                {
                    var lineSpan = stmt.GetLocation().GetLineSpan();
                    return new SatelliteAnchor(
                        StartLine: lineSpan.StartLinePosition.Line + 1,
                        ContainingTypeName: string.Empty,
                        FieldName: fieldName,
                        Node: stmt);
                }
            }
            return null;
        }

    }

    /// <summary>
    /// A satellite syntax node with its source line and sibling field identity.
    /// </summary>
    private sealed record SatelliteAnchor(
        int StartLine,
        string ContainingTypeName,
        string FieldName,
        SyntaxNode Node);
}
