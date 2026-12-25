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
    /// <paramref name="nearest"/> when the raw file enables central package management itself, the one
    /// case in which the tools work on it wherever it is; else <see langword="null"/>.
    /// </summary>
    public static string? SelfEnabledFile(string? nearest) =>
        nearest is not null && MsBuildMetadataHelper.IsCentralPackageManagementEnabled(nearest) ? nearest : null;

    /// <summary>
    /// Whether the tools may open <paramref name="file"/>: it is <paramref name="exemptFile"/> (the
    /// nearest <c>Directory.Packages.props</c> the raw read already covers), or the sanctioned-root check
    /// allows it. Evaluation can name files anywhere on disk.
    /// </summary>
    public static async Task<bool> MayOpenAsync(
        SanctionedPathValidator validatePath,
        string workspaceId,
        string file,
        string? exemptFile,
        CancellationToken ct) =>
        IsSameFile(file, exemptFile)
        || await validatePath.TryResolveAllowedAsync(workspaceId, file, ct).ConfigureAwait(false) is not null;

    /// <summary>As <see cref="MayOpenAsync"/> for a write destination: throws the root-boundary refusal.</summary>
    public static async Task RequireMayOpenAsync(
        SanctionedPathValidator validatePath,
        string workspaceId,
        string file,
        string? exemptFile,
        CancellationToken ct)
    {
        if (!IsSameFile(file, exemptFile))
        {
            await validatePath(workspaceId, file, ct).ConfigureAwait(false);
        }
    }

    private static bool IsSameFile(string file, string? other) =>
        other is not null && FileSystemPath.Comparer.Equals(Path.GetFullPath(file), Path.GetFullPath(other));

    /// <summary>
    /// The one literal <c>PackageVersion</c> element for <paramref name="packageId"/> in an owner file
    /// these tools may edit, or <see langword="false"/> when the declaration is unsupported. Editable is a
    /// <c>.props</c>/<c>.targets</c> file the tools may open, outside the package folder, that declares the id exactly once with
    /// a literal <c>Include</c> or <c>Update</c>, and that sits under the loaded or an evaluated props
    /// directory, or is a directory-scoped file above an evaluated project.
    /// </summary>
    public async Task<bool> IsEditableAsync(
        SanctionedPathValidator validatePath,
        string workspaceId,
        string ownerPath,
        string packageId,
        string loadedPath,
        string? exemptFile,
        CancellationToken ct)
    {
        var owner = Path.GetFullPath(ownerPath);
        var extension = Path.GetExtension(owner);
        if (!extension.Equals(".props", StringComparison.OrdinalIgnoreCase) &&
            !extension.Equals(".targets", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (_projects.Any(project => !string.IsNullOrWhiteSpace(project.NuGetPackageRoot) &&
                FileSystemPath.IsStrictDescendant(project.NuGetPackageRoot, owner)))
        {
            return false;
        }

        var roots = _projects
            .Select(project => project.PropsPath)
            .Prepend(loadedPath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => Path.GetDirectoryName(Path.GetFullPath(path))!);
        var scopesAProject = IsDirectoryScoped(owner) && _projects.Any(project =>
            FileSystemPath.IsStrictDescendant(Path.GetDirectoryName(owner)!, project.ProjectFilePath));
        return (scopesAProject || roots.Any(root => FileSystemPath.IsStrictDescendant(root, owner)))
            && await MayOpenAsync(validatePath, workspaceId, owner, exemptFile, ct).ConfigureAwait(false)
            && File.Exists(owner)
            && LiteralDeclarations(XmlFileLoader.Load(owner), packageId).Count() == 1;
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

    /// <summary>Of <paramref name="anchorFiles"/>, one per directory that no other anchor's directory contains.</summary>
    public static IReadOnlyList<string> ScanAnchors(params string?[] anchorFiles)
    {
        var anchors = anchorFiles
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => Path.GetFullPath(path!))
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
