using Microsoft.CodeAnalysis;
using RoslynMcp.Core.Services;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>A compiler diagnostic present in a pending solution that the baseline did not have.</summary>
internal readonly record struct IntroducedCompilerDiagnostic(ProjectId ProjectId, string ProjectName, Diagnostic Diagnostic);

/// <summary>
/// Compile-delta core shared by every preview that must not break the build: compiles each changed project and every
/// project that transitively depends on one, then diffs the diagnostic sets with
/// <see cref="InterfaceNullableProjection.AddedDiagnostics"/> (multiplicity-aware, position-independent).
/// Callers own the refusal message; the location-key function is a parameter because the callers' fallbacks for
/// locations without a document id differ.
/// </summary>
internal static class PreviewCompilationDelta
{
    /// <summary>
    /// Location key for previews whose diagnostics sit in solution documents: the document id, or the location kind
    /// for a diagnostic outside any document of <paramref name="solution"/>. Positions are excluded on purpose.
    /// </summary>
    public static string DocumentKey(Solution solution, Location location) =>
        location.SourceTree is { } tree && solution.GetDocumentId(tree) is { } id
            ? id.ToString()
            : location.Kind.ToString();

    /// <param name="locationKey">Stable identity of a diagnostic location within the given solution (baseline or pending).</param>
    public static Task<IReadOnlyList<IntroducedCompilerDiagnostic>> IntroducedErrorsAsync(
        Solution baseline,
        Solution pending,
        IReadOnlyCollection<ProjectId> changedProjects,
        Func<Solution, Location, string> locationKey,
        CancellationToken ct) =>
        IntroducedDiagnosticsAsync(baseline, pending, changedProjects, locationKey, InterfaceNullableProjection.IsError, ct);

    /// <summary>The same delta over every diagnostic passing <paramref name="include"/>, for callers that also gate warnings.</summary>
    public static async Task<IReadOnlyList<IntroducedCompilerDiagnostic>> IntroducedDiagnosticsAsync(
        Solution baseline,
        Solution pending,
        IReadOnlyCollection<ProjectId> changedProjects,
        Func<Solution, Location, string> locationKey,
        Func<Diagnostic, bool> include,
        CancellationToken ct)
    {
        var affected = changedProjects.ToHashSet();
        var graph = pending.GetProjectDependencyGraph();
        foreach (var id in changedProjects)
            affected.UnionWith(graph.GetProjectsThatTransitivelyDependOnThisProject(id));

        var introduced = new List<IntroducedCompilerDiagnostic>();
        foreach (var id in affected)
        {
            var after = pending.GetProject(id);
            if (after is null) continue;
            var before = baseline.GetProject(id);
            Diagnostic[] beforeDiagnostics = before is null ? [] : (await before.GetCompilationAsync(ct).ConfigureAwait(false)
                ?? throw InvalidOperationErrors.Internal($"Baseline compilation for '{before.Name}' is unavailable."))
                .GetDiagnostics(ct).ToArray();
            var afterDiagnostics = (await after.GetCompilationAsync(ct).ConfigureAwait(false)
                ?? throw InvalidOperationErrors.Internal($"Pending compilation for '{after.Name}' is unavailable."))
                .GetDiagnostics(ct);
            introduced.AddRange(InterfaceNullableProjection.AddedDiagnostics(
                    beforeDiagnostics, afterDiagnostics, (location, inPending) => locationKey(inPending ? pending : baseline, location), include)
                .Select(diagnostic => new IntroducedCompilerDiagnostic(id, after.Name, diagnostic)));
        }

        return introduced;
    }
}
