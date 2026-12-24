using Microsoft.CodeAnalysis;
using RoslynMcp.Roslyn.Services;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// A loaded workspace carries MSBuild's transitive project references as direct ones; a reference a preview adds does
/// not. This builds the solution a preview gate compiles: the pending one plus the project references MSBuild would
/// supply after the added ones are written. Nothing from it is stored or written to a project file.
/// </summary>
internal static class TransitiveReferenceProjection
{
    /// <summary>
    /// Returns <paramref name="pending"/> with the transitive references MSBuild would supply to every project that
    /// gains a reference, and to every project that depends on one. Only an SDK-style project receives any.
    /// </summary>
    public static Solution Apply(Solution baseline, Solution pending, CancellationToken ct)
    {
        var added = pending.GetChanges(baseline).GetProjectChanges()
            .SelectMany(change => change.GetAddedProjectReferences()
                .Select(reference => (From: change.ProjectId, To: reference.ProjectId)))
            .ToHashSet();
        if (added.Count == 0)
            return pending;

        var graph = baseline.GetProjectDependencyGraph();
        var recipients = added.Select(edge => edge.From)
            .SelectMany(from => graph.GetProjectsThatTransitivelyDependOnThisProject(from).Prepend(from))
            .Distinct();

        var globalProperties = MsBuildMetadataHelper.GetWorkspaceGlobalProperties(baseline.Workspace);
        using var evaluation = new MsBuildMetadataHelper.SharedEvaluation(globalProperties);
        var declarations = new Dictionary<ProjectId, Declarations?>();
        Declarations? Declared(Project project)
        {
            if (!declarations.TryGetValue(project.Id, out var declared))
                declarations[project.Id] = declared = Evaluate(project, globalProperties, evaluation);
            return declared;
        }

        var verification = pending;
        foreach (var recipientId in recipients)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var dependencyId in VisiblePastDirectReferences(pending.GetProject(recipientId)!, added, Declared))
            {
                var recipient = verification.GetProject(recipientId)!;
                var dependency = verification.GetProject(dependencyId)!;
                if (MovedTypeProjectionGate.ReferencedHead(recipient, dependency) is null &&
                    !ProjectGraphHelpers.WouldCreateProjectReferenceCycle(recipient, dependency))
                {
                    verification = verification.AddProjectReference(recipientId, new ProjectReference(dependencyId));
                }
            }
        }

        return verification;
    }

    /// <summary>The heads <paramref name="recipient"/> sees through its direct references, as the build resolves them.</summary>
    private static List<ProjectId> VisiblePastDirectReferences(
        Project recipient,
        HashSet<(ProjectId From, ProjectId To)> added,
        Func<Project, Declarations?> declared)
    {
        var own = declared(recipient);
        if (own is not { ReceivesTransitiveReferences: true })
            return [];

        var solution = recipient.Solution;
        var pending = new Queue<Project>();
        foreach (var reference in recipient.ProjectReferences)
        {
            // The recipient's own PrivateAssets only hides the reference from its dependents.
            if (solution.GetProject(reference.ProjectId) is { } direct &&
                (own.Of(direct) is not { Count: > 0 } items || items.Any(item => IncludesCompileAsset(item))))
            {
                pending.Enqueue(direct);
            }
        }

        var visible = new List<ProjectId>();
        var expanded = new HashSet<ProjectId>();
        while (pending.TryDequeue(out var project))
        {
            if (!expanded.Add(project.Id) || declared(project) is not { } declarations)
                continue;

            foreach (var reference in project.ProjectReferences)
            {
                if (solution.GetProject(reference.ProjectId) is not { } target)
                    continue;

                // A declaration governs; a reference the preview adds where there is none is written plain.
                var flows = declarations.Of(target) is { Count: > 0 } items
                    ? items.Any(item => IncludesCompileAsset(item) && !NamesCompile(item.PrivateAssets))
                    : added.Contains((project.Id, target.Id));
                if (!flows || SameFile(target, recipient))
                    continue;

                var head = HeadFor(recipient, target);
                visible.Add(head.Id);
                pending.Enqueue(head);
            }
        }

        return visible;
    }

    private static Project HeadFor(Project recipient, Project target)
    {
        var solution = recipient.Solution;
        if (MovedTypeProjectionGate.ReferencedHead(recipient, target) is { } referenced)
            return solution.GetProject(referenced)!;

        return solution.Projects.Any(other => other.Id != target.Id && SameFile(other, target))
            ? solution.GetProject(CrossProjectRefactoringService.CompatibleHead(recipient, target))!
            : target;
    }

    private static bool SameFile(Project left, Project right) => CrossProjectRefactoringService.SameProjectFile(left, right);

    private static bool IncludesCompileAsset(MsBuildMetadataHelper.EvaluatedProjectReference item) =>
        (string.IsNullOrWhiteSpace(item.IncludeAssets) || NamesCompile(item.IncludeAssets)) &&
        !NamesCompile(item.ExcludeAssets);

    private static bool NamesCompile(string assets) =>
        assets.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Any(asset =>
            asset.Equals("all", StringComparison.OrdinalIgnoreCase) ||
            asset.Equals("compile", StringComparison.OrdinalIgnoreCase));

    /// <summary>Null when the project cannot be evaluated: nothing is then added through it.</summary>
    private static Declarations? Evaluate(
        Project project,
        IReadOnlyDictionary<string, string> globalProperties,
        MsBuildMetadataHelper.SharedEvaluation evaluation)
    {
        if (project.FilePath is not { } path || !File.Exists(path))
            return null;

        const string Sdk = "UsingMicrosoftNETSdk";
        const string Disable = "DisableTransitiveProjectReferences";
        try
        {
            var metadata = CrossProjectRefactoringService.TargetFrameworkOf(project) is { } framework
                ? MsBuildMetadataHelper.EvaluateProjectMetadataForTargetFramework(
                    path, globalProperties, framework, evaluation, Sdk, Disable)
                : MsBuildMetadataHelper.EvaluateProjectMetadata(path, globalProperties, evaluation, Sdk, Disable);

            // An item that references no output assembly gives nobody a compile reference, so it declares nothing here.
            return new Declarations(
                metadata.ProjectReferences.Where(item => item.ReferenceOutputAssembly)
                    .ToLookup(item => item.FullPath, FileSystemPath.Comparer),
                IsTrue(metadata.Properties[Sdk]) && !IsTrue(metadata.Properties[Disable]));
        }
        catch (Exception ex) when (MsBuildMetadataHelper.IsExpectedEvaluationFailure(ex))
        {
            return null;
        }
    }

    private static bool IsTrue(string value) => string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    private sealed record Declarations(
        ILookup<string, MsBuildMetadataHelper.EvaluatedProjectReference> References,
        bool ReceivesTransitiveReferences)
    {
        public IReadOnlyCollection<MsBuildMetadataHelper.EvaluatedProjectReference> Of(Project target) =>
            target.FilePath is { } path ? References[path].ToArray() : [];
    }
}
