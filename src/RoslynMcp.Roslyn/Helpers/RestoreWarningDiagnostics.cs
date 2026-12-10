using System.Text.Json;
using RoslynMcp.Core.Services;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// Decides whether a workspace failure is a NuGet restore warning the build replayed.
/// <c>MSBuildWorkspace</c> reports every build event as a failure and keeps only localized text,
/// so the warning is recognized from the project's own records: its <c>project.assets.json</c>
/// logs exactly that message as a warning, and no MSBuild property promotes its code to an error.
/// Anything that cannot be read keeps the failure's severity. One instance serves one load and
/// keeps one MSBuild project collection per property set, so each project is evaluated once.
/// </summary>
internal sealed class RestoreWarningDiagnostics(
    IEnumerable<string?> projectPaths,
    IReadOnlyDictionary<string, string> globalProperties) : IDisposable
{
    private readonly Dictionary<string, MsBuildMetadataHelper.SharedEvaluation> _evaluations =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly string[] _projectPaths =
        [.. projectPaths.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)];

    private readonly Dictionary<string, string[]> _warningsByProject = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="message"/> names one of the projects and ends with one of its restore warnings.</summary>
    internal bool IsRestoreWarning(string message, CancellationToken ct = default)
    {
        var text = message.ReplaceLineEndings("\n").TrimEnd();
        foreach (var projectPath in _projectPaths)
        {
            if (!text.Contains(projectPath, StringComparison.OrdinalIgnoreCase)) continue;

            if (!_warningsByProject.TryGetValue(projectPath, out var warnings))
            {
                ct.ThrowIfCancellationRequested();
                _warningsByProject[projectPath] = warnings = ReadWarnings(projectPath);
            }

            if (warnings.Any(warning => text.EndsWith(warning, StringComparison.Ordinal)))
                return true;
        }

        return false;
    }

    public void Dispose()
    {
        foreach (var evaluation in _evaluations.Values)
            evaluation.Dispose();
        _evaluations.Clear();
    }

    private MsBuildMetadataHelper.SharedEvaluation EvaluationFor(
        string framework, IReadOnlyDictionary<string, string> properties)
    {
        if (!_evaluations.TryGetValue(framework, out var evaluation))
            _evaluations[framework] = evaluation = new MsBuildMetadataHelper.SharedEvaluation(properties);
        return evaluation;
    }

    private string[] ReadWarnings(string projectPath)
    {
        try
        {
            var assetsPath = ProjectMetadataParser.GetExistingAssetsPath(
                projectPath, globalProperties, EvaluationFor(string.Empty, globalProperties));
            if (assetsPath is null) return [];

            using var stream = File.OpenRead(assetsPath);
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("logs", out var logs) ||
                logs.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var warnings = new List<(string Code, string Message)>();
            var errors = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in logs.EnumerateArray())
            {
                if (GetString(entry, "message")?.ReplaceLineEndings("\n").TrimEnd() is not { Length: > 0 } logged)
                    continue;

                if (string.Equals(GetString(entry, "level"), "Error", StringComparison.OrdinalIgnoreCase))
                    errors.Add(logged);
                else if (string.Equals(GetString(entry, "level"), "Warning", StringComparison.OrdinalIgnoreCase) &&
                         GetString(entry, "code") is { Length: > 0 } code)
                    warnings.Add((code, logged));
            }

            if (warnings.Count == 0) return [];

            var promoted = ReadPromotions(projectPath);
            return
            [
                .. warnings
                    .Where(warning => !errors.Contains(warning.Message) && !promoted(warning.Code))
                    .Select(warning => warning.Message),
            ];
        }
        catch (Exception ex) when (ex is JsonException || MsBuildMetadataHelper.IsExpectedEvaluationFailure(ex))
        {
            return [];
        }
    }

    /// <summary>
    /// <c>MSBuildTreatWarningsAsErrors</c> and <c>MSBuildWarningsAsErrors</c> turn a replayed warning
    /// into a real build error while the assets file still records a warning. A multi-targeted project
    /// can set them per framework.
    /// </summary>
    private Func<string, bool> ReadPromotions(string projectPath)
    {
        string[] names =
            ["MSBuildTreatWarningsAsErrors", "MSBuildWarningsAsErrors", "MSBuildWarningsNotAsErrors", "TargetFrameworks"];
        var evaluations = new List<string[]>
        {
            MsBuildMetadataHelper.EvaluateProperties(
                projectPath, globalProperties, EvaluationFor(string.Empty, globalProperties), names),
        };
        foreach (var framework in Split(evaluations[0][3]))
        {
            var properties = new Dictionary<string, string>(globalProperties, StringComparer.OrdinalIgnoreCase)
            {
                ["TargetFramework"] = framework,
            };
            evaluations.Add(MsBuildMetadataHelper.EvaluateProperties(
                projectPath, properties, EvaluationFor(framework, properties), names));
        }

        return code => evaluations.Any(values =>
            Split(values[1]).Contains(code, StringComparer.OrdinalIgnoreCase) ||
            (string.Equals(values[0].Trim(), "true", StringComparison.OrdinalIgnoreCase) &&
             !Split(values[2]).Contains(code, StringComparer.OrdinalIgnoreCase)));
    }

    private static string[] Split(string list) =>
        list.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string? GetString(JsonElement entry, string name) =>
        entry.ValueKind == JsonValueKind.Object &&
        entry.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
