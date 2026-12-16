using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Helpers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.Extensions.Logging;

namespace RoslynMcp.Roslyn.Services;

public sealed class SymbolSearchService : ISymbolSearchService
{
    private readonly IWorkspaceManager _workspace;
    private readonly ICompilationCache _compilationCache;
    private readonly ILogger<SymbolSearchService> _logger;

    public SymbolSearchService(IWorkspaceManager workspace, ICompilationCache compilationCache, ILogger<SymbolSearchService> logger)
    {
        _workspace = workspace;
        _compilationCache = compilationCache;
        _logger = logger;
    }

    // symbol-search-partial-match-gap: `FindSourceDeclarationsWithPatternAsync` matches against
    // simple names and handles camelCase/substring at that level, but cannot hit queries that
    // mention any containing namespace (e.g. "Conversation.Manager" won't reach
    // `ITChatBot.Conversation.ConversationManager` because Roslyn's pattern matcher runs on the
    // simple-name level). We augment the primary pattern search with a fully-qualified-name
    // substring pass that walks the solution's named types so namespace-qualified queries
    // surface the declaration.
    private static readonly SymbolDisplayFormat QualifiedNameOnlyFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.None,
        memberOptions: SymbolDisplayMemberOptions.IncludeContainingType,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.None);

    public async Task<IReadOnlyList<SymbolDto>> SearchSymbolsAsync(
        string workspaceId, string query, string? projectFilter, string? kindFilter, string? namespaceFilter, int maxResults, CancellationToken ct)
    {
        _logger.LogDebug("SymbolSearchService.SearchSymbolsAsync: workspaceId={WorkspaceId} query={Query} projectFilter={ProjectFilter} kindFilter={KindFilter} namespaceFilter={NamespaceFilter} maxResults={MaxResults}", workspaceId, query, projectFilter, kindFilter, namespaceFilter, maxResults);
        var solution = _workspace.GetCurrentSolution(workspaceId);
        var results = new List<SymbolDto>();
        var seenKeys = new HashSet<(string? Assembly, string Display)>();

        var selectedProjects = ResolveSelectedProjects(solution, projectFilter);
        if (selectedProjects is { Count: 0 })
            return [];

        await RunPrimaryPatternSearchAsync(
            solution, query, maxResults, kindFilter, namespaceFilter, selectedProjects, results, seenKeys, ct).ConfigureAwait(false);

        // symbol-search-partial-match-gap: FQN-substring pass. Only runs when we still have
        // budget under `maxResults` — most queries are single-word simple-name lookups and the
        // primary pattern search already nails those.
        if (results.Count < maxResults && !ct.IsCancellationRequested)
        {
            await RunFqnSubstringFallbackAsync(
                solution, workspaceId, _compilationCache, query, maxResults, kindFilter, namespaceFilter, selectedProjects, results, seenKeys, ct).ConfigureAwait(false);
        }

        return results;
    }

    // null = unfiltered (whole solution). Otherwise the projects whose name matches, so admission
    // is by declaring project. A linked file has one path in several projects, so a path-based
    // check would admit a sibling-only declaration.
    private static IReadOnlyList<Project>? ResolveSelectedProjects(Solution solution, string? projectFilter)
    {
        if (projectFilter is null)
            return null;

        // A blank filter names no project. Handle it before the helper, which treats blank as "all".
        if (string.IsNullOrWhiteSpace(projectFilter))
            return [];

        return ProjectFilterHelper.FilterProjects(solution, projectFilter).ToList();
    }

    private static async Task RunPrimaryPatternSearchAsync(
        Solution solution,
        string query,
        int limit,
        string? kindFilter,
        string? namespaceFilter,
        IReadOnlyList<Project>? selectedProjects,
        List<SymbolDto> results,
        HashSet<(string? Assembly, string Display)> seenKeys,
        CancellationToken ct)
    {
        if (selectedProjects is null)
        {
            var symbols = await SymbolFinder.FindSourceDeclarationsWithPatternAsync(
                solution, query, SymbolFilter.All, ct).ConfigureAwait(false);
            AddDeclarations(symbols, limit, kindFilter, namespaceFilter, solution, results, seenKeys, ct);
            return;
        }

        foreach (var project in selectedProjects)
        {
            var symbols = await SymbolFinder.FindSourceDeclarationsWithPatternAsync(
                project, query, SymbolFilter.All, ct).ConfigureAwait(false);
            if (!AddDeclarations(symbols, limit, kindFilter, namespaceFilter, solution, results, seenKeys, ct))
                return;
        }
    }

    private static bool AddDeclarations(
        IEnumerable<ISymbol> symbols,
        int limit,
        string? kindFilter,
        string? namespaceFilter,
        Solution solution,
        List<SymbolDto> results,
        HashSet<(string? Assembly, string Display)> seenKeys,
        CancellationToken ct)
    {
        foreach (var symbol in symbols)
        {
            if (!TryAddSymbol(symbol, limit, kindFilter, namespaceFilter, solution, results, seenKeys, ct))
                return false;
        }

        return true;
    }

    private static async Task RunFqnSubstringFallbackAsync(
        Solution solution,
        string workspaceId,
        ICompilationCache compilationCache,
        string query,
        int limit,
        string? kindFilter,
        string? namespaceFilter,
        IReadOnlyList<Project>? selectedProjects,
        List<SymbolDto> results,
        HashSet<(string? Assembly, string Display)> seenKeys,
        CancellationToken ct)
    {
        IEnumerable<Project> projects = selectedProjects is null ? solution.Projects : selectedProjects;
        foreach (var project in projects)
        {
            if (ct.IsCancellationRequested) break;
            if (results.Count >= limit) break;

            var compilation = await compilationCache.GetCompilationAsync(workspaceId, project, ct).ConfigureAwait(false);
            if (compilation is null) continue;

            // Filtered: walk only this project's own source. The merged view (compilation.GlobalNamespace)
            // also contains referenced assemblies' types, which a project filter must not admit.
            var root = selectedProjects is null ? compilation.GlobalNamespace : compilation.Assembly.GlobalNamespace;
            if (!CollectFqnMatchesForNamespace(
                root, query, limit, kindFilter, namespaceFilter, solution, results, seenKeys, ct))
            {
                break;
            }
        }
    }

    private static bool CollectFqnMatchesForNamespace(
        INamespaceSymbol root,
        string query,
        int limit,
        string? kindFilter,
        string? namespaceFilter,
        Solution solution,
        List<SymbolDto> results,
        HashSet<(string? Assembly, string Display)> seenKeys,
        CancellationToken ct)
    {
        foreach (var typeSymbol in RoslynSymbolTraversal.EnumerateNamedTypes(root))
        {
            if (ct.IsCancellationRequested) return false;
            if (results.Count >= limit) return false;

            var fqn = typeSymbol.ToDisplayString(QualifiedNameOnlyFormat);
            if (fqn.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0)
                continue;

            if (!TryAddSymbol(typeSymbol, limit, kindFilter, namespaceFilter, solution, results, seenKeys, ct))
                return false;

            // Also walk members whose FQN (Namespace.Type.Member) matches.
            foreach (var member in typeSymbol.GetMembers())
            {
                if (ct.IsCancellationRequested) return false;
                if (results.Count >= limit) return false;
                if (member.IsImplicitlyDeclared) continue;

                var memberFqn = member.ToDisplayString(QualifiedNameOnlyFormat);
                if (memberFqn.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                if (!TryAddSymbol(member, limit, kindFilter, namespaceFilter, solution, results, seenKeys, ct))
                    return false;
            }
        }

        return true;
    }

    private static bool TryAddSymbol(
        ISymbol symbol,
        int limit,
        string? kindFilter,
        string? namespaceFilter,
        Solution solution,
        List<SymbolDto> results,
        HashSet<(string? Assembly, string Display)> seenKeys,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return false;
        if (results.Count >= limit) return false;

        if (kindFilter is not null && !MatchesKind(symbol, kindFilter))
            return true;

        if (namespaceFilter is not null && NamespaceNameIdentity.Of(symbol.ContainingNamespace) != NamespaceNameIdentity.Of(namespaceFilter))
            return true;

        // The same symbol surfaces from both passes for simple names, possibly as different
        // compilation instances, so a source declaration is identified by (assembly name, display).
        // Namespaces (no single declaring assembly) and metadata symbols (one library type arrives
        // under differently named reference assemblies across target frameworks) use display alone.
        var assembly = symbol is not INamespaceSymbol && symbol.Locations.Any(static l => l.IsInSource)
            ? symbol.ContainingAssembly?.Identity.Name
            : null;
        var key = (assembly, symbol.ToDisplayString());
        if (!seenKeys.Add(key)) return true;

        results.Add(SymbolMapper.ToDto(symbol, solution));
        return true;
    }

    public async Task<SymbolDto?> GetSymbolInfoAsync(string workspaceId, SymbolLocator locator, CancellationToken ct, bool allowAdjacent = false)
    {
        _logger.LogDebug("SymbolSearchService.GetSymbolInfoAsync: workspaceId={WorkspaceId} locator={Locator} allowAdjacent={AllowAdjacent}", workspaceId, locator, allowAdjacent);
        var solution = _workspace.GetCurrentSolution(workspaceId);
        // symbol-info-lenient-whitespace-resolution: the tool flag maps inversely — strict=true
        // when the caller has NOT opted into adjacent-token walking. Default false preserves
        // the stricter contract against silent whitespace drift.
        var symbol = await SymbolResolver.ResolveAsync(solution, locator, ct, strict: !allowAdjacent).ConfigureAwait(false);
        if (symbol is null && locator.HasMetadataName)
            throw await SymbolResolver.CreateSymbolNotFoundExceptionAsync(solution, locator, ct).ConfigureAwait(false);

        return symbol is not null ? SymbolMapper.ToDto(symbol, solution) : null;
    }

    public async Task<IReadOnlyList<DocumentSymbolDto>> GetDocumentSymbolsAsync(string workspaceId, string filePath, CancellationToken ct)
    {
        _logger.LogDebug("SymbolSearchService.GetDocumentSymbolsAsync: workspaceId={WorkspaceId} filePath={FilePath}", workspaceId, filePath);
        var solution = _workspace.GetCurrentSolution(workspaceId);
        var document = SymbolResolver.FindDocument(solution, filePath);
        if (document is null)
            throw new FileNotFoundException($"Source file not found in the loaded workspace: {filePath}");

        var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
        if (root is null) return [];

        return CollectSymbols(root, ct);
    }

    // document-symbols-accepts-symbol-handle: locator-based overload — resolves the locator to
    // an ISymbol, extracts its first source location path, then delegates to the filePath overload.
    // Throws KeyNotFoundException when the locator cannot be resolved or has no source location
    // (e.g. BCL types defined only in metadata).
    public async Task<IReadOnlyList<DocumentSymbolDto>> GetDocumentSymbolsAsync(string workspaceId, SymbolLocator locator, CancellationToken ct)
    {
        _logger.LogDebug("SymbolSearchService.GetDocumentSymbolsAsync(locator): workspaceId={WorkspaceId} locator={Locator}", workspaceId, locator);
        locator.Validate();
        var solution = _workspace.GetCurrentSolution(workspaceId);
        var symbol = await SymbolResolver.ResolveAsync(solution, locator, ct).ConfigureAwait(false);
        if (symbol is null)
            throw new KeyNotFoundException($"No symbol could be resolved for the given locator.");

        var sourcePath = symbol.Locations
            .FirstOrDefault(l => l.IsInSource)
            ?.GetLineSpan().Path;

        if (sourcePath is null)
            throw new KeyNotFoundException(
                $"Symbol '{symbol.ToDisplayString()}' has no source location. Symbols defined only in metadata (e.g. BCL types) cannot be used with document_symbols.");

        return await GetDocumentSymbolsAsync(workspaceId, sourcePath, ct).ConfigureAwait(false);
    }

    private static bool MatchesKind(ISymbol symbol, string kindFilter)
    {
        var kinds = new[]
        {
            symbol.Kind.ToString(),
            symbol is INamedTypeSymbol namedType ? namedType.TypeKind.ToString() : null
        };

        return kinds.Any(kind => string.Equals(kind, kindFilter, StringComparison.OrdinalIgnoreCase));
    }

    private static IReadOnlyList<DocumentSymbolDto> CollectSymbols(SyntaxNode node, CancellationToken ct)
    {
        var symbols = new List<DocumentSymbolDto>();

        foreach (var child in node.ChildNodes().OfType<MemberDeclarationSyntax>())
        {
            if (ct.IsCancellationRequested) break;

            switch (child)
            {
                case NamespaceDeclarationSyntax ns:
                    symbols.Add(Outline(ns, ns.Name.ToString(), "Namespace", CollectSymbols(ns, ct)));
                    break;
                case FileScopedNamespaceDeclarationSyntax fns:
                    symbols.AddRange(CollectSymbols(fns, ct));
                    break;
                case TypeDeclarationSyntax type:
                    var kind = type switch
                    {
                        ClassDeclarationSyntax => "Class",
                        InterfaceDeclarationSyntax => "Interface",
                        StructDeclarationSyntax => "Struct",
                        RecordDeclarationSyntax r => r.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword) ? "RecordStruct" : "Record",
                        _ => "Type"
                    };
                    symbols.Add(Outline(type, type.Identifier.Text, kind, CollectSymbols(type, ct)));
                    break;
                case EnumDeclarationSyntax enumeration:
                    symbols.Add(Outline(enumeration, enumeration.Identifier.Text, "Enum",
                        enumeration.Members.Select(m => Outline(m, m.Identifier.Text, "EnumMember", null)).ToList()));
                    break;
                case DelegateDeclarationSyntax declaration:
                    symbols.Add(Outline(declaration, declaration.Identifier.Text, "Delegate", null));
                    break;
                case BaseFieldDeclarationSyntax field when node is TypeDeclarationSyntax:
                    foreach (var variable in field.Declaration.Variables)
                    {
                        symbols.Add(Outline(field, variable.Identifier.Text, field is EventFieldDeclarationSyntax ? "Event" : "Field", null));
                    }
                    break;
                default:
                    if (node is TypeDeclarationSyntax && OutlineMember(child) is { } member)
                        symbols.Add(member);
                    break;
            }
        }

        return symbols;
    }

    private static DocumentSymbolDto? OutlineMember(MemberDeclarationSyntax member) => member switch
    {
        MethodDeclarationSyntax method => Outline(method, method.Identifier.Text, "Method", null),
        PropertyDeclarationSyntax property => Outline(property, property.Identifier.Text, "Property", null),
        EventDeclarationSyntax evt => Outline(evt, evt.Identifier.Text, "Event", null),
        ConstructorDeclarationSyntax ctor => Outline(ctor, ctor.Identifier.Text, "Constructor", null),
        DestructorDeclarationSyntax dtor => Outline(dtor, $"~{dtor.Identifier.Text}", "Destructor", null),
        IndexerDeclarationSyntax indexer => Outline(indexer, "this", "Indexer", null),
        OperatorDeclarationSyntax op => Outline(op,
            $"operator {CheckedPrefix(op.CheckedKeyword)}{op.OperatorToken.Text}", "Operator", null),
        ConversionOperatorDeclarationSyntax conversion => Outline(conversion,
            $"{conversion.ImplicitOrExplicitKeyword.Text} operator {CheckedPrefix(conversion.CheckedKeyword)}{conversion.Type}",
            "ConversionOperator", null),
        _ => null
    };

    private static string CheckedPrefix(SyntaxToken keyword) => keyword.IsKind(SyntaxKind.CheckedKeyword) ? "checked " : "";

    private static DocumentSymbolDto Outline(
        MemberDeclarationSyntax declaration, string name, string kind, IReadOnlyList<DocumentSymbolDto>? children)
    {
        var span = declaration.GetLocation().GetLineSpan();
        var modifiers = declaration is NamespaceDeclarationSyntax or EnumMemberDeclarationSyntax
            ? null
            : declaration.Modifiers.Select(m => m.Text).ToList();
        return new DocumentSymbolDto(name, kind, modifiers,
            span.StartLinePosition.Line + 1, span.EndLinePosition.Line + 1, children);
    }
}
