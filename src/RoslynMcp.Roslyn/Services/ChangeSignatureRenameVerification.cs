using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using RoslynMcp.Core.Services;

namespace RoslynMcp.Roslyn.Services;

/// <summary>
/// Verifies a parameter rename candidate: it must introduce no compiler error, and the renamed parameter must be
/// referenced by exactly the sites that referenced it before.
/// </summary>
internal static class ChangeSignatureRenameVerification
{
    internal static async Task VerifyAsync(
        Solution original, Solution candidate, IParameterSymbol parameter, string newName, CancellationToken ct)
    {
        await RefuseNewErrorsAsync(original, candidate, ct).ConfigureAwait(false);

        var declaration = (ParameterSyntax)await parameter.DeclaringSyntaxReferences[0].GetSyntaxAsync(ct).ConfigureAwait(false);
        var document = original.GetDocument(declaration.SyntaxTree)
            ?? throw new PublicInvalidOperationException("A parameter declared in generated code cannot be renamed.");
        var root = await declaration.SyntaxTree.GetRootAsync(ct).ConfigureAwait(false);
        var index = root.DescendantNodes().OfType<ParameterSyntax>().ToList().IndexOf(declaration);
        var updated = candidate.GetDocument(document.Id)!;
        var updatedRoot = (await updated.GetSyntaxRootAsync(ct).ConfigureAwait(false))!;
        var model = (await updated.GetSemanticModelAsync(ct).ConfigureAwait(false))!;
        var renamed = model.GetDeclaredSymbol(updatedRoot.DescendantNodes().OfType<ParameterSyntax>().ElementAt(index), ct)!;

        string[] names = [parameter.Name, newName];
        var before = await ReferenceSitesAsync(original, parameter, names, ct).ConfigureAwait(false);
        var after = await ReferenceSitesAsync(candidate, renamed, names, ct).ConfigureAwait(false);
        if (!before.SequenceEqual(after))
            throw new PublicInvalidOperationException(
                "The new name would change what existing code binds to. Choose a name that is not already in use.");
    }

    private static async Task RefuseNewErrorsAsync(Solution original, Solution candidate, CancellationToken ct)
    {
        var changed = candidate.GetChanges(original).GetProjectChanges().Select(change => change.ProjectId).ToHashSet();
        var graph = original.GetProjectDependencyGraph();
        foreach (var id in changed.ToArray())
            changed.UnionWith(graph.GetProjectsThatTransitivelyDependOnThisProject(id));

        foreach (var id in changed)
        {
            var known = await ErrorCountsAsync(original.GetProject(id)!, ct).ConfigureAwait(false);
            var current = await ErrorCountsAsync(candidate.GetProject(id)!, ct).ConfigureAwait(false);
            if (current.FirstOrDefault(pair => pair.Value > known.GetValueOrDefault(pair.Key)) is { Key: { } diagnostic })
                throw new PublicInvalidOperationException(
                    "The requested signature change introduces compiler diagnostic " + diagnostic +
                    ". Choose a name that is not already in use.");
        }
    }

    internal static async Task<Dictionary<string, int>> ErrorCountsAsync(Project project, CancellationToken ct) =>
        (await project.GetCompilationAsync(ct).ConfigureAwait(false))!.GetDiagnostics(ct)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .CountBy(diagnostic => diagnostic.Id).ToDictionary();

    // Offsets move with the new name, so a site is identified by its position among the identifiers spelled with
    // either name. A count alone would accept a rename that loses one reference and captures another.
    private static async Task<List<(Guid Document, int Ordinal)>> ReferenceSitesAsync(
        Solution solution, ISymbol symbol, string[] names, CancellationToken ct)
    {
        var sites = new List<(Guid Document, int Ordinal)>();
        var locations = (await SymbolFinder.FindReferencesAsync(symbol, solution, ct).ConfigureAwait(false))
            .SelectMany(found => found.Locations);
        foreach (var group in locations.GroupBy(location => location.Document.Id))
        {
            var root = (await group.First().Document.GetSyntaxRootAsync(ct).ConfigureAwait(false))!;
            var spelled = root.DescendantTokens(descendIntoTrivia: true)
                .Where(token => token.IsKind(SyntaxKind.IdentifierToken) && names.Contains(token.ValueText))
                .Select(token => token.SpanStart).ToList();
            sites.AddRange(group.Select(location => location.Location.SourceSpan.Start).Distinct()
                .Select(start => (group.Key.Id, spelled.BinarySearch(start))));
        }
        sites.Sort();
        return sites;
    }
}
