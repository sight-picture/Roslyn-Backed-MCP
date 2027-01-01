using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Build.Evaluation;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Services;
using RoslynProject = Microsoft.CodeAnalysis.Project;

namespace RoslynMcp.Roslyn.Helpers;

internal static class ProjectMetadataParser
{
    /// <summary>
    /// Reads the NuGet-resolved version of <paramref name="packageId"/> from the project's
    /// evaluated active assets file — the authoritative record of what actually got
    /// restored. Returns
    /// <see langword="null"/> when the project hasn't been restored, the assets file can't be
    /// read, the package isn't referenced (directly or transitively), or its version string
    /// doesn't parse as a <see cref="Version"/>.
    /// </summary>
    public static Version? TryGetResolvedPackageVersion(string? projectFilePath, string packageId, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(projectFilePath))
        {
            return null;
        }

        string? assetsPath = null;
        try
        {
            assetsPath = GetExistingAssetsPath(projectFilePath, MsBuildMetadataHelper.DefaultGlobalProperties, evaluation: null);
            if (assetsPath is null)
            {
                return null;
            }

            foreach (var versionText in ResolvedVersionTexts(ReadAssetsLibraryNames(assetsPath), packageId))
            {
                if (Version.TryParse(versionText, out var version))
                {
                    return version;
                }
            }

            return null;
        }
        catch (Exception ex) when (IsExpectedAssetsReadFailure(ex))
        {
            logger?.LogDebug(ex, "Failed to read resolved version of {PackageId} from {Path}", packageId, assetsPath);
            return null;
        }
    }

    /// <summary>The <c>Name/Version</c> keys of the assets file's <c>libraries</c> object.</summary>
    private static string[] ReadAssetsLibraryNames(string assetsPath)
    {
        using var stream = File.OpenRead(assetsPath);
        using var document = JsonDocument.Parse(stream);
        return document.RootElement.ValueKind == JsonValueKind.Object &&
            document.RootElement.TryGetProperty("libraries", out var libraries) &&
            libraries.ValueKind == JsonValueKind.Object
                ? libraries.EnumerateObject().Select(library => library.Name).ToArray()
                : [];
    }

    private static IEnumerable<string> ResolvedVersionTexts(string[] libraryNames, string packageId)
    {
        var prefix = packageId + "/";
        return libraryNames
            .Where(name => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(name => name[prefix.Length..]);
    }

    private static bool IsExpectedAssetsReadFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or JsonException;

    /// <summary>Returns only an existing evaluated active assets file; stale default files are never fallback authority.</summary>
    internal static string? GetExistingAssetsPath(
        string projectFilePath,
        IReadOnlyDictionary<string, string> globalProperties,
        MsBuildMetadataHelper.SharedEvaluation? evaluation)
    {
        string projectDirectory;
        try
        {
            projectDirectory = GetProjectDirectory(projectFilePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }

        string[] values;
        try
        {
            values = MsBuildMetadataHelper.EvaluateProperties(projectFilePath, globalProperties, evaluation,
                "ProjectAssetsFile", "MSBuildProjectExtensionsPath");
        }
        catch (Exception ex) when (MsBuildMetadataHelper.IsExpectedEvaluationFailure(ex))
        {
            return null;
        }

        return TryResolveExistingAssetsPath(projectFilePath, values[0], values[1]);
    }

    internal static string? TryResolveExistingAssetsPath(
        string projectFilePath,
        string? projectAssetsFile,
        string? msbuildProjectExtensionsPath)
    {
        try
        {
            var projectDirectory = GetProjectDirectory(projectFilePath);
            var activePath = ResolveAssetsPath(
                projectDirectory,
                [projectAssetsFile ?? string.Empty, msbuildProjectExtensionsPath ?? string.Empty]);
            return File.Exists(activePath) ? activePath : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            // An invalid or unreadable active assets path provides no assets authority.
            return null;
        }
    }

    /// <summary>
    /// Resolve the evaluated active path without treating evaluation or access failure as absence.
    /// <see langword="null"/> means the project declares no assets location at all (a project
    /// without the SDK or NuGet imports), so it has no restore output of its own.
    /// </summary>
    internal static string? GetEvaluatedAssetsPath(string projectFilePath, IReadOnlyDictionary<string, string> globalProperties)
    {
        var projectDirectory = GetProjectDirectory(projectFilePath);
        var values = MsBuildMetadataHelper.EvaluateProperties(projectFilePath, globalProperties,
            "ProjectAssetsFile", "MSBuildProjectExtensionsPath");
        return Array.TrueForAll(values, string.IsNullOrWhiteSpace) ? null : ResolveAssetsPath(projectDirectory, values);
    }

    private static string GetProjectDirectory(string projectFilePath)
    {
        var projectDirectory = Path.GetDirectoryName(projectFilePath);
        if (string.IsNullOrWhiteSpace(projectDirectory))
        {
            throw InvalidOperationErrors.Internal("The project has no parent directory.");
        }

        return projectDirectory;
    }

    private static string ResolveAssetsPath(string projectDirectory, string[] values)
    {
        var assetsFile = values[0];
        if (string.IsNullOrWhiteSpace(assetsFile))
        {
            if (string.IsNullOrWhiteSpace(values[1]))
            {
                throw InvalidOperationErrors.Internal("The active assets path could not be evaluated.");
            }

            assetsFile = Path.Combine(values[1], "project.assets.json");
        }

        return Path.GetFullPath(assetsFile.Trim(), projectDirectory);
    }

    public static IReadOnlyList<string> GetTargetFrameworks(
        RoslynProject project,
        XDocument? document,
        ILogger? logger,
        MsBuildMetadataHelper.SharedEvaluation evaluation)
    {
        var evaluatedFrameworks = GetEvaluatedTargetFrameworks(project.FilePath,
            MsBuildMetadataHelper.GetWorkspaceGlobalProperties(project.Solution.Workspace), logger, evaluation);
        return evaluatedFrameworks.Count > 0 ? evaluatedFrameworks : GetTargetFrameworks(document);
    }

    public static IReadOnlyList<string> GetTargetFrameworks(XDocument? document)
    {
        if (document is null)
        {
            return ["unknown"];
        }

        var targetFramework = document.Descendants("TargetFramework").Select(element => element.Value.Trim());
        var targetFrameworks = document.Descendants("TargetFrameworks")
            .SelectMany(element => element.Value
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        var allFrameworks = targetFramework.Concat(targetFrameworks).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return allFrameworks.Count > 0 ? allFrameworks : ["unknown"];
    }

    internal static IReadOnlyList<string> GetEvaluatedTargetFrameworks(
        string? projectFilePath,
        IReadOnlyDictionary<string, string> globalProperties,
        ILogger? logger,
        MsBuildMetadataHelper.SharedEvaluation? evaluation)
    {
        if (string.IsNullOrWhiteSpace(projectFilePath) || !File.Exists(projectFilePath))
        {
            return [];
        }

        try
        {
            var values = MsBuildMetadataHelper.EvaluateProperties(projectFilePath, globalProperties, evaluation, "TargetFramework", "TargetFrameworks");
            return ParseTargetFrameworkValues(values[0], values[1]);
        }
        catch (Exception ex) when (MsBuildMetadataHelper.IsExpectedEvaluationFailure(ex))
        {
            logger?.LogDebug(ex, "Failed to evaluate target frameworks for project {Path}", projectFilePath);
            return [];
        }
    }

    /// <summary>Whether a project targeting <paramref name="framework"/> can reference a <paramref name="candidate"/> build, as MSBuild decides it.</summary>
    internal static bool IsTargetFrameworkCompatible(string framework, string candidate) =>
        MsBuildMetadataHelper.EvaluateExpression(
            $"$([MSBuild]::IsTargetFrameworkCompatible('{framework}', '{candidate}'))") == bool.TrueString;

    internal static IReadOnlyList<string> ParseTargetFrameworkValues(string? targetFramework, string? targetFrameworks)
    {
        // MSBuild builds only TargetFramework when it is set; TargetFrameworks applies when it is empty.
        if (!string.IsNullOrWhiteSpace(targetFramework))
            return [targetFramework.Trim()];

        return (targetFrameworks ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static readonly HashSet<string> TestPackageNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "xunit", "xunit.core", "xunit.v3", "xunit.v3.core",
        "NUnit", "NUnit3TestAdapter",
        "MSTest.TestFramework", "Microsoft.NET.Test.Sdk",
        // TUnit ships its own Microsoft.Testing.Platform host instead of the classic VSTest
        // adapter, so it never references Microsoft.NET.Test.Sdk and doesn't stamp
        // <IsTestProject> itself — without this entry these projects were invisible to
        // test_discover/test_run (0 test projects found).
        "TUnit",
    };

    /// <summary>
    /// Authored-XML syntax predicate: an unevaluated read of the project file alone. It decides only
    /// where evaluation is unavailable, and what stays runnable for authored test projects.
    /// </summary>
    public static bool IsTestProject(XDocument? document)
    {
        if (document is null)
        {
            return false;
        }

        // Explicit <IsTestProject>true</IsTestProject> (MSTest SDK sets this automatically)
        var isTestProject = document.Descendants("IsTestProject").FirstOrDefault()?.Value;
        if (bool.TryParse(isTestProject, out var parsed) && parsed)
        {
            return true;
        }

        // Heuristic: check for test framework package references (xUnit, NUnit, MSTest)
        var packageReferences = document.Descendants("PackageReference");
        foreach (var pkgRef in packageReferences)
        {
            var include = pkgRef.Attribute("Include")?.Value;
            if (include is not null && TestPackageNames.Contains(include))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Evaluates the loaded head of <paramref name="project"/>: a multi-targeted head is evaluated
    /// for its own target framework, any other under <paramref name="globalProperties"/> alone.
    /// Evaluation failures propagate (see <see cref="MsBuildMetadataHelper.IsExpectedEvaluationFailure"/>).
    /// </summary>
    internal static MsBuildMetadataHelper.EvaluatedProjectMetadata ReadEvaluatedEntry(
        IReadOnlyDictionary<string, string> globalProperties,
        RoslynProject project,
        MsBuildMetadataHelper.SharedEvaluation? evaluation,
        params string[] propertyNames)
    {
        var suffix = CrossProjectRefactoringService.TargetFrameworkSuffix(project);
        // Only a multi-targeted head differs from its file name; a file name can itself end in parentheses.
        return suffix.Length > 2 && project.Name != Path.GetFileNameWithoutExtension(project.FilePath)
            ? MsBuildMetadataHelper.EvaluateProjectMetadataForTargetFramework(
                project.FilePath!, globalProperties, suffix[1..^1], evaluation, propertyNames)
            : MsBuildMetadataHelper.EvaluateProjectMetadata(project.FilePath!, globalProperties, evaluation, propertyNames);
    }

    /// <summary>
    /// The published classification of one loaded head. An evaluated <c>IsTestProject=true</c> or an
    /// evaluated test package makes it a test project. An explicit <c>false</c> overrides a VSTest
    /// package only once the restore assets hold every such package: until then a package's own
    /// props have not had their say. It never overrides an MTP-only framework, which runs without
    /// reading the property. Falls back to the authored XML when evaluation fails.
    /// </summary>
    internal static bool EvaluateIsTestProject(
        RoslynProject project,
        XDocument? document,
        MsBuildMetadataHelper.SharedEvaluation? evaluation,
        ILogger? logger)
    {
        if (string.IsNullOrWhiteSpace(project.FilePath) || !File.Exists(project.FilePath))
        {
            return false;
        }

        var globalProperties = MsBuildMetadataHelper.GetWorkspaceGlobalProperties(project.Solution.Workspace);
        try
        {
            var entry = ReadEvaluatedEntry(globalProperties, project, evaluation, "IsTestProject");
            bool? declared = bool.TryParse(entry.Properties["IsTestProject"], out var parsed) ? parsed : null;
            if (declared == true)
            {
                return true;
            }

            var testPackages = entry.PackageReferences
                .Select(reference => reference.Include)
                .Where(TestPackageNames.Contains)
                .ToArray();
            return testPackages.Length > 0 &&
                (declared is null || RequiresMtpNativeExecution(testPackages) ||
                 !RestoreHoldsAll(project.FilePath, testPackages, globalProperties, evaluation, logger));
        }
        catch (Exception ex) when (MsBuildMetadataHelper.IsExpectedEvaluationFailure(ex))
        {
            logger?.LogWarning(ex,
                "Could not evaluate whether '{ProjectName}' is a test project; using the authored project XML.",
                project.Name);
            return IsTestProject(document);
        }
    }

    private static bool RestoreHoldsAll(
        string projectFilePath,
        string[] packageIds,
        IReadOnlyDictionary<string, string> globalProperties,
        MsBuildMetadataHelper.SharedEvaluation? evaluation,
        ILogger? logger)
    {
        var assetsPath = GetExistingAssetsPath(projectFilePath, globalProperties, evaluation);
        if (assetsPath is null)
        {
            return false;
        }

        try
        {
            var libraryNames = ReadAssetsLibraryNames(assetsPath);
            return packageIds.All(packageId => ResolvedVersionTexts(libraryNames, packageId).Any());
        }
        catch (Exception ex) when (IsExpectedAssetsReadFailure(ex))
        {
            logger?.LogDebug(ex, "Failed to read restored packages from {Path}", assetsPath);
            return false;
        }
    }

    /// <summary>
    /// Whether <paramref name="project"/>'s published status entry, matched by name and path, is a
    /// test project. A multi-targeted project has one entry per target framework.
    /// </summary>
    public static bool IsTestProject(RoslynProject project, IReadOnlyList<ProjectStatusDto> statuses)
    {
        var name = ResolveProjectName(project);
        var path = ResolveProjectPath(project);
        return statuses.Any(status => status.IsTestProject &&
            string.Equals(status.Name, name, StringComparison.Ordinal) &&
            string.Equals(status.FilePath, path, FileSystemPath.Comparison));
    }

    /// <summary>
    /// Whether the surfaces that run tests accept the project file: one of its published entries is
    /// a test project, or its authored XML declares one.
    /// </summary>
    public static bool IsRunnableTestProjectFile(
        string? filePath,
        IReadOnlyList<ProjectStatusDto> statuses,
        ILogger? logger = null) =>
        statuses.Any(status => status.IsTestProject &&
            string.Equals(status.FilePath, filePath, FileSystemPath.Comparison)) ||
        IsTestProject(LoadProjectDocument(filePath, logger));

    /// <summary>
    /// The evaluated <c>PackageReference</c> names of every loaded head of <paramref name="filePath"/>;
    /// a head that cannot be evaluated contributes none.
    /// </summary>
    internal static IReadOnlySet<string> EvaluatedPackageNames(
        Solution solution,
        string filePath,
        Action<Exception, RoslynProject> onEvaluationFailure,
        CancellationToken ct)
    {
        var globalProperties = MsBuildMetadataHelper.GetWorkspaceGlobalProperties(solution.Workspace);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in solution.Projects.Where(project =>
                     string.Equals(project.FilePath, filePath, FileSystemPath.Comparison)))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var entry = ReadEvaluatedEntry(globalProperties, project, evaluation: null);
                names.UnionWith(entry.PackageReferences.Select(reference => reference.Include));
            }
            catch (Exception ex) when (MsBuildMetadataHelper.IsExpectedEvaluationFailure(ex))
            {
                onEvaluationFailure(ex, project);
            }
        }

        return names;
    }

    /// <summary>Whether evaluated package names include an MTP-only test framework.</summary>
    internal static bool RequiresMtpNativeExecution(IEnumerable<string> packageNames) =>
        packageNames.Any(MtpOnlyTestFrameworkPackageNames.Contains);

    /// <summary>
    /// Test frameworks that are built entirely on Microsoft.Testing.Platform (MTP) and never
    /// register with the classic VSTest adapter — currently just TUnit
    /// (https://learn.microsoft.com/dotnet/core/testing/#testing-tools: "TUnit is entirely
    /// built on top of MTP and doesn't support VSTest"). Unlike MSTest/NUnit/xUnit, which stay
    /// VSTest-compatible via Microsoft.Testing.Extensions.VSTestBridge, a project referencing
    /// one of these packages requires the MTP-native <c>dotnet test</c> argument shape —
    /// <c>--logger</c>/<c>--filter</c> are silently ignored for it.
    /// </summary>
    private static readonly HashSet<string> MtpOnlyTestFrameworkPackageNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "TUnit",
    };

    /// <summary>
    /// True when <paramref name="document"/> references a test framework that only supports
    /// Microsoft.Testing.Platform (MTP), never the classic VSTest adapter. Callers that shell
    /// out to <c>dotnet test</c> must use the MTP-native argument shape for such a project.
    /// </summary>
    public static bool RequiresMtpNativeExecution(XDocument? document)
    {
        if (document is null)
        {
            return false;
        }

        foreach (var pkgRef in document.Descendants("PackageReference"))
        {
            var include = pkgRef.Attribute("Include")?.Value;
            if (include is not null && MtpOnlyTestFrameworkPackageNames.Contains(include))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// project-graph-output-type-misreports-sdk-defaulted-exe: SDK-defaulted OutputType
    /// resolution. The raw-XML overload below sees no <c>&lt;OutputType&gt;</c> element for
    /// <c>Microsoft.NET.Sdk.Web</c> and <c>Microsoft.NET.Sdk.Worker</c> projects that omit
    /// the property explicitly, and incorrectly returns <c>"Library"</c>. The SDK targets
    /// inject <c>OutputType=Exe</c> at evaluation time; this overload runs the same
    /// <see cref="ProjectCollection"/> evaluation as <see cref="GetEvaluatedTargetFrameworks"/>
    /// and falls back to the XML-only path when MSBuild evaluation is unavailable.
    /// </summary>
    public static string GetOutputType(
        RoslynProject project,
        XDocument? document,
        ILogger? logger,
        MsBuildMetadataHelper.SharedEvaluation evaluation)
    {
        var evaluated = GetEvaluatedOutputType(project.FilePath,
            MsBuildMetadataHelper.GetWorkspaceGlobalProperties(project.Solution.Workspace), logger, evaluation);
        return !string.IsNullOrWhiteSpace(evaluated) ? evaluated : GetOutputType(document);
    }

    public static string GetOutputType(XDocument? document)
    {
        return document?.Descendants("OutputType").FirstOrDefault()?.Value.Trim() ?? "Library";
    }

    internal static string? GetEvaluatedOutputType(
        string? projectFilePath,
        IReadOnlyDictionary<string, string> globalProperties,
        ILogger? logger,
        MsBuildMetadataHelper.SharedEvaluation? evaluation)
    {
        if (string.IsNullOrWhiteSpace(projectFilePath) || !File.Exists(projectFilePath))
        {
            return null;
        }

        try
        {
            var outputType = MsBuildMetadataHelper.EvaluateProperties(projectFilePath, globalProperties, evaluation, "OutputType")[0];
            return string.IsNullOrWhiteSpace(outputType) ? null : outputType.Trim();
        }
        catch (Exception ex) when (MsBuildMetadataHelper.IsExpectedEvaluationFailure(ex))
        {
            logger?.LogDebug(ex, "Failed to evaluate output type for project {Path}", projectFilePath);
            return null;
        }
    }

    public static string GetAssemblyName(RoslynProject project)
    {
        if (project.CompilationOptions?.AssemblyIdentityComparer is not null && !string.IsNullOrWhiteSpace(project.AssemblyName))
        {
            return project.AssemblyName;
        }

        return project.Name;
    }

    /// <summary>
    /// project-graph-missing-metadata-fields: defensive name resolver. Roslyn's
    /// <see cref="RoslynProject.Name"/> is declared non-nullable but can surface as an empty
    /// string when a project is loaded without a populated <c>&lt;AssemblyName&gt;</c> or when
    /// the underlying MSBuild evaluation raced with a reload. Fall back through (1) the
    /// populated AssemblyName, (2) a filename-derived stem, (3) the literal "unknown"
    /// sentinel — never emit an empty string into the project graph or status DTO since
    /// downstream tools (scaffold_test_preview, DI resolution) rely on a non-empty name for
    /// lookup.
    /// </summary>
    public static string ResolveProjectName(RoslynProject project)
    {
        if (!string.IsNullOrWhiteSpace(project.Name))
            return project.Name;

        if (!string.IsNullOrWhiteSpace(project.AssemblyName))
            return project.AssemblyName;

        if (!string.IsNullOrWhiteSpace(project.FilePath))
            return Path.GetFileNameWithoutExtension(project.FilePath);

        return "unknown";
    }

    /// <summary>
    /// project-graph-missing-metadata-fields: defensive path resolver. Matches the
    /// <see cref="ResolveProjectName"/> contract — never emits empty / whitespace strings
    /// into the project graph.
    /// </summary>
    public static string ResolveProjectPath(RoslynProject project) =>
        string.IsNullOrWhiteSpace(project.FilePath) ? "unknown" : project.FilePath;

    public static XDocument? LoadProjectDocument(string? projectFilePath, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(projectFilePath) || !File.Exists(projectFilePath))
        {
            return null;
        }

        try
        {
            return XmlFileLoader.Load(projectFilePath);
        }
        catch (Exception ex) when (IsExpectedProjectReadFailure(ex))
        {
            logger?.LogWarning(ex, "Failed to parse project file {Path}", projectFilePath);
            return null;
        }
    }

    internal static bool IsExpectedProjectReadFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or XmlException;

    /// <summary>
    /// Computes the relative
    /// folder segments from a project file to a target file, for use as the <c>folders</c>
    /// argument to <see cref="Microsoft.CodeAnalysis.Project.AddDocument(string, Microsoft.CodeAnalysis.Text.SourceText, System.Collections.Generic.IEnumerable{string}?, string?, System.Collections.Generic.IReadOnlyList{string}?, bool)"/>.
    /// Omitting folders makes MSBuildWorkspace treat the added document as living at project
    /// root, which — when our own explicit disk write uses a deeper path — produces TWO files
    /// on disk (the deep path plus a rogue project-root copy). All AddDocument callers that
    /// target a file outside the project root MUST pass folders to keep Roslyn's path
    /// resolution consistent with the explicit write.
    /// </summary>
    /// <param name="projectFilePath">The absolute path to the .csproj.</param>
    /// <param name="filePath">The absolute path to the file being added.</param>
    /// <returns>
    /// The relative folder segments from the project directory to the file directory (one rooted segment when
    /// no relative form exists), or an empty list when the file lives at project root or when paths are not resolvable.
    /// </returns>
    public static IReadOnlyList<string> ComputeDocumentFolders(string? projectFilePath, string filePath)
    {
        if (string.IsNullOrWhiteSpace(projectFilePath))
        {
            return [];
        }

        var projectDirectory = Path.GetDirectoryName(projectFilePath);
        var fileDirectory = Path.GetDirectoryName(filePath);
        if (string.IsNullOrWhiteSpace(projectDirectory) || string.IsNullOrWhiteSpace(fileDirectory))
        {
            return [];
        }

        var relativeDirectory = Path.GetRelativePath(projectDirectory, fileDirectory);
        if (string.Equals(relativeDirectory, ".", StringComparison.Ordinal))
        {
            return [];
        }

        // Another volume or share has no relative form. One rooted segment still combines back to the directory;
        // split segments would drop the UNC prefix and land under the project.
        if (Path.IsPathRooted(relativeDirectory))
        {
            return [relativeDirectory];
        }

        return relativeDirectory
            .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Where(folder => !string.IsNullOrWhiteSpace(folder) && folder != ".")
            .ToArray();
    }

    /// <summary>
    /// Returns <see langword="true"/> when the project file is SDK-style
    /// (has an <c>Sdk=</c> attribute on the root <c>&lt;Project&gt;</c> element
    /// or a top-level <c>&lt;Sdk&gt;</c> import) AND does not explicitly disable
    /// default compile items with <c>&lt;EnableDefaultCompileItems&gt;false&lt;/EnableDefaultCompileItems&gt;</c>.
    /// </summary>
    /// <remarks>
    /// When this returns true, the server MUST NOT let
    /// <see cref="Microsoft.CodeAnalysis.MSBuild.MSBuildWorkspace.TryApplyChanges(Microsoft.CodeAnalysis.Solution)"/>
    /// inject an explicit <c>&lt;Compile Include="…"/&gt;</c> for an added document —
    /// the default glob picks up the file automatically on the next workspace load, and
    /// an explicit include produces the <c>Duplicate 'Compile' items were included</c>
    /// MSBuild error reported in the firewall-analyzer audit §9.6
    /// and IT-Chat-Bot audit §9.1.
    /// </remarks>
    public static bool IsSdkStyleWithDefaultCompileItems(string? projectFilePath, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(projectFilePath) || !File.Exists(projectFilePath))
        {
            return false;
        }

        var document = LoadProjectDocument(projectFilePath, logger);
        return IsSdkStyleWithDefaultCompileItems(document);
    }

    /// <summary>
    /// XML-shape overload — avoids re-reading the file when the caller already has a
    /// parsed document. Pure: no I/O, no MSBuild evaluation.
    /// </summary>
    public static bool IsSdkStyleWithDefaultCompileItems(XDocument? document)
    {
        if (document?.Root is null)
        {
            return false;
        }

        var root = document.Root;

        // SDK-style detection. Three shapes in the wild:
        //   1. Attribute form: <Project Sdk="Microsoft.NET.Sdk">…</Project>    (most common)
        //   2. Element form:   <Project><Sdk Name="Microsoft.NET.Sdk"/>…</Project>
        //   3. Import form:    <Project><Import Sdk="…"/>…</Project>
        // Non-SDK legacy csprojs use <Project ToolsVersion=…> without Sdk attributes.
        var hasSdkAttribute = root.Attribute("Sdk") is not null;
        var hasSdkElement = root.Elements().Any(e => string.Equals(e.Name.LocalName, "Sdk", StringComparison.Ordinal));
        var hasSdkImport = root.Descendants().Any(e =>
            string.Equals(e.Name.LocalName, "Import", StringComparison.Ordinal) &&
            e.Attribute("Sdk") is not null);

        var isSdkStyle = hasSdkAttribute || hasSdkElement || hasSdkImport;
        if (!isSdkStyle)
        {
            return false;
        }

        // Default is true for SDK-style; only opted-out projects carry
        // <EnableDefaultCompileItems>false</EnableDefaultCompileItems> explicitly.
        // We intentionally only look at XML; if a user overrides the property via an
        // imported .props file they're taking responsibility for their build graph.
        foreach (var element in root.Descendants())
        {
            if (!string.Equals(element.Name.LocalName, "EnableDefaultCompileItems", StringComparison.Ordinal))
            {
                continue;
            }

            if (bool.TryParse(element.Value.Trim(), out var enabled) && !enabled)
            {
                return false;
            }
        }

        return true;
    }
}
