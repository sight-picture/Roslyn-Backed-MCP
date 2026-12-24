using System.Collections.Immutable;
using System.Text;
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
/// Item 7 implementation. Walks the supplied operation list sequentially. Each operation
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
    private readonly IDiRegistrationService _diRegistrationService;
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
        IDiRegistrationService diRegistrationService,
        SanctionedPathValidator validatePath)
    {
        _validatePath = validatePath;
        _workspace = workspace;
        _compositePreviewStore = compositePreviewStore;
        _diRegistrationService = diRegistrationService;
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
    /// <c>composite-split-service-di-registration</c>: splits <paramref name="sourceType"/>
    /// into N partition implementations plus a forwarding facade and emits DI-registration
    /// deltas for the host's <c>Add*</c> lines in one composite preview. Lifetime
    /// (<c>Transient</c>/<c>Scoped</c>/<c>Singleton</c>) is inferred from the existing
    /// registration; when the registration is missing the preview still emits the partition
    /// and facade mutations and attaches a warning rather than failing.
    /// </summary>
    public async Task<RefactoringPreviewDto> PreviewSplitServiceWithDiAsync(
        string workspaceId,
        string sourceFilePath,
        string sourceType,
        IReadOnlyList<SplitServicePartition> partitions,
        string? hostRegistrationFile,
        CancellationToken ct)
    {
        ValidateSplitServiceArgs(sourceFilePath, sourceType, partitions);

        var context = await ResolveSplitServiceContextAsync(workspaceId, sourceFilePath, sourceType, partitions, ct).ConfigureAwait(false);

        var warnings = new List<string>();
        var edits = new List<CompositeSolutionMutationPlanner.FileEdit>();

        await EmitPartitionFilesAsync(workspaceId, context, partitions, edits, ct).ConfigureAwait(false);
        var sourceOriginalContent = await EmitFacadeFileAsync(
            context, sourceFilePath, sourceType, partitions, edits, ct).ConfigureAwait(false);
        var hasRegistrationRewrite = await EmitDiRegistrationDeltaAsync(
            workspaceId, context, sourceFilePath, sourceOriginalContent, sourceType, hostRegistrationFile, partitions,
            edits, warnings, ct).ConfigureAwait(false);

        var description = $"Split service '{sourceType}' into {partitions.Count} partition(s) with forwarding facade"
            + (hasRegistrationRewrite ? " and DI-registration rewrite" : "");
        // Refuses, before a token exists, a diff that cannot show every write.
        var changes = CompositeSolutionMutationPlanner.RenderReview(edits, ct);
        var token = _compositePreviewStore.Store(workspaceId, _workspace.GetCurrentVersion(workspaceId), description,
            edits.Select(edit => edit.Mutation).ToArray());

        return new RefactoringPreviewDto(
            PreviewToken: token,
            Description: description,
            Changes: changes,
            Warnings: warnings.Count == 0 ? null : warnings);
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
        IReadOnlyDictionary<string, ConstructorInjection> ConstructorInjections,
        NamespaceHeader Namespace,
        string SourceDirectory,
        SyntaxList<ExternAliasDirectiveSyntax> Externs,
        SyntaxList<UsingDirectiveSyntax> Usings,
        IReadOnlyList<SyntaxTrivia> ImportsTail);

    /// <summary>
    /// One <c>field = parameter</c> copy from the source type's constructor. The generated facade
    /// and partition constructors reproduce it verbatim: the original <see cref="Parameter"/>
    /// (type, name, attributes, default) and the original <see cref="Value"/> (so a
    /// <c>?? throw</c> guard survives). <see cref="ParameterIndex"/> and
    /// <see cref="StatementIndex"/> keep the original parameter and assignment order, so optional
    /// parameters stay last and the first failing guard is still the one that throws.
    /// </summary>
    private sealed record ConstructorInjection(
        string FieldName,
        ParameterSyntax Parameter,
        int ParameterIndex,
        int StatementIndex,
        ExpressionSyntax Value);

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

        // The facade replaces every instance constructor with the partition-injecting one. A
        // primary constructor or a chained `: base(...)` / `: this(...)` initializer cannot be
        // carried over faithfully, so refuse instead of emitting a facade that fails CS8862/CS7036.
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
            importsTail);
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
            var partitionInjections = referencedFields
                .SelectMany(field => field.Declaration.Variables)
                .Select(declarator => context.ConstructorInjections.GetValueOrDefault(declarator.Identifier.ValueText))
                .OfType<ConstructorInjection>()
                .ToArray();
            RefuseInjectionsNamingSourceMembers(context.TypeDeclaration, partition.TypeName, partitionInjections);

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
    //    members delegate to partition implementations held in private fields. Every
    //    partition is injected via the facade's constructor.
    //    split-service-with-di-facade-drops-sibling-types: the facade replaces ONLY the source
    //    type's declaration node inside the original compilation unit, so sibling types, the
    //    type's attributes / base list / constraints, and non-method members survive. Only the
    //    synthesized nodes carry Formatter.Annotation, so unrelated formatting is untouched.
    // Returns the source file's text before the facade rewrite: later steps that edit the same
    // file stage over the facade text and need it as the diff's "before" side.
    private static async Task<string> EmitFacadeFileAsync(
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
        StageEdit(edits, sourceFilePath, originalContent, facadeContent);
        return originalContent;
    }

    /// <summary>
    /// Stages the final content of one existing file. A path is staged once: a second edit of the
    /// same path replaces the first mutation's content (the apply writes mutations in order, so
    /// two staged edits would silently discard the first) and keeps the first original, the
    /// diff's before side.
    /// </summary>
    private static void StageEdit(
        List<CompositeSolutionMutationPlanner.FileEdit> edits,
        string filePath,
        string originalContent,
        string updatedContent)
    {
        var fullPath = Path.GetFullPath(filePath);
        var index = edits.FindIndex(e => FileSystemPath.Comparer.Equals(Path.GetFullPath(e.Mutation.FilePath), fullPath));
        if (index < 0)
        {
            edits.Add(new(new(filePath, updatedContent, CompositeFileMutationMode.Edit), originalContent));
            return;
        }

        if (edits[index].Mutation.Mode != CompositeFileMutationMode.Edit)
        {
            throw InvalidOperationErrors.Internal("A split-service preview staged an edit over a file it creates.");
        }

        edits[index] = edits[index] with { Mutation = edits[index].Mutation with { UpdatedContent = updatedContent } };
    }

    // 3) DI registrations. The source file is always processed (over its facade text); with
    //    hostRegistrationFile the only other target is that file, without it every workspace
    //    document holding a registration of the source type is. Partition registrations are inserted
    //    before each rewritable statement, which itself stays unchanged. Every registration that is
    //    found and not rewritten gets a warning. Documents that are not targets are searched only for
    //    TryAdd statements (the DI scan reports Add* alone), and only inside the configured roots.
    // Returns true only when a registration rewrite was actually staged (it annotates the preview
    // description).
    private async Task<bool> EmitDiRegistrationDeltaAsync(
        string workspaceId,
        SplitServiceContext context,
        string sourceFilePath,
        string sourceOriginalContent,
        string sourceType,
        string? hostRegistrationFile,
        IReadOnlyList<SplitServicePartition> partitions,
        List<CompositeSolutionMutationPlanner.FileEdit> edits,
        List<string> warnings,
        CancellationToken ct)
    {
        var semanticModel = await context.Document.GetSemanticModelAsync(ct).ConfigureAwait(false)
            ?? throw InvalidOperationErrors.Internal("The split-service source document has no semantic model.");
        var sourceSymbol = semanticModel.GetDeclaredSymbol(context.TypeDeclaration, ct)
            ?? throw InvalidOperationErrors.Internal("The split-service source type has no symbol.");
        var sourceIdentity = DiRegistrationBinding.TypeIdentity(sourceSymbol.ToDisplayString());
        var solution = context.Document.Project.Solution;

        // Match the named files by the spelling their workspace documents carry.
        var sourceFullPath = Path.GetFullPath(context.Document.FilePath ?? sourceFilePath);
        string? hostFullPath = null;
        string? hostReadPath = null;
        if (!string.IsNullOrWhiteSpace(hostRegistrationFile))
        {
            hostReadPath = await _validatePath.TryResolveAllowedAsync(workspaceId, hostRegistrationFile, ct).ConfigureAwait(false);
            if (hostReadPath is null)
            {
                warnings.Add("hostRegistrationFile is outside the configured roots and was not read; it has no DI-registration delta in this preview.");
            }
            else
            {
                hostFullPath = Path.GetFullPath(SymbolResolver.FindDocument(solution, hostRegistrationFile)?.FilePath ?? hostRegistrationFile);
            }
        }

        var semanticRegistrations = await CountSemanticRegistrationsAsync(workspaceId, solution, sourceIdentity, ct).ConfigureAwait(false);
        var documentsByPath = solution.Projects
            .SelectMany(project => project.Documents)
            .Where(document => document.FilePath is not null &&
                string.Equals(Path.GetExtension(document.FilePath), ".cs", StringComparison.OrdinalIgnoreCase))
            .GroupBy(document => Path.GetFullPath(document.FilePath!), FileSystemPath.Comparer)
            .ToDictionary(group => group.Key, group => group.ToArray(), FileSystemPath.Comparer);

        // The source file first, then the supplied host, then every other document, then files only
        // the semantic scan knows (they can only be warned about).
        var paths = new[] { sourceFullPath }
            .Concat(hostFullPath is not null ? [hostFullPath] : [])
            .Concat(documentsByPath.Keys)
            .Concat(semanticRegistrations.Keys)
            .Distinct(FileSystemPath.Comparer)
            .ToArray();

        var staged = false;
        var anyRegistration = false;
        var hostHasRegistration = false;
        var rootRefusedDocument = false;
        var rewritten = new List<SplitRegistrationMatch>();
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            var isSource = FileSystemPath.Comparer.Equals(path, sourceFullPath);
            var isHost = hostFullPath is not null && FileSystemPath.Comparer.Equals(path, hostFullPath);
            var isTarget = isSource || isHost || (string.IsNullOrWhiteSpace(hostRegistrationFile) && documentsByPath.ContainsKey(path));
            var lineCounts = semanticRegistrations.GetValueOrDefault(path);
            var documents = documentsByPath.GetValueOrDefault(path) ?? [];
            string? originalContent = null;
            IReadOnlyList<SplitRegistrationMatch> matches = [];
            if (isTarget && documents.Length > 0)
            {
                originalContent = isSource
                    ? sourceOriginalContent
                    : (await documents[0].GetTextAsync(ct).ConfigureAwait(false)).ToString();
                matches = await DiRegistrationBinding.FindSplitRegistrationMatchesAsync(documents, sourceIdentity, ct).ConfigureAwait(false);
            }
            else if (isHost)
            {
                // A host file the workspace does not load: read it, and bind nothing.
                var readPath = hostReadPath!;
                if (File.Exists(readPath))
                {
                    originalContent = await File.ReadAllTextAsync(readPath, ct).ConfigureAwait(false);
                    var tree = CSharpSyntaxTree.ParseText(
                        originalContent, (CSharpParseOptions?)context.Document.Project.ParseOptions, cancellationToken: ct);
                    matches = DiRegistrationBinding.FindSplitRegistrationMatches(await tree.GetRootAsync(ct).ConfigureAwait(false), null, sourceIdentity, ct);
                }
            }
            else if (documents.Length > 0 && !PathFilter.IsPackageFile(path) &&
                await _validatePath.TryResolveAllowedAsync(workspaceId, path, ct).ConfigureAwait(false) is not null)
            {
                // The caller chose another host: warn only. TryAdd and ServiceDescriptor emit specific warnings;
                // remaining non-target Add* calls are merged into effectiveLineCounts so 1-arg typeof also warns.
                var found = await DiRegistrationBinding.FindSplitRegistrationMatchesAsync(documents, sourceIdentity, ct).ConfigureAwait(false);
                matches = found.Where(match => match.IsTryAdd || match.IsServiceDescriptor).ToArray();
                var nonTryAddCounts = found
                    .Where(match => !match.IsTryAdd && !match.IsServiceDescriptor)
                    .GroupBy(match => match.Line)
                    .ToDictionary(group => group.Key, group => group.Count());
                if (nonTryAddCounts.Count > 0)
                {
                    var merged = lineCounts is null
                        ? new Dictionary<int, int>()
                        : new Dictionary<int, int>(lineCounts);
                    foreach (var (line, count) in nonTryAddCounts)
                        merged[line] = Math.Max(merged.GetValueOrDefault(line), count);
                    lineCounts = merged;
                }
            }

            if ((matches.Count == 0 && lineCounts is null) || PathFilter.IsPackageFile(path))
                continue;

            var allowedPath = isSource ? null : await _validatePath.TryResolveAllowedAsync(workspaceId, path, ct).ConfigureAwait(false);
            if (!isSource && allowedPath is null)
            {
                rootRefusedDocument = true;
                continue;
            }

            anyRegistration = true;
            hostHasRegistration |= isHost;

            // The path spelling the diff and mutation carry: the caller's for the named files.
            var displayPath = isSource ? sourceFilePath : isHost ? hostRegistrationFile! : path;
            WarnAboutRegistrationsNotRewritten(sourceType, displayPath, matches, lineCounts, warnings);
            if (originalContent is null)
                continue;

            var baseContent = originalContent;
            var baseMatches = matches;
            if (isSource)
            {
                baseContent = edits.FirstOrDefault(e => FileSystemPath.Comparer.Equals(Path.GetFullPath(e.Mutation.FilePath), Path.GetFullPath(sourceFilePath)))?.Mutation.UpdatedContent
                    ?? throw InvalidOperationErrors.Internal("The staged facade edit has no content.");
                var facadeText = SourceText.From(baseContent);
                baseMatches = await DiRegistrationBinding.FindSplitRegistrationMatchesAsync(
                    documents.Select(document => document.WithText(facadeText)).ToArray(), sourceIdentity, ct).ConfigureAwait(false);
                WarnAboutRegistrationsDroppedFromFacade(context, sourceType, displayPath, matches, baseMatches.Count, warnings);
            }

            var rewritable = baseMatches.Where(match => match.IsRewritable).ToArray();
            if (rewritable.Length == 0)
                continue;

            // The source file is rewritten by the facade edit whatever happens here.
            if (allowedPath is not null && !await IsUnicodeTextFileAsync(allowedPath, ct).ConfigureAwait(false))
            {
                warnings.Add(
                    $"'{sourceType}' registration(s) at '{displayPath}':{string.Join(",", rewritable.Select(match => match.Line))} were not rewritten: " +
                    "the file is not valid UTF-8 and has no byte-order mark, so writing it could corrupt its text. " +
                    "Convert it to UTF-8 or wire the partitions manually.");
                continue;
            }

            // A qualified name can only spell the loaded configuration's namespace.
            if (context.Namespace.Text is not null && rewritable.Any(match =>
                    PartitionQualifier(context.Namespace.Name, match.Model, match.Statement!.SpanStart, ct).Length > 0))
            {
                warnings.Add(
                    $"'{sourceType}' registration(s) at '{displayPath}':{string.Join(",", rewritable.Select(match => match.Line))} were not rewritten: " +
                    "the partitions' namespace is conditional, so one qualified name cannot serve every configuration. " +
                    "Wire the partition registrations manually.");
                continue;
            }

            rewritten.AddRange(rewritable);
            var updatedContent = InsertPartitionRegistrations(
                baseContent, rewritable, context.Namespace.Name, partitions, ct);
            StageEdit(edits, displayPath, originalContent, updatedContent);
            staged = true;
        }

        if (rootRefusedDocument)
        {
            warnings.Add($"A workspace file holding a '{sourceType}' registration is outside the configured roots; it has no DI-registration delta in this preview.");
        }

        if (hostFullPath is not null && !hostHasRegistration)
        {
            var omitted = staged ? "it has no DI-registration delta in this preview." : "the preview omits DI-registration deltas.";
            warnings.Add($"No DI registration for '{sourceType}' was found in '{hostRegistrationFile}'; {omitted}");
        }
        else if (string.IsNullOrWhiteSpace(hostRegistrationFile) && !anyRegistration && !rootRefusedDocument)
        {
            warnings.Add($"No DI registration for '{sourceType}' was discovered in the workspace; the preview omits DI-registration deltas.");
        }

        if (rewritten.Select(match => match.Lifetime).Distinct(StringComparer.Ordinal).Count() > 1)
        {
            warnings.Add(
                $"'{sourceType}' is registered with more than one lifetime; each rewritten statement registers the partitions with its own " +
                "lifetime, so the last registration decides the partition lifetime. Review before applying.");
        }

        return staged;
    }

    // True when the bytes decode without loss under their byte-order mark, or as UTF-8 without one.
    // Anything else is read through a host-dependent code page and cannot be written back faithfully.
    private static async Task<bool> IsUnicodeTextFileAsync(string path, CancellationToken ct)
    {
        var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        return SourceFileEncoding.IsLosslessUnicode(bytes);
    }

    /// <summary>
    /// The facade replaces the source type's declaration, so a registration statement inside a
    /// member the facade drops (a method that moved to a partition, a migrated field's initializer)
    /// is absent from the facade text and is never rewritten. Counts the source-type registrations
    /// in the original text against the facade's and warns for every excess one: a registration in
    /// a partitioned method names its partition, any other gets the generic warning.
    /// </summary>
    private static void WarnAboutRegistrationsDroppedFromFacade(
        SplitServiceContext context,
        string sourceType,
        string filePath,
        IReadOnlyList<SplitRegistrationMatch> originalMatches,
        int facadeMatchCount,
        List<string> warnings)
    {
        var dropped = originalMatches.Count - facadeMatchCount;
        if (dropped <= 0)
        {
            return;
        }

        var movedTo = new List<string>();
        foreach (var match in originalMatches)
        {
            var anchor = (SyntaxNode?)match.Statement ?? match.Invocation;
            if (anchor.FirstAncestorOrSelf<MemberDeclarationSyntax>() is MethodDeclarationSyntax { Parent: TypeDeclarationSyntax owner } method &&
                string.Equals(owner.Identifier.ValueText, sourceType, StringComparison.Ordinal) &&
                context.MemberToPartition.TryGetValue(method.Identifier.ValueText, out var partition))
            {
                movedTo.Add(partition.TypeName);
            }
        }

        if (movedTo.Count > 0)
        {
            warnings.Add(
                $"{movedTo.Count} '{sourceType}' DI registration statement(s) in '{filePath}' sit inside member(s) that moved to partition " +
                $"{string.Join(", ", movedTo.Distinct(StringComparer.Ordinal).Select(name => $"'{name}'"))}; the statement now lives in that partition's file " +
                "and was not rewritten. Wire the partition registrations manually.");
        }

        var unplaced = dropped - movedTo.Count;
        if (unplaced > 0)
        {
            warnings.Add(
                $"{unplaced} '{sourceType}' DI registration statement(s) in '{filePath}' were not carried onto the facade (they sat in a member the facade drops) " +
                "and were not rewritten. Inspect the file manually.");
        }
    }

    /// <summary>
    /// One warning per statement that cannot be rewritten or is rewritten with something left for the
    /// caller, and one per semantic registration (by line) that no found statement covers.
    /// </summary>
    private static void WarnAboutRegistrationsNotRewritten(
        string sourceType,
        string filePath,
        IReadOnlyList<SplitRegistrationMatch> matches,
        IReadOnlyDictionary<int, int>? semanticLineCounts,
        List<string> warnings)
    {
        foreach (var match in matches)
        {
            var location = $"'{sourceType}' registration at '{filePath}':{match.Line}";
            if (match.IsTryAdd)
                warnings.Add($"{location}: TryAdd registrations are not rewritten. Wire the partition registrations manually.");
            else if (match.IsServiceDescriptor)
                warnings.Add($"{location}: ServiceDescriptor registrations are not rewritten. Wire the partition registrations manually.");
            else if (match.IsKeyed)
                warnings.Add($"{location}: Keyed registrations are not rewritten. Wire the partition registrations manually.");
            else if (match.IsHostedService)
                warnings.Add($"{location}: AddHostedService registrations are not rewritten. Wire the partition registrations manually.");
            else if (match.Statement is null)
                warnings.Add($"{location}: no textual rewrite matched it. Inspect the file manually.");
            else if (!match.HasStatementListParent)
                warnings.Add($"{location} was not rewritten: it is the body of a statement without braces. Add braces or wire the partitions manually.");
            else if (!match.HasRepeatableReceiver)
                warnings.Add($"{location} was not rewritten: it uses a non-repeatable receiver expression. Wire the partition registrations manually.");
            else if (match.HasExtraArguments)
                warnings.Add($"{location} passes arguments (a factory or instance) and was left unchanged; update it for the facade constructor, which now takes the partitions.");
        }

        foreach (var (line, count) in (semanticLineCounts ?? ImmutableDictionary<int, int>.Empty).OrderBy(entry => entry.Key))
        {
            var found = matches.Count(match => !match.IsTryAdd && match.Line == line);
            for (var i = found; i < count; i++)
            {
                warnings.Add($"'{sourceType}' registration at '{filePath}':{line}: no textual rewrite matched it. Inspect the file manually.");
            }
        }
    }

    /// <summary>
    /// Semantic registrations of the source type as path -> line -> number of calls. A linked or
    /// multi-targeted file is scanned once per project, so a line counts the most any one project saw.
    /// </summary>
    private async Task<Dictionary<string, Dictionary<int, int>>> CountSemanticRegistrationsAsync(
        string workspaceId, Solution solution, string sourceIdentity, CancellationToken ct)
    {
        var counts = new Dictionary<string, Dictionary<int, int>>(FileSystemPath.Comparer);
        foreach (var projectName in solution.Projects.Select(project => project.Name).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var registrations = await _diRegistrationService.GetDiRegistrationsAsync(workspaceId, projectName, ct).ConfigureAwait(false);
            var projectCounts = registrations
                .Where(registration => DiRegistrationBinding.TypeIdentity(registration.ServiceType) == sourceIdentity ||
                    DiRegistrationBinding.TypeIdentity(registration.ImplementationType) == sourceIdentity)
                .GroupBy(registration => (Path: Path.GetFullPath(registration.FilePath), registration.Line));
            foreach (var group in projectCounts)
            {
                if (!counts.TryGetValue(group.Key.Path, out var lines))
                    counts[group.Key.Path] = lines = [];
                lines[group.Key.Line] = Math.Max(lines.GetValueOrDefault(group.Key.Line), group.Count());
            }
        }

        return counts;
    }

    private static string InsertPartitionRegistrations(
        string content,
        IReadOnlyList<SplitRegistrationMatch> matches,
        string namespaceName,
        IReadOnlyList<SplitServicePartition> partitions,
        CancellationToken ct)
    {
        var text = SourceText.From(content);
        var lineBreak = LineBreakFor(text);
        var insertions = matches
            .Where(match => match.Statement is not null)
            .GroupBy(match => match.Statement!.SpanStart)
            .Select(group =>
            {
                var position = group.Key;
                var indent = ExtractIndent(text, text.Lines.GetLineFromPosition(position).LineNumber + 1);
                var emitted = new StringBuilder();
                var seen = new HashSet<(string Receiver, DiRegistrationCallStyle Style, string? StaticTarget, string Lifetime)>();
                foreach (var match in group)
                {
                    if (!seen.Add((match.RootReceiverText, match.CallStyle, match.StaticTargetText, match.Lifetime)))
                        continue;

                    var qualifier = PartitionQualifier(namespaceName, match.Model, position, ct);
                    foreach (var partition in partitions)
                    {
                        emitted.Append(FormatPartitionRegistration(match, $"{qualifier}{partition.TypeName}"))
                               .Append(lineBreak)
                               .Append(indent);
                    }
                }

                return new TextChange(new TextSpan(position, 0), emitted.ToString());
            });
        return text.WithChanges(insertions).ToString();
    }

    private static string FormatPartitionRegistration(SplitRegistrationMatch match, string qualifiedPartitionType) =>
        match.CallStyle switch
        {
            DiRegistrationCallStyle.ExplicitStatic =>
                $"{match.StaticTargetText}.Add{match.Lifetime}<{qualifiedPartitionType}>({match.RootReceiverText});",
            DiRegistrationCallStyle.BareStatic =>
                $"Add{match.Lifetime}<{qualifiedPartitionType}>({match.RootReceiverText});",
            _ =>
                $"{match.RootReceiverText}.Add{match.Lifetime}<{qualifiedPartitionType}>();",
        };

    // Partitions are emitted at namespace level in namespaceName, whatever the registration's type
    // argument spells; qualify them unless that namespace is in scope at the statement.
    private static string PartitionQualifier(string namespaceName, SemanticModel? model, int position, CancellationToken ct)
    {
        if (model is not null)
        {
            if (namespaceName.Length == 0)
                return string.Empty;

            for (var enclosing = model.GetEnclosingSymbol(position, ct)?.ContainingNamespace;
                 enclosing is { IsGlobalNamespace: false };
                 enclosing = enclosing.ContainingNamespace)
            {
                if (enclosing.ToDisplayString() == namespaceName)
                    return string.Empty;
            }

            if (model.GetImportScopes(position, ct).SelectMany(scope => scope.Imports)
                .Any(import => import.NamespaceOrType is INamespaceSymbol imported && imported.ToDisplayString() == namespaceName))
            {
                return string.Empty;
            }
        }

        return namespaceName.Length == 0 ? "global::" : $"global::{namespaceName}.";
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
            partitionMembers.Add(BuildInjectingConstructor(partitionTypeName, partitionInjections));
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
    /// Builds a constructor that reproduces the given source-constructor copies: one parameter per
    /// distinct source parameter (in source order, so optional parameters stay last) and one
    /// assignment per field, in source statement order, using the source right-hand side verbatim.
    /// Targets are always <c>this.</c>-qualified: the constructor may also declare partition
    /// parameters, and any parameter named like a field would otherwise capture the assignment
    /// (<c>repo = repo;</c> assigns the parameter to itself and leaves the field null).
    /// </summary>
    private static ConstructorDeclarationSyntax BuildInjectingConstructor(
        string typeName, IReadOnlyList<ConstructorInjection> injections)
    {
        var parameters = injections
            .OrderBy(injection => injection.ParameterIndex)
            .Select(injection => injection.Parameter)
            .DistinctBy(parameter => parameter.Identifier.ValueText, StringComparer.Ordinal)
            .Select(parameter => parameter.WithoutTrivia())
            .ToArray();

        var assignments = injections
            .OrderBy(injection => injection.StatementIndex)
            .Select(injection => (StatementSyntax)SyntaxFactory.ExpressionStatement(
                SyntaxFactory.AssignmentExpression(
                    SyntaxKind.SimpleAssignmentExpression,
                    SyntaxFactory.MemberAccessExpression(
                        SyntaxKind.SimpleMemberAccessExpression,
                        SyntaxFactory.ThisExpression(),
                        SyntaxFactory.IdentifierName(injection.FieldName)),
                    injection.Value.WithoutTrivia())));

        return SyntaxFactory.ConstructorDeclaration(typeName)
            .AddModifiers(SyntaxFactory.Token(SyntaxKind.PublicKeyword))
            .WithParameterList(SyntaxFactory.ParameterList(SyntaxFactory.SeparatedList(parameters)))
            .WithBody(SyntaxFactory.Block(assignments));
    }

    /// <summary>
    /// Builds the facade by replacing only the source type's declaration node within the
    /// original compilation unit. The type keeps its attributes, modifiers, base list,
    /// constraints, and every non-method member (constants, static members, properties,
    /// events, nested types). Changes to its members:
    /// <list type="bullet">
    /// <item>partitioned methods become forwarding stubs in their original positions;</item>
    /// <item>instance constructors are replaced by the partition-injecting facade constructor, which
    /// also injects every retained field the dropped constructors assigned;</item>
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
        // Only a readonly, constructor-injected field is resolved from DI for each owner; that is
        // one shared value only under a singleton registration (tracked by
        // split-service-with-di-identity-semantics for transient/scoped lifetimes).
        var fieldOwners = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var partition in partitions)
        {
            var methods = partitionedMethods
                .Where(method => memberToPartition[method.Identifier.ValueText].TypeName == partition.TypeName)
                .ToArray();
            foreach (var declarator in ResolveFieldsReferencedByMethods(context.FieldDeclarations, methods)
                .SelectMany(field => field.Declaration.Variables))
            {
                var name = declarator.Identifier.ValueText;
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

        // Fields that stay on the facade and were assigned by the dropped source constructor are
        // injected through the facade constructor exactly as partitions inject theirs
        // (BuildInjectingConstructor), or they would stay null at runtime.
        var retainedFieldNames = context.FieldDeclarations
            .Where(field => !IsDroppedField(field))
            .SelectMany(field => field.Declaration.Variables)
            .Select(declarator => declarator.Identifier.ValueText)
            .ToHashSet(StringComparer.Ordinal);
        var retainedInjections = context.ConstructorInjections.Values
            .Where(injection => retainedFieldNames.Contains(injection.FieldName))
            .ToArray();

        var facadeMembers = new List<MemberDeclarationSyntax>();
        facadeMembers.AddRange(BuildFacadeInjectionMembers(sourceType, partitions, retainedInjections));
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
                    // Replaced by the partition-injecting facade constructor.
                    break;
                case FieldDeclarationSyntax field when IsDroppedField(field):
                    break;
                default:
                    facadeMembers.Add(member);
                    break;
            }
        }

        var facadeDeclaration = originalDeclaration.WithMembers(SyntaxFactory.List(facadeMembers));
        return context.Root.ReplaceNode(originalDeclaration, facadeDeclaration);
    }

    /// <summary>
    /// The facade drops the instance constructor and each partition gets a generated one, so the
    /// split can only reproduce a single constructor that does nothing but copy parameters into
    /// instance fields (<c>_x = x;</c> or <c>_x = x ?? throw ...;</c>). Returns those copies keyed
    /// by field name; throws on constructor overloads (which would collapse into one generated
    /// constructor) and on any other constructor logic (guard clauses, computed values, property
    /// assignments, event subscriptions), which the split would otherwise silently lose.
    /// </summary>
    private static Dictionary<string, ConstructorInjection> CollectConstructorInjections(
        TypeDeclarationSyntax typeDeclaration,
        string sourceType,
        IReadOnlyList<FieldDeclarationSyntax> instanceFields)
    {
        var injections = new Dictionary<string, ConstructorInjection>(StringComparer.Ordinal);
        var instanceConstructors = typeDeclaration.Members.OfType<ConstructorDeclarationSyntax>()
            .Where(ctor => !IsStatic(ctor.Modifiers))
            .ToArray();
        if (instanceConstructors.Length > 1)
        {
            throw new PublicInvalidOperationException(
                $"'{sourceType}' declares {instanceConstructors.Length} instance constructors; split_service_with_di_preview " +
                "generates a single facade constructor and cannot preserve an overload set. Reduce it to one constructor, then split.");
        }

        if (instanceConstructors.Length == 0)
        {
            return injections;
        }

        var ctor = instanceConstructors[0];
        var declarators = instanceFields
            .SelectMany(field => field.Declaration.Variables)
            .ToDictionary(declarator => declarator.Identifier.ValueText, StringComparer.Ordinal);
        var parameters = ctor.ParameterList.Parameters;
        IEnumerable<(SyntaxNode Node, ExpressionSyntax? Expression)> statements = ctor.ExpressionBody is { } arrow
            ? [(arrow.Expression, arrow.Expression)]
            : (ctor.Body?.Statements ?? default).Select(
                statement => ((SyntaxNode)statement, (statement as ExpressionStatementSyntax)?.Expression));

        var statementIndex = 0;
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
            if (target is null || !declarators.TryGetValue(target, out var declarator) || injections.ContainsKey(target))
            {
                var location = node.GetLocation().GetLineSpan();
                throw new PublicInvalidOperationException(
                    $"A constructor of '{sourceType}' does more than copy parameters into fields (statement {statementIndex + 1} at " +
                    $"{Path.GetFileName(location.Path)}:{location.StartLinePosition.Line + 1}); " +
                    "split_service_with_di_preview replaces it with a generated facade constructor and cannot carry that logic. " +
                    "Reduce the constructor to one assignment per field from a parameter, then split.");
            }

            // The generated constructors assign only what the source constructor assigned; a
            // copy that overrides an initializer would leave each owner with a different value
            // depending on construction order, so refuse it.
            if (declarator.Initializer is not null)
            {
                throw new PublicInvalidOperationException(
                    $"A constructor of '{sourceType}' assigns field '{target}', which also has an initializer; " +
                    "the generated constructors cannot reproduce an initializer overridden by the constructor. " +
                    "Remove the initializer or the constructor assignment, then split.");
            }

            var value = ((AssignmentExpressionSyntax)expression!).Right;
            injections[target] = new ConstructorInjection(target, parameters[parameterIndex], parameterIndex, statementIndex++, value);
        }

        return injections;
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
    /// A partition constructor carries the source parameters and <c>?? throw</c> values verbatim,
    /// but the partition does not carry the source type's other members. Refuses when a copied
    /// parameter type, default value, attribute, or guard names a member of the source type
    /// (a constant default, a static guard helper, a nested type), which would not compile there.
    /// </summary>
    private static void RefuseInjectionsNamingSourceMembers(
        TypeDeclarationSyntax sourceDeclaration,
        string partitionTypeName,
        IReadOnlyList<ConstructorInjection> partitionInjections)
    {
        var sourceMemberNames = CollectSourceMemberNames(sourceDeclaration);

        foreach (var injection in partitionInjections)
        {
            var parameterName = injection.Parameter.Identifier.ValueText;
            var sourceMember = new SyntaxNode[] { injection.Parameter, injection.Value }
                .SelectMany(node => node.DescendantNodesAndSelf().OfType<SimpleNameSyntax>())
                .Select(name => name.Identifier.ValueText)
                .FirstOrDefault(name => name != parameterName && sourceMemberNames.Contains(name));
            if (sourceMember is not null)
            {
                throw new PublicInvalidOperationException(
                    $"The constructor copy into '{injection.FieldName}' names " +
                    $"'{sourceMember}', a member of the source type that partition '{partitionTypeName}' would not contain. " +
                    "Inline or move that value out of the source type, then split.");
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

    private static IEnumerable<MemberDeclarationSyntax> BuildFacadeInjectionMembers(
        string sourceType,
        IReadOnlyList<SplitServicePartition> partitions,
        IReadOnlyList<ConstructorInjection> retainedInjections)
    {
        // Private readonly field per partition, injected via constructor.
        var fieldMembers = partitions
            .Select(partition => SyntaxFactory.FieldDeclaration(
                SyntaxFactory.VariableDeclaration(SyntaxFactory.ParseTypeName(partition.TypeName))
                    .AddVariables(SyntaxFactory.VariableDeclarator(FacadePartitionFieldName(partition.TypeName))))
                .AddModifiers(
                    SyntaxFactory.Token(SyntaxKind.PrivateKeyword),
                    SyntaxFactory.Token(SyntaxKind.ReadOnlyKeyword)))
            .ToArray();

        // Constructor taking one parameter per partition.
        var ctorParameters = partitions
            .Select(partition => SyntaxFactory.Parameter(SyntaxFactory.Identifier(LowerFirst(partition.TypeName)))
                .WithType(SyntaxFactory.ParseTypeName(partition.TypeName)))
            .ToArray();
        var ctorBody = SyntaxFactory.Block(partitions.Select(partition =>
            SyntaxFactory.ExpressionStatement(
                SyntaxFactory.AssignmentExpression(
                    SyntaxKind.SimpleAssignmentExpression,
                    SyntaxFactory.IdentifierName(FacadePartitionFieldName(partition.TypeName)),
                    SyntaxFactory.IdentifierName(LowerFirst(partition.TypeName))))));
        // Retained fields reproduce the source constructor's copies, exactly as partitions do.
        var retainedInjection = BuildInjectingConstructor(sourceType, retainedInjections);
        var partitionParameterNames = ctorParameters.Select(parameter => parameter.Identifier.ValueText).ToHashSet(StringComparer.Ordinal);
        var collision = retainedInjection.ParameterList.Parameters
            .FirstOrDefault(parameter => partitionParameterNames.Contains(parameter.Identifier.ValueText));
        if (collision is not null)
        {
            throw new PublicInvalidOperationException(
                $"Facade constructor parameter '{collision.Identifier.ValueText}' would be declared twice: a retained field and a " +
                "partition map to the same name. Rename the partition type or the field, then split.");
        }

        var constructor = SyntaxFactory.ConstructorDeclaration(sourceType)
            .AddModifiers(SyntaxFactory.Token(SyntaxKind.PublicKeyword))
            .AddParameterListParameters(ctorParameters)
            .AddParameterListParameters(retainedInjection.ParameterList.Parameters.ToArray())
            .WithBody(ctorBody.AddStatements(retainedInjection.Body!.Statements.ToArray()));

        return fieldMembers
            .Append<MemberDeclarationSyntax>(constructor)
            .Select(member => member.WithAdditionalAnnotations(Formatter.Annotation));
    }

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
