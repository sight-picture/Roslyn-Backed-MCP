using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Helpers;
using Microsoft.Extensions.Logging;

namespace RoslynMcp.Roslyn.Services;

/// <summary>
/// Reports NuGet package references and known vulnerabilities for a workspace. Reads
/// evaluated MSBuild items so references inherited from <c>Directory.Build.props</c>
/// match <c>evaluate_msbuild_items</c> and the real restore graph. Vulnerability scans
/// shell out to <c>dotnet list package --vulnerable --format json</c> via the gated
/// command executor and parse results through
/// <see cref="NuGetVulnerabilityJsonParser"/>. Split out of the legacy
/// <c>DependencyAnalysisService</c> as part of the SRP refactor.
/// </summary>
public sealed class NuGetDependencyService : INuGetDependencyService
{
    private readonly IWorkspaceManager _workspace;
    private readonly IGatedCommandExecutor _executor;
    private readonly IMsBuildEvaluationService _msBuildEvaluation;
    private readonly ILogger<NuGetDependencyService> _logger;
    private readonly IUnexpectedExceptionReporter? _exceptionReporter;
    private readonly ValidationServiceOptions _options;

    /// <summary>
    /// nuget-vuln-scan-caching: vulnerability scans shell out to <c>dotnet list package
    /// --vulnerable</c>, which makes a network call and runs ~11 s on Jellyfin. Package
    /// references rarely change between calls in a session, so cache results keyed on
    /// (workspaceVersion, projectFilter, includeTransitive, lockfileHash). The lockfile hash
    /// catches cases where Directory.Packages.props or per-project lock files changed without
    /// the workspace version bumping (e.g. external edits without workspace_reload).
    /// </summary>
    private readonly ConcurrentDictionary<string, VulnCacheEntry> _vulnCache = new(StringComparer.Ordinal);

    // Guards bucket creation against close/reload eviction (see PrepareVulnerabilityScanAsync).
    private readonly object _vulnCacheSync = new();

    private sealed record VulnCacheEntry(int Version, ConcurrentDictionary<VulnCacheKey, NuGetVulnerabilityScanResultDto> ByKey);

    private sealed record VulnCacheKey(string ProjectFilter, bool IncludeTransitive, string LockfileHash);

    private const int MaxVulnCacheEntriesPerWorkspace = 4;

    // VulnerabilityScanPlan.LockfileHash when the package inputs could not be hashed: nothing can
    // show a cached result is current, so the scan neither reads nor writes the cache.
    private const string UncacheableLockfileHash = "";

    /// <summary>Test seam: number of workspaces with a vulnerability-cache bucket. Production code must not read it.</summary>
    internal int CachedWorkspaceCount => _vulnCache.Count;

    public NuGetDependencyService(
        IWorkspaceManager workspace,
        IGatedCommandExecutor executor,
        IMsBuildEvaluationService msBuildEvaluation,
        ILogger<NuGetDependencyService> logger,
        ValidationServiceOptions? options = null,
        IUnexpectedExceptionReporter? exceptionReporter = null)
    {
        _workspace = workspace;
        _executor = executor;
        _msBuildEvaluation = msBuildEvaluation;
        _logger = logger;
        _exceptionReporter = exceptionReporter;
        _options = options ?? new ValidationServiceOptions();
        _workspace.WorkspaceClosed += EvictWorkspace;
        // Item #7: reload typically coincides with a `dotnet restore`, which is exactly when
        // the vulnerability scan needs to run again — drop cached results on reload.
        _workspace.WorkspaceReloaded += EvictWorkspace;
    }

    private void EvictWorkspace(string workspaceId)
    {
        lock (_vulnCacheSync)
        {
            _vulnCache.TryRemove(workspaceId, out _);
        }
    }

    public async Task<NuGetDependencyResultDto> GetNuGetDependenciesAsync(
        string workspaceId, CancellationToken ct, bool summary = false)
    {
        var scan = await GetNuGetDependenciesDetailedAsync(workspaceId, ct, summary).ConfigureAwait(false);
        if (!scan.IsComplete)
        {
            throw new InvalidOperationException(
                $"NuGet dependency scan was incomplete: {scan.FailedProjectCount} project(s) could not be evaluated.");
        }

        return scan.Result;
    }

    public async Task<NuGetDependencyScanResult> GetNuGetDependenciesDetailedAsync(
        string workspaceId, CancellationToken ct, bool summary = false)
    {
        ct.ThrowIfCancellationRequested();
        var solution = _workspace.GetCurrentSolution(workspaceId);
        var projectDtos = new List<NuGetProjectDto>();
        var packageMap = new Dictionary<(string Id, string Version), List<string>>();
        var failedProjectCount = 0;

        foreach (var project in solution.Projects)
        {
            ct.ThrowIfCancellationRequested();
            if (project.FilePath is null) continue;

            var packages = new List<NuGetPackageReferenceDto>();
            var projectPackageKeys = new List<(string Id, string Version)>();

            try
            {
                // BUG-N7: Use evaluated MSBuild items so PackageReference from Directory.Build.props
                // / targets / imports matches `evaluate_msbuild_items` and the real restore graph.
                var (packageReferenceItems, isCpmEnabled, isOverrideEnabled, centralVersions) =
                    await EvaluateProjectPackagePolicyAsync(workspaceId, project, ct).ConfigureAwait(false);

                foreach (var item in packageReferenceItems)
                {
                    var id = item.Include;
                    if (string.IsNullOrWhiteSpace(id))
                        continue;

                    string version;
                    if (isCpmEnabled &&
                        isOverrideEnabled &&
                        item.Metadata.TryGetValue("VersionOverride", out var versionOverride) &&
                        !string.IsNullOrWhiteSpace(versionOverride))
                    {
                        version = versionOverride.Trim();
                    }
                    else if (item.Metadata.TryGetValue("Version", out var explicitVersion) &&
                             !string.IsNullOrWhiteSpace(explicitVersion))
                    {
                        version = explicitVersion.Trim();
                    }
                    else
                    {
                        version = "centrally-managed";
                    }

                    string? resolvedCentral = null;
                    if (string.Equals(version, "centrally-managed", StringComparison.OrdinalIgnoreCase) &&
                        isCpmEnabled &&
                        centralVersions is not null)
                    {
                        centralVersions.TryGetValue(id, out resolvedCentral);
                    }

                    packages.Add(new NuGetPackageReferenceDto(id, version, resolvedCentral));

                    var displayVersion = GetDisplayVersion(version, resolvedCentral);
                    projectPackageKeys.Add((id, displayVersion));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failedProjectCount++;
                var detail = UnexpectedExceptionReporting.Report(
                    _exceptionReporter,
                    ex,
                    UnexpectedExceptionCategory.AnalysisScan).Public;
                _logger.LogWarning(
                    "NuGet dependency scan skipped one project after an unexpected evaluation failure; failedProjectCount={FailedProjectCount} correlationId={CorrelationId}",
                    failedProjectCount,
                    detail.CorrelationId);
                continue;
            }

            foreach (var key in projectPackageKeys)
            {
                if (!packageMap.TryGetValue(key, out var users))
                {
                    users = [];
                    packageMap[key] = users;
                }

                users.Add(project.Name);
            }

            projectDtos.Add(new NuGetProjectDto(project.Name, project.FilePath, packages));
        }

        var packageDtos = packageMap.Select(kvp =>
            new NuGetPackageDto(kvp.Key.Id, kvp.Key.Version, kvp.Value)).ToList();

        if (summary)
        {
            // get-nuget-dependencies-no-summary-mode: collapse to per-package counts +
            // distinct version count. Packages and Projects emit empty lists so callers
            // can safely iterate without null-checks; Summaries carries the data.
            var summaries = packageMap
                .GroupBy(kvp => kvp.Key.Id, StringComparer.OrdinalIgnoreCase)
                .Select(g =>
                {
                    var distinctVersions = g.Select(kvp => kvp.Key.Version)
                        .Where(v => !string.IsNullOrWhiteSpace(v))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    var projectCount = g.SelectMany(kvp => kvp.Value)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Count();
                    var displayVersion = distinctVersions
                        .OrderBy(v => v, StringComparer.OrdinalIgnoreCase)
                        .FirstOrDefault() ?? string.Empty;
                    return new NuGetPackageSummaryDto(
                        PackageId: g.Key,
                        Version: displayVersion,
                        ProjectCount: projectCount,
                        DistinctVersionCount: distinctVersions.Count);
                })
                .OrderBy(s => s.PackageId, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new NuGetDependencyScanResult(
                new NuGetDependencyResultDto(
                    Packages: [],
                    Projects: [],
                    Summaries: summaries),
                IsComplete: failedProjectCount == 0,
                FailedProjectCount: failedProjectCount);
        }

        return new NuGetDependencyScanResult(
            new NuGetDependencyResultDto(packageDtos, projectDtos),
            IsComplete: failedProjectCount == 0,
            FailedProjectCount: failedProjectCount);
    }

    private static readonly string[] CpmPolicyPropertyNames =
    [
        "ManagePackageVersionsCentrally",
        "CentralPackageVersionOverrideEnabled",
    ];

    private async Task<(IReadOnlyList<MsBuildItemInstanceDto> PackageReferences, bool IsCpmEnabled, bool IsOverrideEnabled, Dictionary<string, string>? CentralVersions)>
        EvaluateProjectPackagePolicyAsync(
            string workspaceId,
            Microsoft.CodeAnalysis.Project project,
            CancellationToken ct)
    {
        if (_msBuildEvaluation is MsBuildEvaluationService concreteEval)
        {
            var evaluated = concreteEval.GetEvaluatedProject(workspaceId, project, ct);
            var isCpmEnabled = evaluated.PropertiesByName.TryGetValue("ManagePackageVersionsCentrally", out var cpmValue) &&
                string.Equals(cpmValue, "true", StringComparison.OrdinalIgnoreCase);
            var isOverrideEnabled = !evaluated.PropertiesByName.TryGetValue("CentralPackageVersionOverrideEnabled", out var overrideValue) ||
                !string.Equals(overrideValue, "false", StringComparison.OrdinalIgnoreCase);
            var centralVersions = isCpmEnabled
                ? BuildCentralVersionMap(evaluated.Items["PackageVersion"])
                : null;
            return (evaluated.Items["PackageReference"].ToList(), isCpmEnabled, isOverrideEnabled, centralVersions);
        }

        var packageReferences = (await _msBuildEvaluation.EvaluateItemsAsync(
            workspaceId, project.Name, "PackageReference", ct).ConfigureAwait(false)).Items;
        var needsPolicy = packageReferences.Any(static item =>
            !item.Metadata.TryGetValue("Version", out var v) ||
            string.IsNullOrWhiteSpace(v) ||
            (item.Metadata.TryGetValue("VersionOverride", out var vo) && !string.IsNullOrWhiteSpace(vo)));
        if (!needsPolicy)
        {
            return (packageReferences, IsCpmEnabled: false, IsOverrideEnabled: false, CentralVersions: null);
        }

        var propsDump = await _msBuildEvaluation.GetEvaluatedPropertiesAsync(
            workspaceId, project.Name, propertyNameFilter: null, CpmPolicyPropertyNames, ct).ConfigureAwait(false);
        var fallbackCpm = propsDump.Properties.TryGetValue("ManagePackageVersionsCentrally", out var fallbackCpmValue) &&
            string.Equals(fallbackCpmValue, "true", StringComparison.OrdinalIgnoreCase);
        var fallbackOverride = !propsDump.Properties.TryGetValue("CentralPackageVersionOverrideEnabled", out var fallbackOverrideValue) ||
            !string.Equals(fallbackOverrideValue, "false", StringComparison.OrdinalIgnoreCase);
        if (!fallbackCpm)
        {
            return (packageReferences, IsCpmEnabled: false, IsOverrideEnabled: fallbackOverride, CentralVersions: null);
        }

        var packageVersions = (await _msBuildEvaluation.EvaluateItemsAsync(
            workspaceId, project.Name, "PackageVersion", ct).ConfigureAwait(false)).Items;
        return (packageReferences, IsCpmEnabled: true, fallbackOverride, BuildCentralVersionMap(packageVersions));
    }

    private static Dictionary<string, string> BuildCentralVersionMap(IEnumerable<MsBuildItemInstanceDto> packageVersionItems)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pv in packageVersionItems)
        {
            if (string.IsNullOrWhiteSpace(pv.Include))
            {
                continue;
            }

            if (pv.Metadata.TryGetValue("Version", out var pvVersion) && !string.IsNullOrWhiteSpace(pvVersion))
            {
                map[pv.Include.Trim()] = pvVersion.Trim();
            }
        }

        return map;
    }

    private static string GetDisplayVersion(string version, string? resolvedCentralVersion)
    {
        return string.Equals(version, "centrally-managed", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(resolvedCentralVersion)
            ? resolvedCentralVersion
            : version;
    }

    public async Task<NuGetVulnerabilityScanResultDto> ScanNuGetVulnerabilitiesAsync(
        string workspaceId,
        string? projectFilter,
        bool includeTransitive,
        CancellationToken ct)
    {
        var plan = await PrepareVulnerabilityScanAsync(workspaceId, projectFilter, includeTransitive, ct).ConfigureAwait(false);
        return plan.Cached ?? await RunVulnerabilityScanAsync(plan, ct).ConfigureAwait(false);
    }

    public async Task<VulnerabilityScanPlan> PrepareVulnerabilityScanAsync(
        string workspaceId,
        string? projectFilter,
        bool includeTransitive,
        CancellationToken ct)
    {
        var status = await _workspace.GetStatusAsync(workspaceId, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(status.LoadedPath))
        {
            throw new InvalidOperationException($"Workspace '{workspaceId}' is not loaded.");
        }

        var targetPath = string.IsNullOrWhiteSpace(projectFilter)
            ? status.LoadedPath
            : _executor.ResolveProject(workspaceId, projectFilter).FilePath;

        // nuget-vuln-scan-caching: build the cache key from workspaceVersion + lockfile hash
        // so external edits to Directory.Packages.props or packages.lock.json invalidate
        // cleanly even if the workspace version didn't tick.
        var version = _workspace.GetCurrentVersion(workspaceId);
        var lockfileHash = ComputeLockfileHash(status.LoadedPath, status.Projects.Select(project => project.FilePath))
            ?? UncacheableLockfileHash;
        var projectFilterKey = projectFilter ?? "<all>";
        var cacheKey = new VulnCacheKey(projectFilterKey, includeTransitive, lockfileHash);

        // Publish the bucket only while the workspace is still open. The manager removes the session
        // before it raises WorkspaceClosed and the eviction handler takes the same lock, so a close that
        // lands after the version read above can never be followed by a bucket for the closed session.
        // A workspace that is already gone gets a transient bucket that is never cached.
        VulnCacheEntry entry;
        lock (_vulnCacheSync)
        {
            entry = _workspace.ContainsWorkspace(workspaceId)
                ? _vulnCache.AddOrUpdate(
                    workspaceId,
                    _ => new VulnCacheEntry(version, new ConcurrentDictionary<VulnCacheKey, NuGetVulnerabilityScanResultDto>()),
                    (_, existing) => existing.Version == version
                        ? existing
                        : new VulnCacheEntry(version, new ConcurrentDictionary<VulnCacheKey, NuGetVulnerabilityScanResultDto>()))
                : new VulnCacheEntry(version, new ConcurrentDictionary<VulnCacheKey, NuGetVulnerabilityScanResultDto>());
        }

        NuGetVulnerabilityScanResultDto? cached = null;
        if (lockfileHash != UncacheableLockfileHash)
        {
            entry.ByKey.TryGetValue(cacheKey, out cached);
        }

        var args = new List<string> { "list", targetPath, "package", "--vulnerable", "--format", "json" };
        if (includeTransitive)
        {
            args.Add("--include-transitive");
        }

        return new VulnerabilityScanPlan(
            workspaceId, targetPath, args, includeTransitive, projectFilterKey, lockfileHash, version, cached);
    }

    public async Task<NuGetVulnerabilityScanResultDto> RunVulnerabilityScanAsync(
        VulnerabilityScanPlan plan,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var execution = await _executor.ExecuteAsync(
            plan.WorkspaceId,
            plan.TargetPath,
            plan.Arguments,
            _options.VulnerabilityScanTimeout,
            ct).ConfigureAwait(false);

        sw.Stop();

        if (!execution.Succeeded)
        {
            var err = string.IsNullOrWhiteSpace(execution.StdErr) ? execution.StdOut : execution.StdErr;
            throw new InvalidOperationException(
                $"dotnet list package --vulnerable failed (exit {execution.ExitCode}). {err.Trim()}");
        }

        var vulnerabilities = NuGetVulnerabilityJsonParser.Parse(execution.StdOut, out var scannedProjects);
        var critical = vulnerabilities.Count(v => string.Equals(v.Severity, "Critical", StringComparison.OrdinalIgnoreCase));
        var high = vulnerabilities.Count(v => string.Equals(v.Severity, "High", StringComparison.OrdinalIgnoreCase));
        var medium = vulnerabilities.Count(v => string.Equals(v.Severity, "Medium", StringComparison.OrdinalIgnoreCase));
        var low = vulnerabilities.Count(v => string.Equals(v.Severity, "Low", StringComparison.OrdinalIgnoreCase));

        var result = new NuGetVulnerabilityScanResultDto(
            vulnerabilities,
            scannedProjects,
            vulnerabilities.Count,
            critical,
            high,
            medium,
            low,
            plan.IncludeTransitive,
            sw.ElapsedMilliseconds);

        StoreIfWorkspaceUnchanged(plan, result);
        return result;
    }

    /// <summary>
    /// nuget-vuln-scan-caching: store under the per-workspace entry only while the workspace
    /// version still equals the plan's, so an edit (or close/reload) during the ungated command
    /// cannot cache a result for stale package references. Cap at 4 entries so memory stays
    /// bounded for chatty (projectFilter, includeTransitive) combos.
    /// </summary>
    private void StoreIfWorkspaceUnchanged(VulnerabilityScanPlan plan, NuGetVulnerabilityScanResultDto result)
    {
        if (plan.LockfileHash == UncacheableLockfileHash) return;

        try
        {
            if (_workspace.GetCurrentVersion(plan.WorkspaceId) != plan.WorkspaceVersion)
            {
                return;
            }
        }
        catch (WorkspaceNotFoundException)
        {
            return;
        }

        if (!_vulnCache.TryGetValue(plan.WorkspaceId, out var entry) || entry.Version != plan.WorkspaceVersion)
        {
            return;
        }

        if (entry.ByKey.Count >= MaxVulnCacheEntriesPerWorkspace)
        {
            var someKey = entry.ByKey.Keys.FirstOrDefault();
            if (someKey is not null) entry.ByKey.TryRemove(someKey, out _);
        }

        entry.ByKey[new VulnCacheKey(plan.ProjectFilterKey, plan.IncludeTransitive, plan.LockfileHash)] = result;
    }

    /// <summary>
    /// Hashes the lockfile-equivalent inputs of the loaded file and every loaded project so cache
    /// entries invalidate when package references change without a workspace version bump: every
    /// <c>Directory.Packages.props</c> on each directory's ancestor chain (MSBuild takes the nearest
    /// one, which may import those above it), each project's NuGet lock file, and every
    /// <c>packages.lock.json</c> under the loaded directory (F# and failed-load projects are not in
    /// <paramref name="projectPaths"/> but <c>dotnet list</c> still scans them). Deliberately not
    /// narrowed by a project filter: a filtered project's transitive graph depends on the projects it
    /// references, so over-invalidating costs one rescan while under-invalidating serves stale results.
    /// Absent inputs are a normal, cacheable set. Returns <see langword="null"/> only when the inputs
    /// that are there cannot be enumerated or read.
    /// </summary>
    private static string? ComputeLockfileHash(string solutionOrProjectPath, IEnumerable<string> projectPaths)
    {
        try
        {
            var rootDir = Path.GetDirectoryName(solutionOrProjectPath);
            if (string.IsNullOrEmpty(rootDir)) return "<unknown>";

            var directories = new HashSet<string>(StringComparer.Ordinal) { rootDir };
            string[] lockFiles;
            try
            {
                lockFiles = Directory.GetFiles(rootDir, "packages.lock.json", SearchOption.AllDirectories);
            }
            catch (DirectoryNotFoundException)
            {
                lockFiles = []; // No directory, so no lock files under it.
            }

            var candidates = new SortedSet<string>(lockFiles, StringComparer.Ordinal);
            foreach (var projectPath in projectPaths)
            {
                var projectDir = Path.GetDirectoryName(projectPath);
                if (string.IsNullOrEmpty(projectDir)) continue;

                directories.Add(projectDir);
                // NuGet's lock file name when several projects share one directory.
                var projectName = Path.GetFileNameWithoutExtension(projectPath).Replace(' ', '_');
                candidates.Add(Path.Combine(projectDir, $"packages.{projectName}.lock.json"));
            }

            foreach (var directory in directories)
            {
                candidates.Add(Path.Combine(directory, "packages.lock.json"));
                for (var current = directory; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
                {
                    candidates.Add(Path.Combine(current, "Directory.Packages.props"));
                }
            }

            var inputs = new List<string>();
            foreach (var file in candidates.Where(File.Exists))
            {
                inputs.Add(file);
                inputs.Add(File.ReadAllText(file));
            }

            if (inputs.Count == 0) return "<no-lockfiles>";

            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\u0000", inputs)));
            return Convert.ToHexString(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
