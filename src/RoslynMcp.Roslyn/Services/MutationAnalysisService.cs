using System.Collections.Concurrent;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Contracts;
using RoslynMcp.Roslyn.Helpers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Operations;

namespace RoslynMcp.Roslyn.Services;

public sealed class MutationAnalysisService : IMutationAnalysisService
{
    private readonly IWorkspaceManager _workspace;
    private readonly ICompilationCache _compilationCache;

    public MutationAnalysisService(IWorkspaceManager workspace, ICompilationCache compilationCache)
    {
        _workspace = workspace;
        _compilationCache = compilationCache;
    }

    public async Task<ImpactAnalysisDto?> AnalyzeImpactAsync(
        string workspaceId,
        SymbolLocator locator,
        ImpactAnalysisPaging paging,
        CancellationToken ct)
    {
        var solution = _workspace.GetCurrentSolution(workspaceId);
        // Throw on unresolved symbol so callers see a structured NotFound envelope
        // (matches find_references contract).
        var symbol = await SymbolResolver.ResolveOrThrowAsync(solution, locator, ct).ConfigureAwait(false);

        var references = await SymbolFinder.FindReferencesAsync(symbol, solution, ct).ConfigureAwait(false);
        var refLocations = references.SelectMany(r => r.Locations).ToList();
        var materialized = await ReferenceLocationMaterializer.MaterializeAsync(refLocations, ct).ConfigureAwait(false);

        var directRefs = new List<LocationDto>(materialized.Count);
        var affectedDeclarations = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var affectedProjects = new HashSet<string>();

        foreach (var item in materialized)
        {
            directRefs.Add(item.Dto);
            if (item.ContainingSymbol is not null)
                affectedDeclarations.Add(item.ContainingSymbol);
            affectedProjects.Add(item.Source.Document.Project.Name);
        }

        if (symbol is INamedTypeSymbol namedType)
        {
            var implementations = await SymbolFinder.FindImplementationsAsync(namedType, solution, cancellationToken: ct).ConfigureAwait(false);
            foreach (var impl in implementations)
                affectedDeclarations.Add(impl);

            var derived = await SymbolFinder.FindDerivedClassesAsync(namedType, solution, cancellationToken: ct).ConfigureAwait(false);
            foreach (var d in derived)
                affectedDeclarations.Add(d);
        }

        // FLAG-3D: Stable sort + paginate references and declarations server-side. The full
        // counts are kept on the DTO so callers can detect when more pages are available.
        var orderedRefs = directRefs
            .OrderBy(r => r.FilePath ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(r => r.StartLine)
            .ThenBy(r => r.StartColumn)
            .ToList();
        var totalRefs = orderedRefs.Count;
        var refOffset = Math.Max(0, paging.ReferencesOffset);
        var refLimit = Math.Max(1, paging.ReferencesLimit);
        var pagedRefs = orderedRefs.Skip(refOffset).Take(refLimit).ToList();
        var hasMoreRefs = refOffset + pagedRefs.Count < totalRefs;

        var orderedDecls = affectedDeclarations
            .Select(s => SymbolMapper.ToDto(s, solution))
            .OrderBy(d => d.FullyQualifiedName, StringComparer.Ordinal)
            .ThenBy(d => d.Name, StringComparer.Ordinal)
            .ToList();
        var totalDecls = orderedDecls.Count;
        var declLimit = Math.Max(1, paging.DeclarationsLimit);
        var pagedDecls = orderedDecls.Take(declLimit).ToList();
        var hasMoreDecls = pagedDecls.Count < totalDecls;

        var summary = $"Symbol '{symbol.Name}' has {totalRefs} reference(s) across {affectedProjects.Count} project(s), " +
                       $"affecting {totalDecls} declaration(s)." +
                       (hasMoreRefs || hasMoreDecls
                           ? $" Showing {pagedRefs.Count} reference(s) (offset {refOffset}, limit {refLimit}) " +
                             $"and {pagedDecls.Count} declaration(s) (limit {declLimit}). Pass referencesOffset/referencesLimit/declarationsLimit to page."
                           : string.Empty);

        return new ImpactAnalysisDto(
            SymbolMapper.ToDto(symbol, solution),
            pagedRefs,
            pagedDecls,
            affectedProjects.OrderBy(p => p, StringComparer.Ordinal).ToList(),
            summary,
            TotalDirectReferences: totalRefs,
            TotalAffectedDeclarations: totalDecls,
            HasMoreReferences: hasMoreRefs,
            HasMoreDeclarations: hasMoreDecls,
            ReferencesOffset: refOffset,
            ReferencesLimit: refLimit);
    }

    public async Task<IReadOnlyList<PropertyWriteDto>> FindPropertyWritesAsync(string workspaceId, SymbolLocator locator, CancellationToken ct)
    {
        var (writes, _) = await FindPropertyWritesWithMetadataAsync(workspaceId, locator, ct).ConfigureAwait(false);
        return writes;
    }

    /// <summary>
    /// FLAG-3C: Same as <see cref="FindPropertyWritesAsync"/> but returns a tuple including
    /// the resolved symbol kind so the tool layer can disambiguate "zero writes to property"
    /// from "position resolved to a non-property symbol".
    /// </summary>
    public async Task<(IReadOnlyList<PropertyWriteDto> Writes, string? ResolvedSymbolKind)> FindPropertyWritesWithMetadataAsync(
        string workspaceId, SymbolLocator locator, CancellationToken ct)
    {
        var solution = _workspace.GetCurrentSolution(workspaceId);
        var symbol = await SymbolResolver.ResolveAsync(solution, locator, ct).ConfigureAwait(false);
        if (symbol is null) return ([], null);
        if (symbol is not IPropertySymbol property) return ([], symbol.Kind.ToString());

        var references = await SymbolFinder.FindReferencesAsync(property, solution, ct).ConfigureAwait(false);
        var refLocations = references.SelectMany(r => r.Locations).ToList();
        var materialized = await ReferenceLocationMaterializer.MaterializeAsync(refLocations, ct).ConfigureAwait(false);

        var results = new List<PropertyWriteDto>();
        foreach (var item in materialized)
        {
            if (item.SyntaxRoot is null) continue;

            var refNode = item.SyntaxRoot.FindNode(item.Source.Location.SourceSpan);

            // Classify the syntactic shape of the write. Null => this reference is a read, skip.
            var writeKind = ClassifyWriteReference(refNode);
            if (writeKind is null) continue;

            var location = SymbolMapper.WithPathFallback(item.Dto, item.Source.Document) with { Classification = writeKind };

            results.Add(new PropertyWriteDto(writeKind, location));
        }

        // find-property-writes-positional-record-silent-zero:
        // Positional-record primary-ctor-bound properties are assigned implicitly at each
        // `new T(value)` site. `SymbolFinder.FindReferencesAsync(property, ...)` attributes
        // those writes to the primary-ctor parameter (a distinct symbol) which itself has no
        // by-name references from positional arguments, so the sweep above sees zero writes
        // even though every construction writes to the property.
        //
        // Fix: detect positional-record primary-ctor-bound properties and additionally walk
        // references to the record's primary constructor (IMethodSymbol), emitting a
        // PrimaryConstructorBind bucket at each construction site. The parameter-index match
        // (property name -> parameter ordinal) ensures we only light up writes to this
        // specific property, not every positional slot on the record.
        if (TryGetPrimaryConstructorParameterIndex(property) is int parameterIndex)
        {
            var primaryCtor = GetPrimaryConstructor(property.ContainingType);
            if (primaryCtor is not null)
            {
                var ctorRefs = await SymbolFinder.FindReferencesAsync(primaryCtor, solution, ct).ConfigureAwait(false);
                var ctorRefLocations = ctorRefs.SelectMany(r => r.Locations).ToList();
                var ctorMaterialized = await ReferenceLocationMaterializer.MaterializeAsync(ctorRefLocations, ct).ConfigureAwait(false);

                foreach (var item in ctorMaterialized)
                {
                    if (item.SyntaxRoot is null) continue;

                    var refNode = item.SyntaxRoot.FindNode(item.Source.Location.SourceSpan);
                    var argLocation = FindPositionalArgumentLocation(refNode, parameterIndex);
                    if (argLocation is null) continue;

                    var lineSpan = argLocation.GetLineSpan();
                    var preview = await SymbolResolver.GetPreviewTextAsync(item.Source.Document, argLocation, ct).ConfigureAwait(false);
                    var containingMember = item.ContainingSymbol?.ToDisplayString();
                    var location = SymbolMapper.ToRequiredLocationDto(
                        lineSpan, item.Source.Document.FilePath ?? item.Source.Document.Name, containingMember, preview, "PrimaryConstructorBind");

                    results.Add(new PropertyWriteDto("PrimaryConstructorBind", location));
                }
            }
        }

        return (results, "Property");
    }

    /// <summary>
    /// Returns the primary-constructor parameter ordinal for a positional-record synthesized
    /// property, or <see langword="null"/> when the property is not a positional-record
    /// primary-ctor-bound property. Positional-record synthesized properties have a single
    /// <see cref="ISymbol.DeclaringSyntaxReferences"/> entry whose syntax is a
    /// <see cref="ParameterSyntax"/> inside a <see cref="RecordDeclarationSyntax"/>
    /// parameter list.
    /// </summary>
    private static int? TryGetPrimaryConstructorParameterIndex(IPropertySymbol property)
    {
        var containingType = property.ContainingType;
        if (containingType is null || !containingType.IsRecord) return null;

        foreach (var declRef in property.DeclaringSyntaxReferences)
        {
            if (declRef.GetSyntax() is not ParameterSyntax paramSyntax) continue;
            if (paramSyntax.Parent is not ParameterListSyntax paramList) continue;
            if (paramList.Parent is not RecordDeclarationSyntax) continue;

            for (var i = 0; i < paramList.Parameters.Count; i++)
            {
                if (paramList.Parameters[i] == paramSyntax) return i;
            }
        }

        return null;
    }

    /// <summary>
    /// Returns the canonical primary constructor for a positional record — the
    /// <see cref="IMethodSymbol"/> whose <see cref="ISymbol.DeclaringSyntaxReferences"/>
    /// resolves to the <see cref="RecordDeclarationSyntax"/> itself (pattern mirrors
    /// <c>RecordFieldAdditionService.ExtractPositionalParameters</c>). Returns
    /// <see langword="null"/> for non-positional records.
    /// </summary>
    private static IMethodSymbol? GetPrimaryConstructor(INamedTypeSymbol containingType)
    {
        foreach (var ctor in containingType.InstanceConstructors)
        {
            foreach (var declRef in ctor.DeclaringSyntaxReferences)
            {
                if (declRef.GetSyntax() is RecordDeclarationSyntax recordDecl && recordDecl.ParameterList is not null)
                {
                    return ctor;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Given a construction-site reference to a primary constructor (i.e. a node inside a
    /// <c>new T(arg0, arg1, ...)</c> or <c>new(arg0, arg1, ...)</c> expression), returns the
    /// location of the positional argument at <paramref name="parameterIndex"/>, or
    /// <see langword="null"/> when the reference is not a positional-ctor construction site
    /// (e.g. a deconstruction pattern, a derived-record primary-base call, or when the index
    /// is out of range for the argument list).
    /// </summary>
    private static Location? FindPositionalArgumentLocation(SyntaxNode refNode, int parameterIndex)
    {
        // Walk up to the ObjectCreation / ImplicitObjectCreation / PrimaryConstructorBaseType
        // node, then index into its ArgumentList.
        for (var current = refNode; current is not null; current = current.Parent)
        {
            BaseArgumentListSyntax? argList = current switch
            {
                ObjectCreationExpressionSyntax oc => oc.ArgumentList,
                ImplicitObjectCreationExpressionSyntax ioc => ioc.ArgumentList,
                PrimaryConstructorBaseTypeSyntax pcb => pcb.ArgumentList,
                _ => null,
            };
            if (argList is ArgumentListSyntax args)
            {
                if (parameterIndex < 0 || parameterIndex >= args.Arguments.Count) return null;
                return args.Arguments[parameterIndex].GetLocation();
            }

            // Stop walking when we leave the enclosing statement / member (the reference is
            // not inside a construction expression).
            if (current is StatementSyntax or MemberDeclarationSyntax) break;
        }

        return null;
    }

    public async Task<IReadOnlyList<TypeUsageDto>> FindTypeUsagesAsync(string workspaceId, SymbolLocator locator, CancellationToken ct)
    {
        var solution = _workspace.GetCurrentSolution(workspaceId);
        // Throw on unresolved symbol so callers see a structured NotFound envelope
        // (matches find_references contract).
        var symbol = await SymbolResolver.ResolveOrThrowAsync(solution, locator, ct).ConfigureAwait(false);

        var references = await SymbolFinder.FindReferencesAsync(symbol, solution, ct).ConfigureAwait(false);
        var refLocations = references.SelectMany(r => r.Locations).ToList();
        var materialized = await ReferenceLocationMaterializer.MaterializeAsync(refLocations, ct).ConfigureAwait(false);

        var results = new List<TypeUsageDto>(materialized.Count);
        foreach (var item in materialized)
        {
            if (item.SyntaxRoot is null) continue;

            // find-type-usages-cref-classification: descend into structured trivia so that
            // references inside <see cref="X"/> / <seealso cref="X"/> / <exception cref="X"/>
            // doc-comment attributes resolve to the cref node, not the declaration the doc
            // comment is attached to. Without descendIntoTrivia:true the classifier defaults
            // to Other for every doc-comment cref reference.
            var refNode = item.SyntaxRoot.FindNode(item.Source.Location.SourceSpan, findInsideTrivia: true);
            var classification = ClassifyTypeUsage(refNode, symbol);

            // LocationDto exposes classifications as strings; use the enum member name so the
            // nested value remains stable and round-trippable without a second vocabulary.
            var location = SymbolMapper.WithPathFallback(item.Dto, item.Source.Document) with { Classification = classification.ToString() };

            results.Add(new TypeUsageDto(location));
        }

        return results;
    }

    public async Task<TypeMutationDto?> FindTypeMutationsAsync(string workspaceId, SymbolLocator locator, CancellationToken ct)
    {
        var solution = _workspace.GetCurrentSolution(workspaceId);
        var symbol = await SymbolResolver.ResolveAsync(solution, locator, ct).ConfigureAwait(false);
        if (symbol is not INamedTypeSymbol namedType) return null;

        var compilation = await ResolveContainingCompilationAsync(workspaceId, solution, namedType, ct).ConfigureAwait(false);
        var candidates = GetMutationCandidates(namedType, compilation, ct);

        if (candidates.Length == 0)
        {
            return CreateTypeMutationDto(namedType, solution, []);
        }

        var mutatingMembers = await BuildMutatingMembersAsync(solution, namedType, candidates, ct).ConfigureAwait(false);
        return CreateTypeMutationDto(namedType, solution, mutatingMembers);
    }

    private async Task<Compilation?> ResolveContainingCompilationAsync(
        string workspaceId,
        Solution solution,
        INamedTypeSymbol namedType,
        CancellationToken ct)
    {
        // A name lookup can return a retargeted symbol from a referencing project.
        // The declaration tree identifies the project that owns the method bodies.
        var declarationTree = namedType.Locations.FirstOrDefault(location => location.IsInSource)?.SourceTree;
        if (declarationTree is not null && solution.GetDocument(declarationTree) is { Project: var declaringProject })
        {
            return await _compilationCache.GetCompilationAsync(workspaceId, declaringProject, ct).ConfigureAwait(false);
        }

        foreach (var project in solution.Projects)
        {
            var projectCompilation = await _compilationCache.GetCompilationAsync(workspaceId, project, ct).ConfigureAwait(false);
            if (projectCompilation is null)
            {
                continue;
            }

            if (SymbolEqualityComparer.Default.Equals(projectCompilation.Assembly, namedType.ContainingAssembly))
            {
                return projectCompilation;
            }
        }

        return null;
    }

    private static MutationCandidate[] GetMutationCandidates(
        INamedTypeSymbol namedType, Compilation? compilation, CancellationToken ct)
    {
        // Filter to mutating members up front so we can fan out the expensive
        // SymbolFinder.FindReferencesAsync calls in parallel while preserving declaration order.
        // Each candidate carries its computed scope list so we don't recompute it inside the parallel
        // member tasks.
        return namedType.GetMembers()
            .Select(member => new MutationCandidate(member, ClassifyMutationScopes(member, compilation, ct)))
            .Where(candidate => candidate.Scopes is not null && candidate.Scopes.Count > 0)
            .ToArray();
    }

    private async Task<MutatingMemberDto[]> BuildMutatingMembersAsync(
        Solution solution,
        INamedTypeSymbol namedType,
        IReadOnlyList<MutationCandidate> candidates,
        CancellationToken ct)
    {
        // Concurrent caches shared across the parallel member tasks. Roslyn's per-document
        // caches mean these are mostly redundant after warmup, but the dictionary still saves
        // the async-state-machine cost on hot documents.
        var rootCache = new ConcurrentDictionary<DocumentId, SyntaxNode?>();
        var modelCache = new ConcurrentDictionary<DocumentId, SemanticModel?>();
        var parallelism = Math.Clamp(Environment.ProcessorCount, 4, 16);
        using var semaphore = new SemaphoreSlim(parallelism, parallelism);

        var memberTasks = new Task<MutatingMemberDto>[candidates.Count];
        for (var i = 0; i < candidates.Count; i++)
        {
            memberTasks[i] = BuildMutatingMemberAsync(
                solution,
                namedType,
                candidates[i],
                rootCache,
                modelCache,
                semaphore,
                ct);
        }

        return await Task.WhenAll(memberTasks).ConfigureAwait(false);
    }

    private async Task<MutatingMemberDto> BuildMutatingMemberAsync(
        Solution solution,
        INamedTypeSymbol namedType,
        MutationCandidate candidate,
        ConcurrentDictionary<DocumentId, SyntaxNode?> rootCache,
        ConcurrentDictionary<DocumentId, SemanticModel?> modelCache,
        SemaphoreSlim semaphore,
        CancellationToken ct)
    {
        await semaphore.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var callers = new List<MutationCallerDto>();
            var references = await SymbolFinder.FindReferencesAsync(candidate.Member, solution, ct).ConfigureAwait(false);

            foreach (var refSymbol in references)
            {
                foreach (var refLocation in refSymbol.Locations)
                {
                    var caller = await BuildMutationCallerAsync(
                        refLocation,
                        namedType,
                        rootCache,
                        modelCache,
                        ct).ConfigureAwait(false);
                    if (caller is not null)
                    {
                        callers.Add(caller);
                    }
                }
            }

            var memberLoc = candidate.Member.Locations.FirstOrDefault(location => location.IsInSource);
            return new MutatingMemberDto(
                Name: candidate.Member.Name,
                FullyQualifiedName: candidate.Member.ToDisplayString(),
                Kind: candidate.Member.Kind.ToString(),
                FilePath: memberLoc?.GetLineSpan().Path,
                Line: memberLoc?.GetLineSpan().StartLinePosition.Line + 1,
                ExternalCallers: callers,
                MutationScopes: candidate.Scopes!);
        }
        finally
        {
            semaphore.Release();
        }
    }

    private async Task<MutationCallerDto?> BuildMutationCallerAsync(
        ReferenceLocation refLocation,
        INamedTypeSymbol namedType,
        ConcurrentDictionary<DocumentId, SyntaxNode?> rootCache,
        ConcurrentDictionary<DocumentId, SemanticModel?> modelCache,
        CancellationToken ct)
    {
        var doc = refLocation.Document;
        var root = await GetCachedSyntaxRootAsync(doc, rootCache, ct).ConfigureAwait(false);
        var model = await GetCachedSemanticModelAsync(doc, modelCache, ct).ConfigureAwait(false);

        // For interface-implemented members (e.g. Dispose), filter to only calls
        // where the receiver type matches the target type.
        if (root is not null && model is not null && !IsReceiverOfTargetType(root, model, refLocation.Location, namedType, ct))
        {
            return null;
        }

        var containingSymbol = root is not null && model is not null
            ? SymbolServiceHelpers.GetContainingSymbolFromRoot(root, model, refLocation.Location, ct)
            : null;

        // Skip calls from within the type itself (internal mutators calling each other).
        if (containingSymbol is not null &&
            SymbolEqualityComparer.Default.Equals(containingSymbol.ContainingType, namedType))
        {
            return null;
        }

        var preview = await SymbolResolver.GetPreviewTextAsync(doc, refLocation.Location, ct).ConfigureAwait(false);
        var phase = ClassifyCallerPhase(root, model, refLocation.Location, namedType);
        var lineSpan = refLocation.Location.GetLineSpan();
        var containingMember = containingSymbol?.ToDisplayString();
        var location = SymbolMapper.ToRequiredLocationDto(
            lineSpan, doc.FilePath ?? doc.Name, containingMember, preview, phase);

        return new MutationCallerDto(phase, location);
    }

    private static async Task<SyntaxNode?> GetCachedSyntaxRootAsync(
        Document document,
        ConcurrentDictionary<DocumentId, SyntaxNode?> rootCache,
        CancellationToken ct)
    {
        // ConcurrentDictionary has no async value factory, so we check-then-add.
        // The race is benign: at worst two members fetch the same document's root concurrently
        // and one TryAdd loses; the result is identical.
        if (rootCache.TryGetValue(document.Id, out var root))
        {
            return root;
        }

        root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
        rootCache.TryAdd(document.Id, root);
        return root;
    }

    private static async Task<SemanticModel?> GetCachedSemanticModelAsync(
        Document document,
        ConcurrentDictionary<DocumentId, SemanticModel?> modelCache,
        CancellationToken ct)
    {
        if (modelCache.TryGetValue(document.Id, out var model))
        {
            return model;
        }

        model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
        modelCache.TryAdd(document.Id, model);
        return model;
    }

    private static TypeMutationDto CreateTypeMutationDto(
        INamedTypeSymbol namedType,
        Solution solution,
        IReadOnlyList<MutatingMemberDto> mutatingMembers)
    {
        var summary = $"Type '{namedType.Name}' has {mutatingMembers.Count} mutating member(s) " +
                      $"with {mutatingMembers.Sum(member => member.ExternalCallers.Count)} external caller(s).";

        return new TypeMutationDto(
            Type: SymbolMapper.ToDto(namedType, solution),
            MutatingMembers: mutatingMembers,
            Summary: summary);
    }


    private sealed record MutationCandidate(ISymbol Member, IReadOnlyList<string>? Scopes);

    /// <summary>
    /// Classifies a property reference as a write and returns the bucket name, or
    /// <see langword="null"/> if the reference is a read. Buckets (see
    /// <see cref="PropertyWriteDto.WriteKind"/>): <c>"ObjectInitializer"</c>,
    /// <c>"Assignment"</c>, <c>"OutRef"</c>.
    /// </summary>
    private static string? ClassifyWriteReference(SyntaxNode refNode)
    {
        // Object initializer member assignment: { Prop = value } — includes `with { Prop = value }`
        // because WithInitializerExpressionSyntax shares the InitializerExpressionSyntax base.
        if (refNode.Parent is AssignmentExpressionSyntax assignInInit &&
            assignInInit.Left == refNode &&
            assignInInit.Parent is InitializerExpressionSyntax)
            return "ObjectInitializer";

        // Regular assignment: target = value
        if (refNode.Parent is AssignmentExpressionSyntax directAssign && directAssign.Left == refNode)
            return "Assignment";

        // MemberAccess on left of assignment: obj.Prop = value
        if (refNode.Parent is MemberAccessExpressionSyntax memberAccess &&
            memberAccess.Parent is AssignmentExpressionSyntax memberAssign &&
            memberAssign.Left == memberAccess)
            return "Assignment";

        // out or ref argument
        if (refNode.Parent is ArgumentSyntax arg &&
            (arg.RefKindKeyword.IsKind(SyntaxKind.OutKeyword) || arg.RefKindKeyword.IsKind(SyntaxKind.RefKeyword)))
            return "OutRef";

        return null;
    }

    private static TypeUsageClassification ClassifyTypeUsage(SyntaxNode refNode, ISymbol referencedSymbol)
    {
        // find-type-usages-cref-classification: doc-comment references (`<see cref="X"/>`,
        // `<seealso cref="X"/>`, `<exception cref="X"/>`) live inside a CrefSyntax or
        // XmlCrefAttributeSyntax ancestor. Detect that first so the reference is bucketed as
        // Documentation instead of falling through to the code-context classifier and
        // landing in Other.
        if (IsInsideDocCommentCref(refNode))
        {
            return TypeUsageClassification.Documentation;
        }

        var parent = refNode.Parent;
        if (parent is null) return TypeUsageClassification.Other;

        var typeNode = refNode;
        while (parent is QualifiedNameSyntax or AliasQualifiedNameSyntax or NullableTypeSyntax or ArrayTypeSyntax)
        {
            typeNode = parent;
            parent = parent.Parent;
            if (parent is null) return TypeUsageClassification.Other;
        }

        return ClassifyTypeUsageAfterWalk(typeNode, parent, referencedSymbol);
    }

    private static bool IsInsideDocCommentCref(SyntaxNode refNode)
    {
        foreach (var ancestor in refNode.AncestorsAndSelf())
        {
            // `CrefSyntax` is the common base for all cref variants (NameMemberCref, TypeCref,
            // QualifiedCref, ConversionOperatorMemberCref, IndexerMemberCref, OperatorMemberCref).
            if (ancestor is CrefSyntax) return true;
            if (ancestor is XmlCrefAttributeSyntax) return true;
            // Stop walking once we leave the doc comment trivia boundary.
            if (ancestor is DocumentationCommentTriviaSyntax) return true;
        }
        return false;
    }

    /// <summary>
    /// Classifies a type-usage syntactic context into a mutation category after the ancestor walk.
    /// </summary>
    /// <remarks>
    /// WS2 session 2.10 disposition (2026-04-21): considered-and-rejected for extraction.
    /// cc=21, MI=50 — dense switch-over-closed-kind-set pattern; the high-cc/high-MI shape
    /// signals the structure is already clear. See inline note above for rationale.
    /// </remarks>
    // WS2 session 2.10 — rejected for extraction (2026-04-21). cc=21, MI=50. Same
    // dense-switch-over-closed-kind-set pattern as SideEffectClassifier.ClassifyMethod —
    // the switch arms classify a single syntactic usage into a mutation category. Each
    // arm is a short match; extraction would raise helper count without reader benefit.
    // See the closed backlog row top10-complexity-hotspots-not-yet-extracted for
    // session-level disposition rationale.
    private static TypeUsageClassification ClassifyTypeUsageAfterWalk(SyntaxNode typeNode, SyntaxNode parent, ISymbol referencedSymbol)
    {
        // Static class usage at call sites: TypeName.Member (expression is the type identifier).
        if (referencedSymbol is INamedTypeSymbol { IsStatic: true } &&
            parent is MemberAccessExpressionSyntax ma &&
            ma.Expression.Equals(typeNode))
        {
            return TypeUsageClassification.StaticMemberAccess;
        }

        return parent switch
        {
            TypeArgumentListSyntax => TypeUsageClassification.GenericArgument,
            MethodDeclarationSyntax methodDecl when methodDecl.ReturnType == typeNode => TypeUsageClassification.MethodReturnType,
            LocalFunctionStatementSyntax localFunc when localFunc.ReturnType == typeNode => TypeUsageClassification.MethodReturnType,
            ParameterSyntax param when param.Type == typeNode => TypeUsageClassification.MethodParameter,
            PropertyDeclarationSyntax propDecl when propDecl.Type == typeNode => TypeUsageClassification.PropertyType,
            VariableDeclarationSyntax varDecl when varDecl.Type == typeNode => varDecl.Parent is FieldDeclarationSyntax
                ? TypeUsageClassification.FieldType
                : TypeUsageClassification.LocalVariable,
            SimpleBaseTypeSyntax or BaseListSyntax => TypeUsageClassification.BaseType,
            CastExpressionSyntax castExpr when castExpr.Type == typeNode => TypeUsageClassification.Cast,
            BinaryExpressionSyntax binaryAs when binaryAs.IsKind(SyntaxKind.AsExpression) && binaryAs.Right == typeNode => TypeUsageClassification.Cast,
            IsPatternExpressionSyntax => TypeUsageClassification.TypeCheck,
            BinaryExpressionSyntax binaryIs when binaryIs.IsKind(SyntaxKind.IsExpression) => TypeUsageClassification.TypeCheck,
            TypePatternSyntax or DeclarationPatternSyntax => TypeUsageClassification.TypeCheck,
            ObjectCreationExpressionSyntax objCreate when objCreate.Type == typeNode => TypeUsageClassification.ObjectCreation,
            ImplicitObjectCreationExpressionSyntax => TypeUsageClassification.ObjectCreation,
            _ => TypeUsageClassification.Other,
        };
    }

    /// <summary>
    /// Classifies a member as mutating and returns the full list of detected mutation scopes.
    /// Returns <see langword="null"/> if the member does not mutate at all. Each scope follows
    /// <see cref="SideEffectClassifier.Scopes"/>: FieldWrite (settable property or instance-field
    /// reassignment), CollectionWrite (Add/Remove/Clear-style call), IO/Network/Process/Database
    /// (calls into the catalogued side-effect APIs). A method performing compound mutations
    /// (e.g. both <c>IO</c> and <c>CollectionWrite</c>) returns every applicable scope.
    ///
    /// Body scopes require a semantic model for the source declaration.
    /// </summary>
    private static IReadOnlyList<string>? ClassifyMutationScopes(
        ISymbol member, Compilation? compilation, CancellationToken ct)
    {
        if (member.IsStatic) return null;

        if (member.DeclaredAccessibility != Accessibility.Private && TryClassifyPropertyMutationScopes(member, out var propertyScopes))
        {
            return propertyScopes;
        }

        if (member is not IMethodSymbol method ||
            method.MethodKind is not (MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation))
        {
            return null;
        }

        return ClassifyMethodMutationScopes(method, compilation, ct);
    }

    private static bool TryClassifyPropertyMutationScopes(ISymbol member, out IReadOnlyList<string>? scopes)
    {
        scopes = null;
        if (member is not IPropertySymbol property ||
            property.SetMethod is null ||
            property.SetMethod.IsInitOnly ||
            property.SetMethod.DeclaredAccessibility == Accessibility.Private)
        {
            return false;
        }

        scopes = new[] { SideEffectClassifier.Scopes.FieldWrite };
        return true;
    }

    private static IReadOnlyList<string>? ClassifyMethodMutationScopes(
        IMethodSymbol method, Compilation? compilation, CancellationToken ct)
    {
        var byName = IsMutatingByName(method);
        var bodySymbol = method.PartialImplementationPart ?? method;
        var declaration = bodySymbol.DeclaringSyntaxReferences.FirstOrDefault();
        if (compilation is null || declaration is null || !compilation.ContainsSyntaxTree(declaration.SyntaxTree))
        {
            return byName ? new[] { SideEffectClassifier.Scopes.FieldWrite } : null;
        }

        var methodNode = declaration.GetSyntax(ct);
        var model = compilation.GetSemanticModel(declaration.SyntaxTree);
        var directOnly = method.DeclaredAccessibility == Accessibility.Private;
        var (fieldWrite, collectionWrite) =
            model.GetOperation(methodNode, ct) is { } body &&
            model.GetDeclaredSymbol(methodNode, ct) is IMethodSymbol sourceMethod
                ? ClassifyStateWrites(body, sourceMethod.ContainingType, directOnly, ct)
                : (false, false);
        if (directOnly && !fieldWrite && !collectionWrite)
        {
            return null;
        }

        var syntax = directOnly
            ? methodNode.DescendantNodes(node => !IsDeferredBody(node))
            : methodNode.DescendantNodes();
        var sideEffectScope = SideEffectClassifier.ClassifyMethodSideEffects(syntax, model, ct);
        var scopes = new List<string>();
        if (sideEffectScope is not null)
        {
            scopes.Add(sideEffectScope);
        }

        if (fieldWrite)
        {
            scopes.Add(SideEffectClassifier.Scopes.FieldWrite);
        }

        if (collectionWrite)
        {
            scopes.Add(SideEffectClassifier.Scopes.CollectionWrite);
        }

        return scopes.Count > 0 ? scopes : byName ? new[] { SideEffectClassifier.Scopes.FieldWrite } : null;
    }

    private static bool IsDeferredBody(SyntaxNode node)
        => node is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax;

    /// <summary>
    /// Public API surface often mutates via Add*/Set*/Remove*/Clear* without obvious field
    /// writes in the body. Matched by naming convention before falling back to AST inspection.
    /// </summary>
    private static bool IsMutatingByName(IMethodSymbol method)
    {
        if (method.DeclaredAccessibility != Accessibility.Public || !method.ReturnsVoid)
            return false;

        return method.Name.StartsWith("Add", StringComparison.Ordinal)
            || method.Name.StartsWith("Set", StringComparison.Ordinal)
            || method.Name.StartsWith("Remove", StringComparison.Ordinal)
            || method.Name.StartsWith("Clear", StringComparison.Ordinal)
            || method.Name.StartsWith("Update", StringComparison.Ordinal)
            || method.Name.StartsWith("Insert", StringComparison.Ordinal);
    }

    private static (bool FieldWrite, bool CollectionWrite) ClassifyStateWrites(
        IOperation body, INamedTypeSymbol containingType, bool directOnly, CancellationToken ct)
    {
        var initializers = new Dictionary<ILocalSymbol, IOperation>(SymbolEqualityComparer.Default);
        var reboundLocals = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
        var writes = new List<IOperation>();
        var collectionReceivers = new List<(IOperation Receiver, bool FrameworkMutator)>();

        foreach (var operation in body.DescendantsAndSelf())
        {
            ct.ThrowIfCancellationRequested();
            if (operation is IVariableDeclaratorOperation
                { Symbol: { Type.IsReferenceType: true, RefKind: RefKind.None } local, Initializer.Value: { } initializer })
            {
                initializers.Add(local, initializer);
            }

            // A nested body may rebind a captured alias even when its writes are attributed separately.
            if (operation is ILocalReferenceOperation localReference && IsRefExpression(operation.Syntax))
            {
                reboundLocals.Add(localReference.Local);
            }

            var writtenTarget = operation switch
            {
                IAssignmentOperation assignment => assignment.Target,
                IIncrementOrDecrementOperation increment => increment.Target,
                IEventAssignmentOperation subscription => subscription.EventReference,
                IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } argument => argument.Value,
                _ => null,
            };
            if (writtenTarget is not null)
            {
                var attributeHere = operation is not IArgumentOperation && IsAttributedHere(operation);
                foreach (var target in GetStoreTargets(writtenTarget))
                {
                    if (target is ILocalReferenceOperation targetLocal)
                    {
                        reboundLocals.Add(targetLocal.Local);
                    }

                    if (attributeHere)
                    {
                        writes.Add(target);
                    }
                }
            }

            if (operation is IInvocationOperation invocation &&
                (IsCollectionMutator(invocation.TargetMethod.Name) || invocation.TargetMethod.ReducedFrom is not null))
            {
                var receiver = GetInvocationReceiver(invocation);
                if (invocation.TargetMethod.ReducedFrom?.Parameters.FirstOrDefault()?.RefKind == RefKind.Ref &&
                    receiver is ILocalReferenceOperation refReceiver)
                {
                    reboundLocals.Add(refReceiver.Local);
                }

                if (receiver is not null && IsCollectionMutator(invocation.TargetMethod.Name) && IsAttributedHere(invocation))
                {
                    collectionReceivers.Add((receiver, IsFrameworkCollectionMember(invocation.TargetMethod)));
                }
            }
        }

        foreach (var local in reboundLocals)
        {
            initializers.Remove(local);
        }

        bool IsOwned(IOperation? receiver) => IsOwnedReceiver(receiver, containingType, initializers, requireMember: false);
        var fieldWrite = writes.Any(target => target switch
        {
            IFieldReferenceOperation { Field.IsStatic: false } field => IsOwned(field.Instance),
            IPropertyReferenceOperation { Property: { IsStatic: false, IsIndexer: false } } property => IsOwned(property.Instance),
            IEventReferenceOperation { Event.IsStatic: false } subscribed => IsOwned(subscribed.Instance),
            _ => false,
        });
        // A mutator-named call counts when it binds to a framework collection member on owned state
        // (including the analyzed instance itself, e.g. a List<T> subclass calling Add), or when its
        // receiver path reaches owned state through a field, property or element. A same-named
        // user-defined method called on the instance itself is not a collection write.
        var collectionWrite = writes.Any(target => target switch
        {
            IArrayElementReferenceOperation element => IsOwned(element.ArrayReference),
            IImplicitIndexerReferenceOperation indexer => IsOwned(indexer.Instance),
            IInlineArrayAccessOperation inlineArray => IsOwned(inlineArray.Instance),
            IPropertyReferenceOperation { Property: { IsStatic: false, IsIndexer: true } } indexer => IsOwned(indexer.Instance),
            _ => false,
        }) || collectionReceivers.Any(call =>
            IsOwnedReceiver(call.Receiver, containingType, initializers, requireMember: !call.FrameworkMutator));
        return (fieldWrite, collectionWrite);

        bool IsAttributedHere(IOperation operation) => !directOnly || !operation.Syntax.Ancestors().Any(IsDeferredBody);
    }

    private static bool IsRefExpression(SyntaxNode syntax)
    {
        while (syntax.Parent is ParenthesizedExpressionSyntax parenthesized)
        {
            syntax = parenthesized;
        }

        return syntax.Parent is RefExpressionSyntax;
    }

    private static IEnumerable<IOperation> GetStoreTargets(IOperation target)
    {
        switch (target)
        {
            case ITupleOperation tuple:
                foreach (var element in tuple.Elements)
                {
                    foreach (var nested in GetStoreTargets(element))
                    {
                        yield return nested;
                    }
                }

                break;
            case IParenthesizedOperation parenthesized:
                foreach (var nested in GetStoreTargets(parenthesized.Operand))
                {
                    yield return nested;
                }

                break;
            default:
                yield return target;
                break;
        }
    }

    private static IOperation? GetInvocationReceiver(IInvocationOperation invocation)
    {
        if (invocation.Instance is not null)
        {
            return invocation.Instance;
        }

        // Roslyn also represents reduced extensions as static calls with an implicit
        // first argument. Explicit static calls have a source argument at that position.
        return invocation.TargetMethod.IsExtensionMethod
            ? invocation.Arguments.FirstOrDefault(argument =>
                argument.IsImplicit && argument.Parameter?.Ordinal == 0 && argument.Syntax is not ArgumentSyntax)?.Value
            : null;
    }

    private static IOperation? GetConditionalReceiver(IConditionalAccessInstanceOperation placeholder)
    {
        IOperation child = placeholder;
        for (var parent = child.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent is IConditionalAccessOperation access && ReferenceEquals(access.WhenNotNull, child))
            {
                return access.Operation;
            }

            child = parent;
        }

        return null;
    }

    private static bool IsOwnedReceiver(
        IOperation? receiver, INamedTypeSymbol containingType, Dictionary<ILocalSymbol, IOperation> initializers,
        bool requireMember)
    {
        var aliasesRemaining = initializers.Count;
        while (receiver is not null)
        {
            switch (receiver)
            {
                case IInstanceReferenceOperation instance:
                    return !requireMember && instance.ReferenceKind == InstanceReferenceKind.ContainingTypeInstance;
                case IParameterReferenceOperation parameter:
                    return !requireMember
                        && (parameter.Parameter.Type.IsReferenceType || parameter.Parameter.RefKind is RefKind.Ref or RefKind.Out)
                        && parameter.Type is INamedTypeSymbol parameterType
                        && ReceiverMatchesMutationTarget(parameterType, containingType);
                case ILocalReferenceOperation local:
                    if (aliasesRemaining-- == 0 || !initializers.TryGetValue(local.Local, out receiver))
                    {
                        return false;
                    }

                    break;
                case IFieldReferenceOperation { Field.IsStatic: false } field
                    when field.Field.Type.IsReferenceType || !field.Field.IsReadOnly:
                    requireMember = false;
                    receiver = field.Instance;
                    break;
                case IPropertyReferenceOperation { Property.IsStatic: false } property
                    when property.Property.Type.IsReferenceType || property.Property.ReturnsByRef:
                    requireMember = false;
                    receiver = property.Instance;
                    break;
                // Array and inline-array elements are variables, so a write through them reaches the container.
                case IArrayElementReferenceOperation element:
                    requireMember = false;
                    receiver = element.ArrayReference;
                    break;
                case IInlineArrayAccessOperation inlineArray:
                    requireMember = false;
                    receiver = inlineArray.Instance;
                    break;
                case IImplicitIndexerReferenceOperation indexer when ReturnsSharedState(indexer.IndexerSymbol):
                    requireMember = false;
                    receiver = indexer.Instance;
                    break;
                case IParenthesizedOperation parentheses:
                    receiver = parentheses.Operand;
                    break;
                case IConversionOperation { Conversion: { IsUserDefined: false } conversion } cast
                    when conversion.IsIdentity || (conversion.IsReference && cast.Operand.Type?.IsReferenceType == true):
                    receiver = cast.Operand;
                    break;
                case IConditionalAccessInstanceOperation placeholder:
                    receiver = GetConditionalReceiver(placeholder);
                    break;
                default:
                    return false;
            }
        }

        return false;
    }

    /// <summary>
    /// A by-value value-type result is a copy, so mutating it does not reach the indexed container.
    /// </summary>
    private static bool ReturnsSharedState(ISymbol indexerSymbol) => indexerSymbol switch
    {
        IPropertySymbol property => property.Type.IsReferenceType || property.ReturnsByRef,
        IMethodSymbol method => method.ReturnType.IsReferenceType || method.ReturnsByRef,
        _ => false,
    };

    /// <summary>
    /// True when the bound method is declared by, overrides, or implements a member of a type in a
    /// <c>System.Collections*</c> namespace (reduced extensions are judged by their static definition).
    /// </summary>
    private static bool IsFrameworkCollectionMember(IMethodSymbol method)
    {
        var definition = (method.ReducedFrom ?? method).OriginalDefinition;
        for (var current = definition; current is not null; current = current.OverriddenMethod?.OriginalDefinition)
        {
            if (IsCollectionsNamespace(current.ContainingType))
            {
                return true;
            }
        }

        var containingType = definition.ContainingType;
        return containingType is not null && containingType.AllInterfaces
            .Where(IsCollectionsNamespace)
            .SelectMany(contract => contract.GetMembers(definition.Name).OfType<IMethodSymbol>())
            .Any(member => SymbolEqualityComparer.Default.Equals(
                containingType.FindImplementationForInterfaceMember(member)?.OriginalDefinition, definition));

        static bool IsCollectionsNamespace(INamedTypeSymbol? type)
        {
            var name = type?.ContainingNamespace?.ToDisplayString();
            return name is not null &&
                (name == "System.Collections" || name.StartsWith("System.Collections.", StringComparison.Ordinal));
        }
    }

    private static bool IsCollectionMutator(string name)
        => name is "Add" or "Remove" or "Clear" or "Insert"
            or "RemoveAt" or "AddRange" or "RemoveAll"
            or "TryAdd" or "TryRemove" or "TryUpdate" or "AddOrUpdate" or "GetOrAdd"
            or "Push" or "Pop" or "TryPop"
            or "Enqueue" or "Dequeue" or "TryDequeue"
            or "Set" or "SetItem" or "Replace" or "Swap"
            or "ExceptWith" or "IntersectWith" or "SymmetricExceptWith" or "UnionWith";

    /// <summary>
    /// Checks if the reference location's invocation receiver is of the target type.
    /// Prevents over-matching for interface-implemented members like Dispose().
    /// </summary>
    private static bool IsReceiverOfTargetType(
        SyntaxNode root, SemanticModel model, Location location, INamedTypeSymbol targetType, CancellationToken ct)
    {
        var node = root.FindNode(location.SourceSpan);

        // Walk up to find the invocation or member access
        var memberAccess = node.FirstAncestorOrSelf<MemberAccessExpressionSyntax>();
        if (memberAccess is not null)
        {
            var expr = memberAccess.Expression;
            while (expr is ParenthesizedExpressionSyntax paren)
                expr = paren.Expression;

            var receiverTypeInfo = model.GetTypeInfo(expr, ct);
            var receiverType = receiverTypeInfo.Type ?? receiverTypeInfo.ConvertedType;
            if (receiverType is INamedTypeSymbol receiverNamed)
                return ReceiverMatchesMutationTarget(receiverNamed, targetType);
        }

        // For well-known interface methods (Dispose, GetHashCode, Equals, ToString),
        // require an explicit receiver match to prevent over-matching across all IDisposable etc.
        var invocation = node.FirstAncestorOrSelf<InvocationExpressionSyntax>();
        if (invocation?.Expression is IdentifierNameSyntax identName)
        {
            var methodName = identName.Identifier.Text;
            if (methodName is "Dispose" or "GetHashCode" or "Equals" or "ToString" or "CompareTo")
            {
                // No explicit receiver — could be any type. Reject to avoid over-matching.
                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// True when the call's receiver is the same type as the analyzed type, or a derived class instance
    /// (so external calls on subtypes are kept). Does not treat unrelated types as matching via shared interfaces.
    /// </summary>
    private static bool ReceiverMatchesMutationTarget(INamedTypeSymbol receiver, INamedTypeSymbol targetType)
    {
        if (SymbolEqualityComparer.Default.Equals(receiver, targetType))
            return true;

        for (var b = receiver.BaseType; b is not null; b = b.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(b, targetType))
                return true;
        }

        return false;
    }

    private static string ClassifyCallerPhase(SyntaxNode? root, SemanticModel? model, Location location, INamedTypeSymbol targetType)
    {
        if (root is null) return "Unknown";

        var node = root.FindNode(location.SourceSpan);

        // Check if inside an object initializer
        if (node.Ancestors().OfType<InitializerExpressionSyntax>()
            .Any(e => e.Kind() == SyntaxKind.ObjectInitializerExpression))
            return "Construction";

        // Check if inside a constructor
        if (node.Ancestors().OfType<ConstructorDeclarationSyntax>().Any())
            return "Construction";

        // Check if inside a method of the same type that returns void (builder-pattern heuristic)
        var enclosingMethod = node.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault();
        if (enclosingMethod is not null && model is not null)
        {
            var returnType = enclosingMethod.ReturnType.ToString();
            if (returnType is "void" or "Void")
            {
                var methodSymbol = model.GetDeclaredSymbol(enclosingMethod);
                if (methodSymbol?.ContainingType is not null &&
                    SymbolEqualityComparer.Default.Equals(methodSymbol.ContainingType, targetType))
                    return "Construction";
            }
        }

        return "PostConstruction";
    }
}
