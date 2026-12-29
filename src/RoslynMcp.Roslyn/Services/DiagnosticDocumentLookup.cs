using Microsoft.CodeAnalysis;
using RoslynMcp.Core.Services;

namespace RoslynMcp.Roslyn.Services;

/// <summary>
/// Locates one compiler or analyzer diagnostic at an exact source position.
/// </summary>
internal sealed class DiagnosticDocumentLookup(ICompilationCache compilationCache)
{
    private readonly ICompilationCache _compilationCache = compilationCache;

    public async Task<DiagnosticLookupResult> FindAsync(
        string workspaceId,
        Solution solution,
        DiagnosticLookupTarget target,
        IReadOnlyList<Diagnostic>? cachedDiagnostics,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (cachedDiagnostics is not null)
        {
            var cached = FindMatch(
                cachedDiagnostics,
                target);
            if (cached is not null)
            {
                return new DiagnosticLookupResult(cached, FullScanDiagnostics: null);
            }
        }

        var documentDiagnostic = await FindInDocumentAsync(
            workspaceId,
            solution,
            target,
            ct).ConfigureAwait(false);
        if (documentDiagnostic is not null)
        {
            return new DiagnosticLookupResult(
                documentDiagnostic,
                FullScanDiagnostics: null);
        }

        var allDiagnostics = await CollectSolutionDiagnosticsAsync(
            workspaceId,
            solution,
            ct).ConfigureAwait(false);
        return new DiagnosticLookupResult(
            FindMatch(allDiagnostics, target),
            allDiagnostics);
    }

    /// <summary>
    /// Applies suppressors to a raw <see cref="FindAsync"/> match. A linked or multi-targeted file
    /// stays reported while any project holding it leaves the diagnostic unsuppressed.
    /// </summary>
    public async Task<Diagnostic?> ApplySuppressorsAsync(
        string workspaceId,
        Solution solution,
        DiagnosticLookupTarget target,
        Diagnostic match,
        IUnexpectedExceptionReporter? exceptionReporter,
        CancellationToken ct)
    {
        var documentIds = solution.GetDocumentIdsWithFilePath(target.FilePath);
        // Generated files have no document id, so every project is a candidate for them.
        var projects = (documentIds.IsDefaultOrEmpty
            ? solution.Projects
            : solution.Projects.Where(project => documentIds.Any(id => id.ProjectId == project.Id))).ToList();
        if (projects.All(project => CompilerDiagnosticSuppression
                .FindSuppressors(project, [match], exceptionReporter).IsEmpty))
        {
            return match;
        }

        var suppressed = false;
        foreach (var project in projects)
        {
            var snapshot = await _compilationCache
                .GetCompilationSnapshotAsync(workspaceId, project, ct)
                .ConfigureAwait(false);
            if (snapshot is null)
            {
                continue;
            }

            var reported = snapshot.Compilation.GetDiagnostics(ct)
                .Where(diagnostic => MatchesLocation(diagnostic, target))
                .ToList();
            if (reported.Count == 0)
            {
                continue;
            }

            var remaining = await CompilerDiagnosticSuppression
                .ApplyAsync(snapshot.Compilation, project, reported, exceptionReporter, ct)
                .ConfigureAwait(false);
            if (remaining.Count > 0)
            {
                return remaining[0];
            }

            suppressed = true;
        }

        return suppressed ? null : match;
    }

    private async Task<Diagnostic?> FindInDocumentAsync(
        string workspaceId,
        Solution solution,
        DiagnosticLookupTarget target,
        CancellationToken ct)
    {
        var documentIds = solution.GetDocumentIdsWithFilePath(target.FilePath);
        if (documentIds.IsDefaultOrEmpty)
        {
            return null;
        }

        foreach (var documentId in documentIds)
        {
            ct.ThrowIfCancellationRequested();
            var document = solution.GetDocument(documentId);
            if (document is null)
            {
                continue;
            }

            var match = await FindInResolvedDocumentAsync(
                workspaceId,
                document,
                target,
                ct).ConfigureAwait(false);
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }

    private async Task<Diagnostic?> FindInResolvedDocumentAsync(
        string workspaceId,
        Document document,
        DiagnosticLookupTarget target,
        CancellationToken ct)
    {
        var tree = await document.GetSyntaxTreeAsync(ct).ConfigureAwait(false);
        if (tree is null)
        {
            return null;
        }

        var snapshot = await _compilationCache
            .GetCompilationSnapshotAsync(workspaceId, document.Project, ct)
            .ConfigureAwait(false);
        if (snapshot is null)
        {
            return null;
        }

        // Compiler diagnostics take precedence over analyzer diagnostics at the same
        // location, preserving the service's long-standing selection contract.
        var compilerMatch = FindMatch(
            snapshot.Compilation.GetDiagnostics(ct).Concat(snapshot.GeneratorDiagnostics),
            target);
        return compilerMatch ?? await FindAnalyzerMatchAsync(
            workspaceId,
            document,
            tree,
            target,
            ct).ConfigureAwait(false);
    }

    private async Task<Diagnostic?> FindAnalyzerMatchAsync(
        string workspaceId,
        Document document,
        SyntaxTree tree,
        DiagnosticLookupTarget target,
        CancellationToken ct)
    {
        var compilationWithAnalyzers = await _compilationCache
            .GetCompilationWithAnalyzersAsync(workspaceId, document.Project, ct)
            .ConfigureAwait(false);
        if (compilationWithAnalyzers is null)
        {
            return null;
        }

        var syntaxDiagnostics = await compilationWithAnalyzers
            .GetAnalyzerSyntaxDiagnosticsAsync(tree, ct)
            .ConfigureAwait(false);
        var syntaxMatch = FindMatch(syntaxDiagnostics, target);
        if (syntaxMatch is not null)
        {
            return syntaxMatch;
        }

        var semanticModel = await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
        if (semanticModel is null)
        {
            return null;
        }

        var semanticDiagnostics = await compilationWithAnalyzers
            .GetAnalyzerSemanticDiagnosticsAsync(
                semanticModel,
                filterSpan: null,
                ct)
            .ConfigureAwait(false);
        return FindMatch(semanticDiagnostics, target);
    }

    private async Task<IReadOnlyList<Diagnostic>> CollectSolutionDiagnosticsAsync(
        string workspaceId,
        Solution solution,
        CancellationToken ct)
    {
        var projectTasks = solution.Projects.Select(project =>
            CollectProjectDiagnosticsAsync(workspaceId, project, ct));
        var perProjectResults = await Task.WhenAll(projectTasks).ConfigureAwait(false);
        return perProjectResults.SelectMany(diagnostics => diagnostics).ToList();
    }

    private async Task<IReadOnlyList<Diagnostic>> CollectProjectDiagnosticsAsync(
        string workspaceId,
        Project project,
        CancellationToken ct)
    {
        var snapshot = await _compilationCache
            .GetCompilationSnapshotAsync(workspaceId, project, ct)
            .ConfigureAwait(false);
        if (snapshot is null)
        {
            return [];
        }

        var collected = new List<Diagnostic>();
        collected.AddRange(snapshot.Compilation.GetDiagnostics(ct));
        collected.AddRange(snapshot.GeneratorDiagnostics);

        var compilationWithAnalyzers = await _compilationCache
            .GetCompilationWithAnalyzersAsync(workspaceId, project, ct)
            .ConfigureAwait(false);
        if (compilationWithAnalyzers is null)
        {
            return collected;
        }

        collected.AddRange(await compilationWithAnalyzers
            .GetAnalyzerDiagnosticsAsync(ct)
            .ConfigureAwait(false));
        return collected;
    }

    private static Diagnostic? FindMatch(
        IEnumerable<Diagnostic> diagnostics,
        DiagnosticLookupTarget target) =>
        diagnostics.FirstOrDefault(diagnostic =>
            MatchesLocation(diagnostic, target));

    private static bool MatchesLocation(
        Diagnostic diagnostic,
        DiagnosticLookupTarget target)
    {
        if (!string.Equals(
                diagnostic.Id,
                target.DiagnosticId,
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var lineSpan = diagnostic.Location.GetLineSpan();
        // Generator-driver diagnostics can carry an external-file location rather than a
        // SourceTree. The public list still emits that exact file/line/column tuple.
        if (!lineSpan.IsValid || string.IsNullOrEmpty(lineSpan.Path))
        {
            return false;
        }

        return string.Equals(
                Path.GetFullPath(lineSpan.Path),
                Path.GetFullPath(target.FilePath),
                StringComparison.OrdinalIgnoreCase)
            && lineSpan.StartLinePosition.Line + 1 == target.Line
            && lineSpan.StartLinePosition.Character + 1 == target.Column;
    }
}

internal sealed record DiagnosticLookupResult(
    Diagnostic? Diagnostic,
    IReadOnlyList<Diagnostic>? FullScanDiagnostics);

internal sealed record DiagnosticLookupTarget(
    string DiagnosticId,
    string FilePath,
    int Line,
    int Column);
