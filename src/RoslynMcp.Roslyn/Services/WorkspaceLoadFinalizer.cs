using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.Extensions.Logging;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Contracts;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Roslyn.Services;

/// <summary>
/// The read-side state a freshly opened workspace is published with: per-project status, the
/// physical document-path index, per-project MSBuild evaluation contexts, and the restore/build readiness flags.
/// </summary>
internal sealed record WorkspaceLoadProjection(
    ImmutableArray<ProjectStatusDto> ProjectStatuses,
    ImmutableHashSet<string> DocumentPaths,
    ImmutableDictionary<ProjectId, MsBuildProjectContext> ProjectContexts,
    bool RestoreRequired,
    bool BuildRequired);

/// <summary>
/// Post-open finalization of a loaded workspace: refuses link-bearing project/document paths,
/// then projects the opened solution
/// into the status, document-path-index and readiness state the manager publishes on the session.
/// Extracted from <see cref="WorkspaceManager"/>'s <c>LoadIntoSessionAsync</c>.
/// <para>
/// Pure with respect to the session: it reads the workspace and diagnostics it is handed and
/// returns a value, never touching <c>WorkspaceSession</c>. The manager keeps the load lock, the
/// cache write and the atomic old/new swap, so a throw here leaves the prior session untouched
/// and the manager disposes the new workspace on its failure path.
/// </para>
/// </summary>
/// <remarks>
/// Not sealed so a failure-path test double can derive and override the virtual surface,
/// mirroring <see cref="WorkspaceSessionLoader"/> and <see cref="RestoreStalenessDetector"/>.
/// </remarks>
internal class WorkspaceLoadFinalizer(RestoreStalenessDetector restoreStalenessDetector)
{
    /// <summary>
    /// Validates the opened workspace's paths are physical, then builds its published projection.
    /// Validation runs first so a link-bearing workspace is refused before any projection work.
    /// </summary>
    /// <exception cref="InvalidOperationException">A project or in-project document path has a filesystem-link component.</exception>
    public virtual WorkspaceLoadProjection BuildLoadProjection(
        MSBuildWorkspace workspace,
        ConcurrentQueue<DiagnosticDto> diagnostics,
        ILogger logger)
    {
        var solution = workspace.CurrentSolution;
        EnsureWorkspacePathsArePhysical(solution);

        using var evaluation = new MsBuildMetadataHelper.SharedEvaluation(workspace.Properties);
        return BuildLoadProjection(workspace, diagnostics, logger, evaluation);
    }

    internal WorkspaceLoadProjection BuildLoadProjection(
        MSBuildWorkspace workspace,
        ConcurrentQueue<DiagnosticDto> diagnostics,
        ILogger logger,
        MsBuildMetadataHelper.SharedEvaluation evaluation)
    {
        RestoreEmbedInteropTypes(workspace, logger, evaluation);
        var solution = workspace.CurrentSolution;
        var projectStatuses = BuildProjectStatuses(solution, logger, evaluation);
        var documentPaths = BuildDocumentPathIndex(solution);
        var projectContexts = BuildProjectContexts(workspace, solution);
        var restoreRequired = restoreStalenessDetector.DetectRestoreRequired(projectStatuses, workspace.Properties, logger, evaluation) ||
                              WorkspaceDiagnosticClassifier.HasRestoreRequired(diagnostics);
        // restore-required-vs-build-conflation: an unresolved-analyzer warning is a missing
        // BUILD output, distinct from a missing NuGet package. Track it separately so the
        // summary hint, readiness verdict, and autoRestore gate route to `dotnet build`
        // rather than a no-op `dotnet restore`.
        var buildRequired = WorkspaceDiagnosticClassifier.HasBuildRequired(diagnostics);

        return new WorkspaceLoadProjection(projectStatuses, documentPaths, projectContexts, restoreRequired, buildRequired);
    }

    private static readonly Action<Workspace, ProjectId, ProjectReference>? s_removeProjectReferenceInMemory =
        CreateProjectReferenceMutator("OnProjectReferenceRemoved");

    private static readonly Action<Workspace, ProjectId, ProjectReference>? s_addProjectReferenceInMemory =
        CreateProjectReferenceMutator("OnProjectReferenceAdded");

    private static Action<Workspace, ProjectId, ProjectReference>? CreateProjectReferenceMutator(string name) =>
        typeof(Workspace)
            .GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic, binder: null,
                [typeof(ProjectId), typeof(ProjectReference)], modifiers: null)
            ?.CreateDelegate<Action<Workspace, ProjectId, ProjectReference>>();

    /// <summary>
    /// The protected <see cref="Workspace"/> mutators that change a project reference in memory,
    /// without writing the project file. Throws when the loaded Roslyn assembly lacks them.
    /// </summary>
    internal static (Action<Workspace, ProjectId, ProjectReference> Remove,
        Action<Workspace, ProjectId, ProjectReference> Add) GetInMemoryProjectReferenceMutators() =>
        s_removeProjectReferenceInMemory is { } remove && s_addProjectReferenceInMemory is { } add
            ? (remove, add)
            : throw InvalidOperationErrors.Internal(
                "Workspace.OnProjectReferenceRemoved/Added(ProjectId, ProjectReference) is unavailable on the loaded Microsoft.CodeAnalysis.Workspaces assembly.");

    /// <summary>
    /// MSBuildWorkspace builds project references without <c>EmbedInteropTypes</c>. Restores the
    /// evaluated value in memory; <see cref="Workspace.TryApplyChanges(Solution)"/> would rewrite project files.
    /// </summary>
    private static void RestoreEmbedInteropTypes(
        MSBuildWorkspace workspace,
        ILogger logger,
        MsBuildMetadataHelper.SharedEvaluation evaluation)
    {
        var (removeReference, addReference) = GetInMemoryProjectReferenceMutators();
        var solution = workspace.CurrentSolution;
        foreach (var project in solution.Projects)
        {
            var references = project.ProjectReferences.ToArray();
            if (references.Length == 0 || !File.Exists(project.FilePath)) continue;

            var embedded = ReadEmbeddedReferencePaths(workspace, project, logger, evaluation);
            var corrected = references.Select(reference =>
                !reference.EmbedInteropTypes
                && solution.GetProject(reference.ProjectId)?.FilePath is { } target
                && embedded.Contains(Path.GetFullPath(target))
                    ? new ProjectReference(reference.ProjectId, reference.Aliases, embedInteropTypes: true)
                    : reference).ToArray();
            if (corrected.SequenceEqual(references)) continue;

            // Re-add every reference so the corrected ones keep their position.
            foreach (var reference in references)
                removeReference(workspace, project.Id, reference);
            foreach (var reference in corrected)
                addReference(workspace, project.Id, reference);
        }
    }

    private static HashSet<string> ReadEmbeddedReferencePaths(
        MSBuildWorkspace workspace,
        Project project,
        ILogger logger,
        MsBuildMetadataHelper.SharedEvaluation evaluation)
    {
        try
        {
            var metadata = ProjectMetadataParser.ReadEvaluatedEntry(workspace.Properties, project, evaluation);
            return metadata.ProjectReferences
                .Where(item => item.ReferenceOutputAssembly && item.EmbedInteropTypes)
                .Select(item => item.FullPath)
                .ToHashSet(FileSystemPath.Comparer);
        }
        catch (Exception ex) when (MsBuildMetadataHelper.IsExpectedEvaluationFailure(ex))
        {
            logger.LogWarning(ex,
                "Could not evaluate project references of '{ProjectName}'; EmbedInteropTypes is left unset.",
                project.Name);
            return new HashSet<string>(FileSystemPath.Comparer);
        }
    }

    private static ImmutableDictionary<ProjectId, MsBuildProjectContext> BuildProjectContexts(
        MSBuildWorkspace workspace,
        Solution solution)
    {
        var workspaceGlobals = MsBuildMetadataHelper.GetWorkspaceGlobalProperties(workspace);
        var builder = ImmutableDictionary.CreateBuilder<ProjectId, MsBuildProjectContext>();
        foreach (var project in solution.Projects)
        {
            builder[project.Id] = MsBuildProjectContext.FromWorkspaceAndProject(workspaceGlobals, project);
        }

        return builder.ToImmutable();
    }

    /// <summary>
    /// Physical document-path index shared by load finalization and
    /// <see cref="WorkspaceManager.TryApplyChanges"/>, so both publish the same identity.
    /// </summary>
    internal static ImmutableHashSet<string> BuildDocumentPathIndex(Solution solution) =>
        solution.Projects
            .SelectMany(project => project.Documents)
            .Select(document => document.FilePath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => PhysicalPathResolver.Resolve(path!))
            .ToImmutableHashSet(FileSystemPath.Comparer);

    private static void EnsureWorkspacePathsArePhysical(Solution solution)
    {
        foreach (var project in solution.Projects)
        {
            WorkspacePhysicalPathGuard.EnsurePhysicalPath(project.FilePath);
            var projectDirectory = Path.GetDirectoryName(project.FilePath);
            foreach (var document in project.Documents
                         .Concat<TextDocument>(project.AdditionalDocuments)
                         .Concat(project.AnalyzerConfigDocuments))
            {
                if (string.IsNullOrWhiteSpace(document.FilePath)) continue;

                var physicalPath = PhysicalPathResolver.Resolve(document.FilePath);
                // MSBuild imports some source documents from outside the project (for example,
                // SDK files in the NuGet cache). Those paths are read-only in this workspace:
                // TryApplyChanges rejects edits to any document whose path is not physical.
                if (IsPathUnderDirectory(physicalPath, projectDirectory))
                {
                    WorkspacePhysicalPathGuard.EnsurePhysicalPath(document.FilePath, physicalPath);
                }
            }
        }
    }

    private static bool IsPathUnderDirectory(string path, string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return false;
        var prefix = directory.EndsWith(Path.DirectorySeparatorChar)
            ? directory
            : directory + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, FileSystemPath.Comparison);
    }

    private static ImmutableArray<ProjectStatusDto> BuildProjectStatuses(
        Solution solution,
        ILogger logger,
        MsBuildMetadataHelper.SharedEvaluation evaluation)
    {
        return solution.Projects.Select(project =>
        {
            var projectDoc = ProjectMetadataParser.LoadProjectDocument(project.FilePath, logger);
            return new ProjectStatusDto(
                // project-graph-missing-metadata-fields: never emit an empty Name / FilePath
                // into the status DTO. ResolveProjectName falls back through AssemblyName →
                // filename stem → "unknown"; ResolveProjectPath falls back to "unknown".
                Name: ProjectMetadataParser.ResolveProjectName(project),
                FilePath: ProjectMetadataParser.ResolveProjectPath(project),
                DocumentCount: project.Documents.Count(),
                ProjectReferences: project.ProjectReferences
                    .Select(reference =>
                    {
                        var referenced = solution.GetProject(reference.ProjectId);
                        return referenced is null
                            ? "unknown"
                            : ProjectMetadataParser.ResolveProjectName(referenced);
                    })
                    .ToList(),
                TargetFrameworks: ProjectMetadataParser.GetTargetFrameworks(project, projectDoc, logger, evaluation),
                IsTestProject: ProjectMetadataParser.EvaluateIsTestProject(project, projectDoc, evaluation, logger),
                AssemblyName: ProjectMetadataParser.GetAssemblyName(project),
                OutputType: ProjectMetadataParser.GetOutputType(project, projectDoc, logger, evaluation));
        }).ToImmutableArray();
    }
}
