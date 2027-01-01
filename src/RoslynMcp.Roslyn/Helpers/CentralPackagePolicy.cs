using System.Collections.Immutable;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using RoslynMcp.Core.Models;
using RoslynMcp.Roslyn.Contracts;
using RoslynMcp.Roslyn.Services;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// The evaluated central package management policy of a set of projects: which of them manage
/// versions centrally, and which file authored each active <c>PackageVersion</c> item.
/// </summary>
internal sealed class CentralPackagePolicy
{
    private readonly ImmutableArray<ProjectEvaluation> _projects;

    private CentralPackagePolicy(ImmutableArray<ProjectEvaluation> projects, ImmutableArray<string> unevaluatedPaths)
    {
        _projects = projects;
        UnevaluatedPaths = unevaluatedPaths;
    }

    /// <summary>One evaluated project and target framework.</summary>
    internal sealed record ProjectEvaluation(
        string ProjectFilePath,
        bool IsCentral,
        string PropsPath,
        string NuGetPackageRoot,
        ImmutableArray<MsBuildMetadataHelper.EvaluatedBuildItem> PackageVersions);

    public ImmutableArray<ProjectEvaluation> Projects => _projects;

    public ImmutableArray<string> UnevaluatedPaths { get; }

    public bool AnyCentral => _projects.Any(project => project.IsCentral);

    public IEnumerable<string> UnevaluatedWarnings => UnevaluatedPaths.Select(path =>
        $"Project '{Path.GetFileNameWithoutExtension(path)}' could not be evaluated; central package ownership was not checked for it.");

    /// <summary>The evaluation context the workspace loaded <paramref name="project"/> with.</summary>
    public static MsBuildProjectContext ResolveContext(IWorkspaceManager workspace, string workspaceId, Project project) =>
        workspace.GetProjectEvaluationContext(workspaceId, project.Id)
        ?? MsBuildProjectContext.FromWorkspaceAndProject(
            MsBuildMetadataHelper.GetWorkspaceGlobalProperties(project.Solution.Workspace),
            project);

    public static CentralPackagePolicy Evaluate(
        IWorkspaceManager workspace,
        string workspaceId,
        IEnumerable<Project> projects,
        CancellationToken ct)
    {
        var evaluations = ImmutableArray.CreateBuilder<ProjectEvaluation>();
        var unevaluated = new SortedSet<string>(FileSystemPath.Comparer);
        MsBuildMetadataHelper.SharedEvaluation? shared = null;
        try
        {
            foreach (var project in projects)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(project.FilePath))
                {
                    continue;
                }

                var context = ResolveContext(workspace, workspaceId, project);
                shared ??= new MsBuildMetadataHelper.SharedEvaluation(context.WorkspaceGlobalProperties);
                try
                {
                    var metadata = shared.ReadMetadataWithGlobals(
                        project.FilePath,
                        new Dictionary<string, string>(context.EffectiveGlobalProperties, StringComparer.OrdinalIgnoreCase),
                        ["ManagePackageVersionsCentrally", "DirectoryPackagesPropsPath", "NuGetPackageRoot"]);
                    evaluations.Add(new ProjectEvaluation(
                        Path.GetFullPath(project.FilePath),
                        string.Equals(metadata.Properties["ManagePackageVersionsCentrally"], "true", StringComparison.OrdinalIgnoreCase),
                        metadata.Properties["DirectoryPackagesPropsPath"],
                        metadata.Properties["NuGetPackageRoot"],
                        metadata.PackageVersions));
                }
                catch (Exception ex) when (MsBuildMetadataHelper.IsExpectedEvaluationFailure(ex))
                {
                    unevaluated.Add(Path.GetFullPath(project.FilePath));
                }
            }
        }
        finally
        {
            shared?.Dispose();
        }

        return new CentralPackagePolicy(evaluations.ToImmutable(), [.. unevaluated]);
    }

    /// <summary>The distinct <c>DirectoryPackagesPropsPath</c> values of the centrally managed projects.</summary>
    public IReadOnlyList<string> CentralPropsPaths => DistinctPropsPaths(_projects.Where(project => project.IsCentral));

    /// <summary>
    /// The one props file of the centrally managed projects (<see langword="null"/> when it does not
    /// exist). Without exactly one: the one evaluated <c>DirectoryPackagesPropsPath</c> that exists, else
    /// the nearest <c>Directory.Packages.props</c> above <paramref name="loadedPath"/>.
    /// </summary>
    public string? BaseFile(string? loadedPath)
    {
        if (CentralPropsPaths is [var central])
        {
            return File.Exists(central) ? central : null;
        }

        var existing = DistinctPropsPaths(_projects).Where(File.Exists).ToArray();
        return existing.Length == 1 ? existing[0] : MsBuildMetadataHelper.FindDirectoryPackagesProps(loadedPath);
    }

    private static string[] DistinctPropsPaths(IEnumerable<ProjectEvaluation> projects) =>
        projects
            .Where(project => !string.IsNullOrWhiteSpace(project.PropsPath))
            .Select(project => Path.GetFullPath(project.PropsPath))
            .Distinct(FileSystemPath.Comparer)
            .Order(FileSystemPath.Comparer)
            .ToArray();

    /// <summary>The distinct files that authored an active item for <paramref name="packageId"/> in <paramref name="projects"/>.</summary>
    public static IReadOnlyList<string> Owners(IEnumerable<ProjectEvaluation> projects, string packageId) =>
        projects
            .Where(project => project.IsCentral)
            .SelectMany(project => project.PackageVersions)
            .Where(item => string.Equals(item.Include, packageId, StringComparison.OrdinalIgnoreCase))
            .Select(item => Path.GetFullPath(item.DefiningFile))
            .Distinct(FileSystemPath.Comparer)
            .Order(FileSystemPath.Comparer)
            .ToArray();

    /// <summary>
    /// The nearest <c>Directory.Packages.props</c> above <paramref name="loadedPath"/>, split by the
    /// configured-root check: <c>Readable</c> may be opened, <c>Skipped</c> must not be. Every raw read
    /// of that file starts here. Both are the path as found, so they compare with evaluated paths.
    /// </summary>
    public static async Task<(string? Readable, string? Skipped)> FindNearestAsync(
        SanctionedPathValidator validatePath,
        string workspaceId,
        string? loadedPath,
        CancellationToken ct)
    {
        var nearest = MsBuildMetadataHelper.FindDirectoryPackagesProps(loadedPath);
        if (nearest is null)
        {
            return (null, null);
        }

        return await validatePath.TryResolveAllowedAsync(workspaceId, nearest, ct).ConfigureAwait(false) is not null
            ? (nearest, null)
            : (null, nearest);
    }

    public static string NotRead(string path) => $"'{path}' is outside the configured roots and was not read.";

    /// <summary>
    /// Why these tools may not edit the declaration of <paramref name="packageId"/> in an owner file, or
    /// <see langword="null"/> when they may. Editable is a <c>.props</c>/<c>.targets</c> file inside the
    /// configured roots, outside the package folder, that declares the id exactly once with a literal
    /// <c>Include</c> or <c>Update</c>, and that sits under the loaded or an evaluated props directory,
    /// or is a directory-scoped file above an evaluated project.
    /// </summary>
    public async Task<string?> FindEditBlockerAsync(
        SanctionedPathValidator validatePath,
        string workspaceId,
        string ownerPath,
        string packageId,
        string loadedPath,
        CancellationToken ct)
    {
        var owner = Path.GetFullPath(ownerPath);
        var extension = Path.GetExtension(owner);
        if (!extension.Equals(".props", StringComparison.OrdinalIgnoreCase) &&
            !extension.Equals(".targets", StringComparison.OrdinalIgnoreCase))
        {
            return "it is not a .props or .targets file";
        }

        if (_projects.Any(project => !string.IsNullOrWhiteSpace(project.NuGetPackageRoot) &&
                FileSystemPath.IsStrictDescendant(project.NuGetPackageRoot, owner)))
        {
            return "it is inside the NuGet package folder";
        }

        if (await validatePath.TryResolveAllowedAsync(workspaceId, owner, ct).ConfigureAwait(false) is null)
        {
            return "it is outside the configured roots and was not read";
        }

        var roots = _projects
            .Select(project => project.PropsPath)
            .Prepend(loadedPath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => Path.GetDirectoryName(Path.GetFullPath(path))!);
        var scopesAProject = IsDirectoryScoped(owner) && _projects.Any(project =>
            FileSystemPath.IsStrictDescendant(Path.GetDirectoryName(owner)!, project.ProjectFilePath));
        if (!scopesAProject && !roots.Any(root => FileSystemPath.IsStrictDescendant(root, owner)))
        {
            return "it is outside the directories this tool edits";
        }

        if (!File.Exists(owner))
        {
            return "it does not exist";
        }

        return LiteralDeclarations(XmlFileLoader.Load(owner), packageId).Count() switch
        {
            1 => null,
            0 => "it declares the id with a property or list value, not a literal Include or Update",
            _ => "it declares the id more than once",
        };
    }

    public static IEnumerable<XElement> LiteralDeclarations(XDocument document, string packageId) =>
        document.Descendants("PackageVersion").Where(element =>
            string.Equals((string?)element.Attribute("Include"), packageId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals((string?)element.Attribute("Update"), packageId, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether scanning the directory of <paramref name="declaringFile"/> reaches every consumer: MSBuild
    /// scopes the file to that directory, and every evaluated project that takes it sits inside. A
    /// relocated file, or any other file, can be taken from anywhere.
    /// </summary>
    public bool IsConsumerReachKnown(string declaringFile)
    {
        var file = Path.GetFullPath(declaringFile);
        var directory = Path.GetDirectoryName(file)!;
        return IsDirectoryScoped(file) && _projects
            .Where(project =>
                (!string.IsNullOrWhiteSpace(project.PropsPath) &&
                    FileSystemPath.Comparer.Equals(Path.GetFullPath(project.PropsPath), file)) ||
                project.PackageVersions.Any(item => FileSystemPath.Comparer.Equals(Path.GetFullPath(item.DefiningFile), file)))
            .All(project => FileSystemPath.IsStrictDescendant(directory, project.ProjectFilePath));
    }

    private static bool IsDirectoryScoped(string declaringFile)
    {
        var name = Path.GetFileName(declaringFile);
        return name.Equals("Directory.Packages.props", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Directory.Build.props", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// What a consumer search covered. <c>Anchors</c> are the files whose directories were searched;
    /// <c>Complete</c> is false when a candidate was rejected by the configured-root check, and
    /// <c>SkippedLinks</c> when a link under a searched directory was. <c>Unsearched</c> lists the
    /// files and directories under a searched directory that could not be read.
    /// </summary>
    internal sealed record ConsumerScan(
        IReadOnlyList<string> Consumers,
        IReadOnlyList<string> Anchors,
        bool Complete,
        bool SkippedLinks,
        IReadOnlyList<string> Unsearched)
    {
        public const string SkippedLinksWarning =
            "Some files or directories reached while searching for consumers are outside the configured roots and were not read.";

        public string UnsearchedWarning =>
            "Some files or directories could not be read while searching for consumers and were not checked: " +
            $"{string.Join(", ", Unsearched)}.";

        public string SearchedDirectories => string.Join(", ", Anchors.Select(Path.GetDirectoryName));
    }

    /// <summary>
    /// Searches for consumers of <paramref name="packageId"/> under the directories of
    /// <paramref name="candidates"/>. A candidate is searched only when both the file and its directory
    /// pass the configured-root check: a file link can resolve inside the roots from a directory outside.
    /// </summary>
    public static async Task<ConsumerScan> ScanConsumersAsync(
        SanctionedPathValidator validatePath,
        string workspaceId,
        string packageId,
        IReadOnlyList<string> candidates,
        IEnumerable<string?> excludedFilePaths,
        CancellationToken ct)
    {
        async Task<bool> MayOpenAsync(string path) =>
            await validatePath.TryResolveAllowedAsync(workspaceId, path, ct).ConfigureAwait(false) is not null;

        var openable = new List<string>();
        foreach (var candidate in candidates.Select(Path.GetFullPath))
        {
            if (await MayOpenAsync(candidate).ConfigureAwait(false) &&
                await MayOpenAsync(Path.GetDirectoryName(candidate)!).ConfigureAwait(false))
            {
                openable.Add(candidate);
            }
        }

        // Filtered before this step, so a rejected outer directory cannot absorb the inner ones.
        var anchors = OutermostByDirectory(openable);
        var consumers = new SortedSet<string>(FileSystemPath.Comparer);
        var skippedLinks = false;
        var unsearched = new SortedSet<string>(FileSystemPath.Comparer);
        foreach (var anchor in anchors)
        {
            var found = await CentralPackageConsumerScanner.FindConsumersAsync(
                anchor, packageId, MayOpenAsync, excludedFilePaths, ct).ConfigureAwait(false);
            consumers.UnionWith(found.Consumers);
            skippedLinks |= found.SkippedLinks;
            unsearched.UnionWith(found.Unsearched);
        }

        return new ConsumerScan(
            [.. consumers], anchors, openable.Count == candidates.Count, skippedLinks, [.. unsearched]);
    }

    /// <summary>Of <paramref name="anchorFiles"/>, one per directory that no other anchor's directory contains.</summary>
    private static IReadOnlyList<string> OutermostByDirectory(IReadOnlyList<string> anchorFiles)
    {
        var anchors = anchorFiles
            .DistinctBy(path => Path.GetDirectoryName(path)!, FileSystemPath.Comparer)
            .ToArray();
        return anchors
            .Where(anchor => !anchors.Any(other =>
                FileSystemPath.IsStrictDescendant(Path.GetDirectoryName(other)!, Path.GetDirectoryName(anchor)!)))
            .ToArray();
    }

    /// <summary>The Roslyn projects (one per target framework) loaded from the given project files.</summary>
    public static IEnumerable<Project> RoslynProjects(IWorkspaceManager workspace, string workspaceId, ProjectStatusDto? only = null) =>
        workspace.GetCurrentSolution(workspaceId).Projects.Where(project =>
            only is null || FileSystemPath.Comparer.Equals(project.FilePath, only.FilePath));
}
