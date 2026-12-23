using System.Collections.Concurrent;
using Microsoft.Build.Evaluation;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Contracts;
using RoslynMcp.Roslyn.Helpers;
using RoslynProject = Microsoft.CodeAnalysis.Project;

namespace RoslynMcp.Roslyn.Services;

public sealed class MsBuildEvaluationService : IMsBuildEvaluationService
{
    private readonly IWorkspaceManager _workspace;
    private readonly ILogger<MsBuildEvaluationService>? _logger;

    /// <summary>
    /// msbuild-evaluation-uncached-perf / msbuild-evaluation-project-context-cache: caches each
    /// project's evaluated properties and items, keyed by workspace id → (workspace version, project
    /// file path, canonical evaluation context key). Without this, every
    /// <c>EvaluatePropertyAsync</c>/<c>EvaluateItemsAsync</c>/<c>GetEvaluatedPropertiesAsync</c> call
    /// re-parsed the full MSBuild import graph (SDK targets, Directory.Build.props, …) from disk even when
    /// the project was unchanged — and <c>get_nuget_dependencies</c> + <c>get_security_status</c> each loop
    /// over every project and duplicated that work. An entry is an immutable snapshot that owns no
    /// <see cref="ProjectCollection"/>, so dropping it needs no disposal. Invalidated wholesale on
    /// <see cref="IWorkspaceManager.WorkspaceReloaded"/>/<see cref="IWorkspaceManager.WorkspaceClosed"/>.
    /// </summary>
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<EvaluationCacheKey, Lazy<EvaluatedProject>>> _cache
        = new(StringComparer.Ordinal);

    private readonly record struct EvaluationCacheKey(int Version, string FilePath, string ContextKey);

    /// <summary>Number of workspaces with a live evaluation bucket. Test observation seam.</summary>
    internal int CachedWorkspaceCount => _cache.Count;

    public MsBuildEvaluationService(IWorkspaceManager workspace, ILogger<MsBuildEvaluationService>? logger = null)
    {
        _workspace = workspace;
        _logger = logger;
        // Drop the cached evaluations for a workspace as soon as it reloads (version bump,
        // typically after an on-disk change / restore) or closes, so a subsequent evaluation re-parses
        // the fresh project XML.
        _workspace.WorkspaceReloaded += InvalidateWorkspace;
        _workspace.WorkspaceClosed += InvalidateWorkspace;
    }

    public Task<MsBuildPropertyEvaluationDto> EvaluatePropertyAsync(
        string workspaceId, string projectName, string propertyName, CancellationToken ct)
    {
        MsBuildInitializer.EnsureInitialized();
        var roslynProj = ResolveRoslynProject(workspaceId, projectName);
        // Keep the cancellation observation OUTSIDE GetOrLoadProject so a cancel on one caller cannot
        // fault/poison the shared Lazy<EvaluatedProject> that other concurrent callers await.
        ct.ThrowIfCancellationRequested();
        var evaluated = GetOrLoadProject(workspaceId, roslynProj);
        var value = evaluated.PropertiesByName.GetValueOrDefault(propertyName);
        return Task.FromResult(new MsBuildPropertyEvaluationDto(
            roslynProj.Name,
            roslynProj.FilePath!,
            propertyName,
            string.IsNullOrEmpty(value) ? null : value));
    }

    public Task<MsBuildItemEvaluationDto> EvaluateItemsAsync(
        string workspaceId, string projectName, string itemType, CancellationToken ct)
    {
        MsBuildInitializer.EnsureInitialized();
        var roslynProj = ResolveRoslynProject(workspaceId, projectName);
        ct.ThrowIfCancellationRequested();
        var items = GetOrLoadProject(workspaceId, roslynProj).Items[itemType].ToList();

        return Task.FromResult(new MsBuildItemEvaluationDto(
            roslynProj.Name,
            roslynProj.FilePath!,
            itemType,
            items));
    }

    Task<MsBuildItemEvaluationDto> IMsBuildEvaluationService.EvaluateItemsAsync(
        string workspaceId, string projectName, string projectFilePath, string itemType, CancellationToken ct)
    {
        // Name and path are matched with the same resolvers that build ProjectStatusDto.
        var projects = _workspace.GetCurrentSolution(workspaceId).Projects.ToList();
        var project = projects.FirstOrDefault(p =>
                string.Equals(ProjectMetadataParser.ResolveProjectName(p), projectName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(ProjectMetadataParser.ResolveProjectPath(p), projectFilePath, StringComparison.Ordinal))
            ?? throw WorkspaceProjectResolver.NotFound(projects.Select(p => p.Name).ToList());
        var items = GetEvaluatedProject(workspaceId, project, ct).Items[itemType].ToList();

        return Task.FromResult(new MsBuildItemEvaluationDto(project.Name, project.FilePath!, itemType, items));
    }

    public Task<MsBuildPropertiesDumpDto> GetEvaluatedPropertiesAsync(
        string workspaceId,
        string projectName,
        string? propertyNameFilter,
        IReadOnlyCollection<string>? includedNames,
        CancellationToken ct)
    {
        MsBuildInitializer.EnsureInitialized();
        var roslynProj = ResolveRoslynProject(workspaceId, projectName);
        ct.ThrowIfCancellationRequested();
        var evaluated = GetOrLoadProject(workspaceId, roslynProj);

        // Filter before building the response so we never serialize 60KB+ of internal MSBuild
        // properties when the caller only needs a handful. The explicit allowlist takes
        // precedence; falling back to a substring filter mirrors get_diagnostics behavior.
        HashSet<string>? allowlist = null;
        if (includedNames is not null && includedNames.Count > 0)
        {
            allowlist = new HashSet<string>(includedNames, StringComparer.OrdinalIgnoreCase);
        }

        var hasSubstringFilter = !string.IsNullOrWhiteSpace(propertyNameFilter);
        var totalCount = 0;
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in evaluated.Properties)
        {
            ct.ThrowIfCancellationRequested();
            totalCount++;

            if (allowlist is not null)
            {
                if (!allowlist.Contains(name)) continue;
            }
            else if (hasSubstringFilter &&
                     !name.Contains(propertyNameFilter!, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            dict[name] = value;
        }

        var appliedFilter = allowlist is not null
            ? $"includedNames=[{string.Join(",", allowlist.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))}]"
            : hasSubstringFilter
                ? $"propertyNameFilter='{propertyNameFilter}'"
                : null;

        return Task.FromResult(new MsBuildPropertiesDumpDto(
            roslynProj.Name,
            roslynProj.FilePath!,
            dict,
            TotalCount: totalCount,
            ReturnedCount: dict.Count,
            AppliedFilter: appliedFilter));
    }

    internal EvaluatedProject GetEvaluatedProject(string workspaceId, RoslynProject project, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(project.FilePath))
        {
            throw InvalidOperationErrors.Internal(
                $"Project '{project.Name}' has no file path. " +
                "The workspace solution may contain a virtual/shim project that cannot be evaluated by MSBuild.");
        }

        MsBuildInitializer.EnsureInitialized();
        ct.ThrowIfCancellationRequested();
        return GetOrLoadProject(workspaceId, project);
    }

    /// <summary>
    /// Returns the evaluated snapshot for the given project, reusing the cached one while the workspace
    /// version, project file path, and evaluation context (workspace globals + inner-build TFM) are
    /// unchanged. The <see cref="Lazy{T}"/> with <see cref="LazyThreadSafetyMode.ExecutionAndPublication"/>
    /// evaluates once per key even under concurrent callers, and failed evaluations are evicted so a
    /// repaired project file can be re-evaluated at the same workspace version.
    /// </summary>
    private EvaluatedProject GetOrLoadProject(string workspaceId, RoslynProject roslynProj)
    {
        var version = _workspace.GetCurrentVersion(workspaceId);
        var context = _workspace.GetProjectEvaluationContext(workspaceId, roslynProj.Id)
            ?? MsBuildProjectContext.FromWorkspaceAndProject(
                MsBuildMetadataHelper.GetWorkspaceGlobalProperties(roslynProj.Solution.Workspace),
                roslynProj);
        var contextKey = BuildContextKey(context.EffectiveGlobalProperties);
        var key = new EvaluationCacheKey(version, roslynProj.FilePath!, contextKey);

        var bucket = _cache.GetOrAdd(
            workspaceId,
            static _ => new ConcurrentDictionary<EvaluationCacheKey, Lazy<EvaluatedProject>>());

        // A close can land after the version read. The manager stops containing the id before it raises
        // WorkspaceClosed, so checking after the publish leaves no interleaving that keeps the bucket.
        if (!_workspace.ContainsWorkspace(workspaceId))
        {
            _cache.TryRemove(new KeyValuePair<string, ConcurrentDictionary<EvaluationCacheKey, Lazy<EvaluatedProject>>>(
                workspaceId, bucket));
        }

        var entry = bucket.GetOrAdd(
            key,
            _ => new Lazy<EvaluatedProject>(
                () => Evaluate(key.FilePath, context.EffectiveGlobalProperties),
                LazyThreadSafetyMode.ExecutionAndPublication));

        try
        {
            return entry.Value;
        }
        catch
        {
            // Do not retain a failed evaluation in the cache; compare-and-remove by exact Lazy
            // instance so we never evict a newer entry published by a concurrent caller.
            bucket.TryRemove(new KeyValuePair<EvaluationCacheKey, Lazy<EvaluatedProject>>(key, entry));
            throw;
        }
    }

    internal static string BuildContextKey(IReadOnlyDictionary<string, string> effectiveGlobalProperties)
    {
        if (effectiveGlobalProperties.Count == 0)
        {
            return string.Empty;
        }

        var parts = effectiveGlobalProperties
            .Select(static pair => (NormalizedKey: pair.Key.ToUpperInvariant(), Value: pair.Value ?? string.Empty))
            .OrderBy(static pair => pair.NormalizedKey, StringComparer.Ordinal)
            .Select(static pair => $"{pair.NormalizedKey.Length}:{pair.NormalizedKey}={pair.Value.Length}:{pair.Value}");
        return string.Join(";", parts);
    }

    private static EvaluatedProject Evaluate(string filePath, IReadOnlyDictionary<string, string> globalProperties)
    {
        using var collection = globalProperties.Count > 0
            ? new ProjectCollection(new Dictionary<string, string>(globalProperties, StringComparer.OrdinalIgnoreCase))
            : new ProjectCollection();
        try
        {
            var project = collection.LoadProject(filePath);
            var properties = project.Properties
                .Select(p => new KeyValuePair<string, string>(p.Name, p.EvaluatedValue))
                .ToArray();
            return new EvaluatedProject(
                properties,
                properties.ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase),
                project.Items.ToLookup(
                    item => item.ItemType,
                    item => new MsBuildItemInstanceDto(
                        item.EvaluatedInclude,
                        item.Metadata.ToDictionary(m => m.Name, m => m.EvaluatedValue, StringComparer.OrdinalIgnoreCase)),
                    StringComparer.OrdinalIgnoreCase));
        }
        finally
        {
            collection.UnloadAllProjects();
        }
    }

    private void InvalidateWorkspace(string workspaceId) => _cache.TryRemove(workspaceId, out _);

    /// <summary>Evaluated state of one project: properties in evaluation order and by name, items by type.</summary>
    internal sealed record EvaluatedProject(
        IReadOnlyList<KeyValuePair<string, string>> Properties,
        IReadOnlyDictionary<string, string> PropertiesByName,
        ILookup<string, MsBuildItemInstanceDto> Items);

    private RoslynProject ResolveRoslynProject(string workspaceId, string projectName)
    {
        if (string.IsNullOrWhiteSpace(projectName))
        {
            // msbuild-tools-bad-argument-message: a missing/whitespace project name is the most
            // common MCP client mistake (firewall audit, 2026-04-08). Surface the required
            // parameter name and an invocation example instead of a generic invocation error.
            throw new PublicArgumentException(
                "The 'projectName' parameter is required. Pass the project name or absolute .csproj path, " +
                "e.g. { \"workspaceId\": \"<id>\", \"projectName\": \"MyApp.Core\", \"propertyName\": \"TargetFramework\" }. " +
                "Use workspace_status with verbose=true to list loaded projects.",
                nameof(projectName));
        }

        var solution = _workspace.GetCurrentSolution(workspaceId);
        var proj = ProjectFilterHelper.FilterProjects(solution, projectName).FirstOrDefault();
        if (proj is null)
        {
            // Surface the list of loaded project names so the caller can immediately retry with
            // the correct identifier instead of opening workspace_status.
            var loadedProjects = solution.Projects.Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToList();
            var loadedList = loadedProjects.Count > 0
                ? string.Join(", ", loadedProjects)
                : "(none — the workspace has no projects loaded)";

            _logger?.LogWarning(
                "MSBuild evaluation could not resolve project '{ProjectName}' in workspace '{WorkspaceId}'; {LoadedCount} project(s) loaded: {LoadedProjects}.",
                projectName, workspaceId, loadedProjects.Count, loadedList);

            throw WorkspaceProjectResolver.NotFound(loadedProjects);
        }

        if (string.IsNullOrEmpty(proj.FilePath))
        {
            throw new InvalidOperationException(
                $"Project '{projectName}' has no file path. " +
                "The workspace solution may contain a virtual/shim project that cannot be evaluated by MSBuild.");
        }

        return proj;
    }
}
