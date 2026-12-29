using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using RoslynMcp.Core.Services;

namespace RoslynMcp.Roslyn.Services;

/// <summary>
/// Applies a project's registered <see cref="DiagnosticSuppressor"/>s to compiler diagnostics.
/// <see cref="Compilation.GetDiagnostics(CancellationToken)"/> and emit never run them, while a
/// real build does.
/// </summary>
internal static class CompilerDiagnosticSuppression
{
    /// <summary>
    /// Returns <paramref name="diagnostics"/> without the entries a suppressor suppresses. Only the
    /// input list is filtered, so suppressor failures add no diagnostics and hide none.
    /// </summary>
    public static async Task<IReadOnlyList<Diagnostic>> ApplyAsync(
        Compilation compilation,
        Project project,
        IEnumerable<Diagnostic> diagnostics,
        IUnexpectedExceptionReporter? exceptionReporter,
        CancellationToken ct)
    {
        var input = diagnostics.ToList();
        var suppressors = FindSuppressors(project, input, exceptionReporter);
        if (suppressors.IsEmpty)
        {
            return input;
        }

        var analyzed = await compilation
            .WithAnalyzers(
                suppressors,
                new CompilationWithAnalyzersOptions(
                    options: project.AnalyzerOptions,
                    onAnalyzerException: null,
                    concurrentAnalysis: true,
                    logAnalyzerExecutionTime: false,
                    reportSuppressedDiagnostics: true))
            .GetAllDiagnosticsAsync(ct)
            .ConfigureAwait(false);
        var suppressed = analyzed.Where(diagnostic => diagnostic.IsSuppressed).Select(Identity).ToHashSet();
        input.RemoveAll(diagnostic => suppressed.Contains(Identity(diagnostic)));
        return input;
    }

    /// <summary>
    /// The suppressors registered on <paramref name="project"/> that may suppress one of
    /// <paramref name="diagnostics"/>. Errors by default are never suppressible.
    /// </summary>
    public static ImmutableArray<DiagnosticAnalyzer> FindSuppressors(
        Project project,
        IReadOnlyList<Diagnostic> diagnostics,
        IUnexpectedExceptionReporter? exceptionReporter)
    {
        var candidateIds = diagnostics
            .Where(diagnostic => diagnostic.DefaultSeverity != DiagnosticSeverity.Error)
            .Select(diagnostic => diagnostic.Id)
            .ToHashSet(StringComparer.Ordinal);
        if (candidateIds.Count == 0)
        {
            return [];
        }

        var found = ImmutableArray.CreateBuilder<DiagnosticAnalyzer>();
        foreach (var reference in project.AnalyzerReferences)
        {
            DiagnosticSeverityPolicy.TryReadProbeValues(
                exceptionReporter,
                () => reference.GetAnalyzers(project.Language),
                out var analyzers);
            foreach (var suppressor in analyzers.OfType<DiagnosticSuppressor>())
            {
                DiagnosticSeverityPolicy.TryReadProbeValues(
                    exceptionReporter,
                    () => suppressor.SupportedSuppressions,
                    out var suppressions);
                if (suppressions.Any(suppression => candidateIds.Contains(suppression.SuppressedDiagnosticId)))
                {
                    found.Add(suppressor);
                }
            }
        }

        return found.ToImmutable();
    }

    private static (string Id, SyntaxTree? Tree, TextSpan Span, string Message) Identity(Diagnostic diagnostic) =>
        (diagnostic.Id, diagnostic.Location.SourceTree, diagnostic.Location.SourceSpan,
            diagnostic.GetMessage(CultureInfo.InvariantCulture));
}
