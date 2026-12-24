using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Roslyn.Services;

/// <summary>
/// Detects whether a loaded workspace is stale with respect to <c>dotnet restore</c> — both the
/// in-flight-restore race (concurrent out-of-process restore mutating <c>obj/</c> artefacts while
/// MSBuild opens the solution) and the after-the-fact drift check (installed package versions in
/// <c>project.assets.json</c> no longer matching the csproj's requested versions). Extracted from
/// <see cref="WorkspaceManager.LoadIntoSessionAsync"/> — workspace-manager-decompose-restore-and-
/// analyzer-subsystems — as a zero-external-caller, purely code-moved collaborator.
/// </summary>
/// <remarks>
/// Not sealed so a future failure-path test double can derive and override the virtual surface,
/// mirroring <see cref="WorkspaceSessionLoader"/>'s pattern. <c>ILogger</c> is a per-call
/// parameter (not constructor-injected) since <see cref="WorkspaceManager"/> already owns the
/// logger instance for the session and this detector has no independent lifetime.
/// </remarks>
internal class RestoreStalenessDetector
{
    /// <summary>
    /// Interval between mtime samples inside the restore-race stability probe. Chosen so the
    /// stable window is roughly 250 ms (two samples separated by this interval) — long enough
    /// that a `dotnet restore` in its final write phase cannot squeeze an asset rewrite inside
    /// it, short enough that a no-op pre-check returns within ~1.5 × <c>StableWindowMs</c>.
    /// </summary>
    private const int RestoreRaceSampleIntervalMs = 125;

    /// <summary>
    /// Required stable window (in milliseconds) that every detected restore artefact must
    /// hold its mtime for before <see cref="WorkspaceManager.LoadIntoSessionAsync"/> hands the
    /// solution to MSBuild. Two consecutive samples separated by
    /// <see cref="RestoreRaceSampleIntervalMs"/> produce a ~250 ms window.
    /// </summary>
    private const int RestoreRaceStableWindowMs = 250;

    /// <summary>
    /// dr-9-10-initial-does-not-wait-for-concurrent-to-finaliz — best-effort wait for a
    /// concurrent out-of-process <c>dotnet restore</c> to finish before MSBuild opens the
    /// solution.
    /// </summary>
    /// <remarks>
    /// Enumerates <c>obj/project.assets.json</c> and <c>obj/*.dgspec.json</c> under the
    /// workspace root, polls their <see cref="File.GetLastWriteTimeUtc"/>, and returns once
    /// every file's mtime has been stable for <see cref="RestoreRaceStableWindowMs"/> ms — or
    /// the <paramref name="restoreRaceWaitMs"/> cap fires. No-op when the cap is zero, when no
    /// artefacts exist (typical on a pristine checkout before first build), or when all
    /// artefacts are already stable on the first sample (typical on a healthy load after a
    /// completed restore).
    /// </remarks>
    public virtual async Task WaitForStableRestoreArtifactsAsync(
        string fullPath,
        int restoreRaceWaitMs,
        ILogger logger,
        CancellationToken ct)
    {
        var capMs = restoreRaceWaitMs;
        if (capMs <= 0)
        {
            return;
        }

        var rootDirectory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(rootDirectory) || !Directory.Exists(rootDirectory))
        {
            return;
        }

        // Enumerate each project's obj/ directory artefacts once up-front and track their
        // timestamps in a small dictionary. EnumerateFiles is recursive but bounded by the
        // solution's own directory tree, so on real solutions this is a few dozen tiny stats.
        var artefacts = EnumerateRestoreArtefacts(rootDirectory);
        if (artefacts.Count == 0)
        {
            return;
        }

        var deadline = DateTime.UtcNow.AddMilliseconds(capMs);
        var lastSnapshot = new Dictionary<string, DateTime>(artefacts.Count, StringComparer.OrdinalIgnoreCase);
        var stableSince = new Dictionary<string, DateTime>(artefacts.Count, StringComparer.OrdinalIgnoreCase);

        // Seed the snapshot. A file that does not exist yet is tracked as DateTime.MinValue
        // so the stability check catches the "appears mid-poll" case (restore creating the
        // first project.assets.json while we race it).
        var seedNow = DateTime.UtcNow;
        foreach (var path in artefacts)
        {
            lastSnapshot[path] = SafeGetLastWriteTimeUtc(path);
            stableSince[path] = seedNow;
        }

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var now = DateTime.UtcNow;
            var allStable = true;

            foreach (var path in artefacts)
            {
                var currentMtime = SafeGetLastWriteTimeUtc(path);
                if (currentMtime != lastSnapshot[path])
                {
                    // Mtime moved — reset the stability window for this file.
                    lastSnapshot[path] = currentMtime;
                    stableSince[path] = now;
                    allStable = false;
                    continue;
                }

                if ((now - stableSince[path]).TotalMilliseconds < RestoreRaceStableWindowMs)
                {
                    allStable = false;
                }
            }

            if (allStable)
            {
                return;
            }

            if (now >= deadline)
            {
                logger.LogWarning(
                    "workspace_load: restore-race wait hit {CapMs} ms cap for '{Path}' without reaching a stable mtime window. Proceeding with load — callers may observe CS1705 drift; re-run workspace_reload after the concurrent restore finishes if so.",
                    capMs,
                    fullPath);
                return;
            }

            // Bound the delay so we never overshoot the deadline by more than one interval.
            var remainingMs = (int)Math.Max(0, (deadline - now).TotalMilliseconds);
            var delayMs = Math.Min(RestoreRaceSampleIntervalMs, remainingMs);
            if (delayMs == 0)
            {
                // Last-iteration guard: if we've arrived at the deadline, take one final
                // reading on the next loop and exit via the deadline branch.
                continue;
            }

            await Task.Delay(delayMs, ct).ConfigureAwait(false);
        }
    }

    private static List<string> EnumerateRestoreArtefacts(string rootDirectory)
    {
        // Enumerate every obj/ directory under the solution root. EnumerateDirectories with
        // SearchOption.AllDirectories is bounded by the solution tree; a typical solution
        // has one obj/ directory per project. We then look only for the two files Roslyn /
        // MSBuild actually consume during OpenSolutionAsync — project.assets.json and the
        // project's <Project>.dgspec.json — so deep nested Debug/Release/TFM subdirectories
        // do not inflate the probe set.
        var results = new List<string>();
        try
        {
            foreach (var objDir in Directory.EnumerateDirectories(rootDirectory, "obj", SearchOption.AllDirectories))
            {
                try
                {
                    var assetsPath = Path.Combine(objDir, "project.assets.json");
                    if (File.Exists(assetsPath))
                    {
                        results.Add(assetsPath);
                    }

                    foreach (var dgspec in Directory.EnumerateFiles(objDir, "*.dgspec.json", SearchOption.TopDirectoryOnly))
                    {
                        results.Add(dgspec);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Tolerate transient IO errors (a concurrent restore may delete/recreate
                    // subdirectories). The probe is best-effort; skip and continue.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort: if we cannot enumerate at all, skip the wait entirely.
        }

        return results;
    }

    private static DateTime SafeGetLastWriteTimeUtc(string path)
    {
        try
        {
            // File.Exists check collapses the "file deleted mid-probe" case into MinValue,
            // which the caller treats as a change in the next sample (restore rewrote it).
            return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DateTime.MinValue;
        }
    }

    public virtual bool DetectRestoreRequired(
        ImmutableArray<ProjectStatusDto> projects,
        IReadOnlyDictionary<string, string> globalProperties,
        ILogger logger,
        MsBuildMetadataHelper.SharedEvaluation? evaluation)
    {
        var seenPaths = new HashSet<string>(FileSystemPath.Comparer);
        foreach (var project in projects)
        {
            if (string.IsNullOrWhiteSpace(project.FilePath) || !seenPaths.Add(project.FilePath))
            {
                continue;
            }

            if (IsRestoreRequired(project.FilePath, globalProperties, logger, evaluation))
            {
                return true;
            }
        }

        return false;
    }

    public virtual bool IsRestoreRequired(
        string projectFilePath,
        IReadOnlyDictionary<string, string> globalProperties,
        ILogger logger,
        MsBuildMetadataHelper.SharedEvaluation? evaluation)
    {
        if (string.IsNullOrWhiteSpace(projectFilePath) || !File.Exists(projectFilePath))
        {
            return false;
        }

        RestoreEvaluationState state;
        try
        {
            state = EvaluateRestoreState(projectFilePath, globalProperties, evaluation);
        }
        catch (Exception ex) when (MsBuildMetadataHelper.IsExpectedEvaluationFailure(ex) ||
                                   ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogDebug("restore-drift metadata could not be read ({FailureType}); package expectations are unknown.",
                ex.GetType().Name);
            return false;
        }

        // A project with only implicit packages (netstandard2.0, for example) has no version
        // expectation, but its restored assets can still name packages that were purged. Without
        // expectations, missing or unusable assets are not evidence that a restore is needed.
        var hasExpectations = state.Expectations.Count > 0;
        if (state.ExistingAssetsPath is null)
        {
            if (!hasExpectations)
            {
                return false;
            }

            logger.LogDebug("restore-drift assets are missing or have an unsupported structure; restore is required.");
            return true;
        }

        try
        {
            var assets = LoadAssetsPackageVersions(state.ExistingAssetsPath);
            if (assets is null)
            {
                if (!hasExpectations)
                {
                    return false;
                }

                logger.LogDebug("restore-drift assets are missing or have an unsupported structure; restore is required.");
                return true;
            }

            foreach (var expectation in state.Expectations)
            {
                if (!assets.Value.PackageVersions.TryGetValue(expectation.PackageId, out var assetVersions))
                {
                    return true;
                }

                if (!string.IsNullOrWhiteSpace(expectation.RequestedVersion) &&
                    !PackageVersionMatches(expectation.RequestedVersion!, assetVersions))
                {
                    return true;
                }

                if (expectation.UsesCentralVersion)
                {
                    if (string.IsNullOrWhiteSpace(expectation.RequestedVersion) ||
                        !assets.Value.CentralPackageVersions.TryGetValue(expectation.PackageId, out var centralVersions) ||
                        !PackageVersionMatches(expectation.RequestedVersion!, centralVersions))
                    {
                        return true;
                    }
                }
            }

            if (assets.Value.HasPurgedPackage)
            {
                logger.LogDebug("restore-drift a restored package directory is missing; restore is required.");
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            if (!hasExpectations)
            {
                return false;
            }

            // Known package expectations cannot be verified against unusable assets. Preserve
            // the restore-required signal without retaining file content, paths, or exception text.
            logger.LogDebug("restore-drift assets could not be read ({FailureType}); restore is required.",
                ex.GetType().Name);
            return true;
        }

        return false;
    }

    private static readonly string[] OuterRestorePropertyNames =
    [
        "ProjectAssetsFile",
        "MSBuildProjectExtensionsPath",
        "TargetFramework",
        "TargetFrameworks",
        "ManagePackageVersionsCentrally",
        "CentralPackageVersionOverrideEnabled",
    ];

    private static readonly string[] InnerRestorePropertyNames =
    [
        "ManagePackageVersionsCentrally",
        "CentralPackageVersionOverrideEnabled",
    ];

    private static RestoreEvaluationState EvaluateRestoreState(
        string projectFilePath,
        IReadOnlyDictionary<string, string> globalProperties,
        MsBuildMetadataHelper.SharedEvaluation? evaluation)
    {
        var outer = MsBuildMetadataHelper.EvaluateProjectMetadata(
            projectFilePath, globalProperties, evaluation, OuterRestorePropertyNames);

        outer.Properties.TryGetValue("ProjectAssetsFile", out var projectAssetsFile);
        outer.Properties.TryGetValue("MSBuildProjectExtensionsPath", out var msbuildProjectExtensionsPath);
        var existingAssetsPath = ProjectMetadataParser.TryResolveExistingAssetsPath(
            projectFilePath, projectAssetsFile, msbuildProjectExtensionsPath);

        outer.Properties.TryGetValue("TargetFramework", out var outerTargetFramework);
        outer.Properties.TryGetValue("TargetFrameworks", out var outerTargetFrameworks);

        var expectations = new List<PackageExpectation>();
        var seenExpectations = new HashSet<PackageExpectation>();

        if (string.IsNullOrWhiteSpace(outerTargetFramework))
        {
            var innerTfms = ProjectMetadataParser.ParseTargetFrameworkValues(outerTargetFramework, outerTargetFrameworks);
            if (innerTfms.Count > 0)
            {
                foreach (var tfm in innerTfms)
                {
                    var inner = MsBuildMetadataHelper.EvaluateProjectMetadataForTargetFramework(
                        projectFilePath, globalProperties, tfm, evaluation, InnerRestorePropertyNames);
                    CollectExpectationsFromMetadata(inner, expectations, seenExpectations);
                }

                return new RestoreEvaluationState(expectations, existingAssetsPath);
            }
        }

        CollectExpectationsFromMetadata(outer, expectations, seenExpectations);
        return new RestoreEvaluationState(expectations, existingAssetsPath);
    }

    private static void CollectExpectationsFromMetadata(
        MsBuildMetadataHelper.EvaluatedProjectMetadata metadata,
        List<PackageExpectation> expectations,
        HashSet<PackageExpectation> seenExpectations)
    {
        var isCpmEnabled = metadata.Properties.TryGetValue("ManagePackageVersionsCentrally", out var cpmValue) &&
            string.Equals(cpmValue, "true", StringComparison.OrdinalIgnoreCase);
        var isOverrideEnabled = !metadata.Properties.TryGetValue("CentralPackageVersionOverrideEnabled", out var overrideValue) ||
            !string.Equals(overrideValue, "false", StringComparison.OrdinalIgnoreCase);

        Dictionary<string, string>? centralVersions = null;
        if (isCpmEnabled)
        {
            centralVersions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pv in metadata.PackageVersions)
            {
                if (!string.IsNullOrWhiteSpace(pv.Include) && !string.IsNullOrWhiteSpace(pv.Version))
                {
                    centralVersions[pv.Include.Trim()] = pv.Version.Trim();
                }
            }
        }

        foreach (var item in metadata.PackageReferences)
        {
            if (item.IsImplicitlyDefined || string.IsNullOrWhiteSpace(item.Include))
            {
                continue;
            }

            var packageId = item.Include.Trim();
            var hasOverride = isCpmEnabled && isOverrideEnabled && !string.IsNullOrWhiteSpace(item.VersionOverride);
            var explicitVersion = hasOverride
                ? item.VersionOverride.Trim()
                : !string.IsNullOrWhiteSpace(item.Version)
                    ? item.Version.Trim()
                    : null;

            PackageExpectation expectation;
            if (explicitVersion is not null)
            {
                expectation = new PackageExpectation(packageId, explicitVersion, UsesCentralVersion: false);
            }
            else if (isCpmEnabled)
            {
                centralVersions!.TryGetValue(packageId, out var centralVersion);
                expectation = new PackageExpectation(
                    packageId,
                    string.IsNullOrWhiteSpace(centralVersion) ? null : centralVersion,
                    UsesCentralVersion: true);
            }
            else
            {
                expectation = new PackageExpectation(packageId, RequestedVersion: null, UsesCentralVersion: false);
            }

            if (seenExpectations.Add(expectation))
            {
                expectations.Add(expectation);
            }
        }
    }

    /// <summary>
    /// workspace-restore-packages-path: reads <c>project.restore.packagesPath</c> from the project's
    /// evaluated active assets file — the package folder the last restore wrote to (for
    /// example a worktree scratch folder). Returns <see langword="null"/> when the assets file, the
    /// property, or a non-empty string value is absent, or when the file cannot be read. This
    /// best-effort drift read does not authorize restore commands; the invocation planner uses
    /// <see cref="ReadRestorePackagesPathForInvocation"/> to refuse unreadable active assets.
    /// </summary>
    public static string? TryReadRestorePackagesPath(string projectFilePath, IReadOnlyDictionary<string, string> globalProperties)
    {
        try
        {
            var assetsPath = ProjectMetadataParser.GetExistingAssetsPath(projectFilePath, globalProperties, evaluation: null);
            if (assetsPath is null)
            {
                return null;
            }

            using var stream = File.OpenRead(assetsPath);
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("project", out var project) &&
                project.ValueKind == JsonValueKind.Object &&
                project.TryGetProperty("restore", out var restore) &&
                restore.ValueKind == JsonValueKind.Object &&
                restore.TryGetProperty("packagesPath", out var packagesPath) &&
                packagesPath.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(packagesPath.GetString()))
            {
                return packagesPath.GetString();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Best-effort read cannot infer a recorded package root from unreadable assets.
        }

        return null;
    }

    /// <summary>Read the active restore authority for command planning; only a missing file is a first restore.</summary>
    internal static string? ReadRestorePackagesPathForInvocation(string assetsPath)
    {
        try
        {
            // File.Exists also returns false on access failures, so it cannot establish absence.
            var attributes = File.GetAttributes(assetsPath);
            if ((attributes & FileAttributes.Directory) != 0)
            {
                throw new IOException("The evaluated assets path is a directory.");
            }

            using var stream = File.OpenRead(assetsPath);
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("project", out var project) ||
                project.ValueKind != JsonValueKind.Object ||
                !project.TryGetProperty("restore", out var restore) ||
                restore.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("The active assets file has no restore object.");
            }

            if (!restore.TryGetProperty("packagesPath", out var packagesPath)) return null;
            if (packagesPath.ValueKind != JsonValueKind.String)
            {
                throw new JsonException("The active assets file has an invalid packagesPath.");
            }

            var value = packagesPath.GetString();
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new PublicInvalidOperationException(
                "The active restore assets file could not be read. Restore it in its evaluated location and retry.",
                InvalidOperationErrors.Internal("Could not read the active restore assets file.", ex));
        }
    }

    /// <summary>
    /// workspace-load-missing-assets-auto-restore: true when the project evaluates at least one
    /// active non-implicit <c>PackageReference</c> but has no <c>project.assets.json</c> at all — the "never restored"
    /// state, distinct from version drift (which <see cref="IsRestoreRequired"/> also reports). The
    /// assets file is located where MSBuild would write it, so <c>UseArtifactsOutput</c> and a
    /// custom <c>BaseIntermediateOutputPath</c>/<c>MSBuildProjectExtensionsPath</c> are not
    /// misread as missing. Unevaluable or unreadable projects treat package expectations as
    /// unknown and return <see langword="false"/> (logged at debug).
    /// </summary>
    public static bool HasMissingAssets(string projectFilePath, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(projectFilePath) || !File.Exists(projectFilePath))
        {
            return false;
        }

        try
        {
            var state = EvaluateRestoreState(projectFilePath, MsBuildMetadataHelper.DefaultGlobalProperties, evaluation: null);
            return state.Expectations.Count > 0 && state.ExistingAssetsPath is null;
        }
        catch (Exception ex) when (MsBuildMetadataHelper.IsExpectedEvaluationFailure(ex) ||
                                   ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogDebug("missing-assets detection skipped ({FailureType}); package expectations are unknown.",
                ex.GetType().Name);
            return false;
        }
    }

    private static (Dictionary<string, HashSet<string>> PackageVersions, Dictionary<string, HashSet<string>> CentralPackageVersions, bool HasPurgedPackage)? LoadAssetsPackageVersions(
        string assetsPath)
    {

        using var stream = File.OpenRead(assetsPath);
        using var document = JsonDocument.Parse(stream);
        if (AssetsFileContainsRestoreErrorLog(document.RootElement))
        {
            return null;
        }

        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("project", out var project) ||
            project.ValueKind != JsonValueKind.Object ||
            !project.TryGetProperty("frameworks", out var frameworks) ||
            frameworks.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var packageVersions = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var centralPackageVersions = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var framework in frameworks.EnumerateObject())
        {
            if (framework.Value.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (framework.Value.TryGetProperty("dependencies", out var dependencies))
            {
                if (dependencies.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }

                foreach (var dependency in dependencies.EnumerateObject())
                {
                    if (dependency.Value.ValueKind != JsonValueKind.Object)
                    {
                        return null;
                    }

                    if (!dependency.Value.TryGetProperty("version", out var versionElement))
                    {
                        continue;
                    }

                    if (versionElement.ValueKind != JsonValueKind.String)
                    {
                        return null;
                    }

                    AddVersion(packageVersions, dependency.Name, versionElement.GetString());
                }
            }

            if (framework.Value.TryGetProperty("centralPackageVersions", out var centralVersions))
            {
                if (centralVersions.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }

                foreach (var centralVersion in centralVersions.EnumerateObject())
                {
                    if (centralVersion.Value.ValueKind != JsonValueKind.String)
                    {
                        return null;
                    }

                    AddVersion(centralPackageVersions, centralVersion.Name, centralVersion.Value.GetString());
                }
            }
        }

        return (packageVersions, centralPackageVersions, HasPurgedPackage(document.RootElement));
    }

    /// <summary>
    /// True when a restored package's directory is in none of the assets' package folders (the
    /// SDK's NETSDK1064), for example after the packages cache was deleted. Assets that record no
    /// package folder or no library path give nothing to verify.
    /// </summary>
    private static bool HasPurgedPackage(JsonElement root)
    {
        if (!root.TryGetProperty("packageFolders", out var folders) || folders.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("libraries", out var libraries) || libraries.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var packageFolders = folders.EnumerateObject().Select(folder => folder.Name).ToList();
        return packageFolders.Count > 0 && libraries.EnumerateObject().Any(library =>
            library.Value.ValueKind == JsonValueKind.Object &&
            library.Value.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String &&
            type.ValueEquals("package") &&
            library.Value.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String &&
            !packageFolders.Exists(folder => Directory.Exists(Path.Combine(folder, path.GetString()!))));
    }

    /// <summary>
    /// NuGet records failed restore attempts (for example NU1201) in <c>project.assets.json</c>
    /// <c>logs</c> even when other sections look structurally valid. A restore warning escalated to an
    /// error (an audit finding under <c>TreatWarningsAsErrors</c>, for example) does not count: restoring
    /// again cannot clear it, and an audit or version warning leaves the graph resolved.
    /// </summary>
    private static bool AssetsFileContainsRestoreErrorLog(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("logs", out var logs) ||
            logs.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var entry in logs.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object ||
                !entry.TryGetProperty("level", out var level) ||
                level.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            if (string.Equals(level.GetString(), "Error", StringComparison.OrdinalIgnoreCase) &&
                !IsRestoreWarningCode(entry))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsRestoreWarningCode(JsonElement logEntry) =>
        logEntry.TryGetProperty("code", out var code) &&
        code.ValueKind == JsonValueKind.String &&
        code.GetString() is { } value &&
        value.StartsWith("NU", StringComparison.Ordinal) &&
        int.TryParse(value.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
        // NuGet's warning codes: restore (NU1500-NU1999) and package signing (NU3000-NU3099 but for
        // the five signing errors).
        number is (>= 1500 and <= 1999) or
            (>= 3000 and <= 3099 and not (3001 or 3004 or 3005 or 3008 or 3034));

    private static void AddVersion(Dictionary<string, HashSet<string>> versions, string packageId, string? version)
    {
        if (string.IsNullOrWhiteSpace(packageId) || string.IsNullOrWhiteSpace(version))
        {
            return;
        }

        if (!versions.TryGetValue(packageId, out var values))
        {
            values = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            versions[packageId] = values;
        }

        values.Add(version.Trim());
    }

    private static bool PackageVersionMatches(string expectedVersion, IReadOnlySet<string> actualVersions)
    {
        var expected = expectedVersion.Trim();
        if (string.IsNullOrWhiteSpace(expected))
        {
            return false;
        }

        if (actualVersions.Contains(expected))
        {
            return true;
        }

        // NuGet rewrites the requested version into normalized range text when it writes
        // project.assets.json ("13.0" -> "[13.0.0, )", "[9.0,10.0)" -> "[9.0.0, 10.0.0)").
        // Compare canonical forms so a spelling difference is not reported as drift after a restore.
        var canonicalExpected = CanonicalizeVersionRange(expected);
        foreach (var actual in actualVersions)
        {
            if (string.Equals(CanonicalizeVersionRange(actual), canonicalExpected, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Canonical NuGet range text: a bare version is the inclusive minimum <c>[v,)</c>; each bound
    /// goes through <see cref="CanonicalizeVersionBound"/>; whitespace is dropped.
    /// </summary>
    private static string CanonicalizeVersionRange(string version)
    {
        var text = version.Trim();
        if (text.Length == 0)
        {
            return text;
        }

        if (text[0] is not ('[' or '('))
        {
            return $"[{CanonicalizeVersionBound(text)},)";
        }

        if (text[^1] is not (']' or ')'))
        {
            return text;
        }

        var parts = text[1..^1].Split(',');
        return parts.Length switch
        {
            1 => $"{text[0]}{CanonicalizeVersionBound(parts[0])},{CanonicalizeVersionBound(parts[0])}{text[^1]}",
            2 => $"{text[0]}{CanonicalizeVersionBound(parts[0])},{CanonicalizeVersionBound(parts[1])}{text[^1]}",
            _ => text,
        };
    }

    /// <summary>
    /// Normalizes one bound the way NuGet does: build metadata dropped, numeric core padded to three
    /// parts (a fourth is kept only when non-zero), prerelease label kept. Floating or unparseable
    /// bounds are returned trimmed and otherwise unchanged, because NuGet writes them verbatim.
    /// </summary>
    private static string CanonicalizeVersionBound(string bound)
    {
        var text = bound.Trim();
        if (text.Length == 0 || text.Contains('*', StringComparison.Ordinal))
        {
            return text;
        }

        var plus = text.IndexOf('+', StringComparison.Ordinal);
        if (plus >= 0)
        {
            text = text[..plus];
        }

        string? prerelease = null;
        var dash = text.IndexOf('-', StringComparison.Ordinal);
        if (dash >= 0)
        {
            prerelease = text[(dash + 1)..];
            text = text[..dash];
        }

        var numbers = text.Split('.');
        if (numbers.Length > 4)
        {
            return bound.Trim();
        }

        var parsed = new List<int>(4);
        foreach (var number in numbers)
        {
            if (!int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            {
                return bound.Trim();
            }

            parsed.Add(value);
        }

        while (parsed.Count < 3)
        {
            parsed.Add(0);
        }

        if (parsed.Count == 4 && parsed[3] == 0)
        {
            parsed.RemoveAt(3);
        }

        var core = string.Join('.', parsed.Select(value => value.ToString(CultureInfo.InvariantCulture)));
        return prerelease is null ? core : $"{core}-{prerelease}";
    }

    private readonly record struct PackageExpectation(string PackageId, string? RequestedVersion, bool UsesCentralVersion);

    private readonly record struct RestoreEvaluationState(
        IReadOnlyList<PackageExpectation> Expectations,
        string? ExistingAssetsPath);
}
