using System.Xml.Linq;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Roslyn.Services;

public sealed class PackageMigrationOrchestrator : IPackageMigrationOrchestrator
{
    private readonly IWorkspaceManager _workspace;
    private readonly ICompositePreviewStore _compositePreviewStore;
    private readonly SanctionedPathValidator _validatePath;

    public PackageMigrationOrchestrator(
        IWorkspaceManager workspace,
        ICompositePreviewStore compositePreviewStore,
        SanctionedPathValidator validatePath)
    {
        _workspace = workspace;
        _compositePreviewStore = compositePreviewStore;
        _validatePath = validatePath;
    }

    public async Task<RefactoringPreviewDto> PreviewMigratePackageAsync(
        string workspaceId,
        string oldPackageId,
        string newPackageId,
        string newVersion,
        CancellationToken ct)
    {
        var status = await _workspace.GetStatusAsync(workspaceId, ct).ConfigureAwait(false);
        var workspaceVersion = _workspace.GetCurrentVersion(workspaceId);
        var (nearest, skippedNearest) = await CentralPackagePolicy.FindNearestAsync(
            _validatePath, workspaceId, status.LoadedPath, ct).ConfigureAwait(false);
        var nearestIsCentral = nearest is not null && MsBuildMetadataHelper.IsCentralPackageManagementEnabled(nearest);
        var edits = new List<CompositeSolutionMutationPlanner.FileEdit>();
        var warnings = new List<string>();

        var referencing = new List<(string FilePath, string Name)>();
        foreach (var project in status.Projects.DistinctBy(project => project.FilePath, FileSystemPath.Comparer))
        {
            if (!string.IsNullOrWhiteSpace(project.FilePath) && File.Exists(project.FilePath) &&
                await ReferencesAsync(project.FilePath, oldPackageId, ct).ConfigureAwait(false))
            {
                referencing.Add((Path.GetFullPath(project.FilePath), project.Name));
            }
        }

        // migrate-package-preview-no-op-silent-mutation: nothing is evaluated or edited unless a project
        // references oldPackageId; a central edit alone would silently mutate the manifest.
        if (referencing.Count > 0)
        {
            var policy = CentralPackagePolicy.Evaluate(
                _workspace, workspaceId, CentralPackagePolicy.RoslynProjects(_workspace, workspaceId), ct);
            warnings.AddRange(policy.UnevaluatedWarnings);

            var editedCentral = new HashSet<string>(FileSystemPath.Comparer);
            foreach (var (filePath, name) in referencing)
            {
                var evaluations = policy.Projects
                    .Where(evaluation => FileSystemPath.Comparer.Equals(evaluation.ProjectFilePath, filePath))
                    .ToArray();
                var isCentral = evaluations.Any(evaluation => evaluation.IsCentral);
                if (!isCentral && (evaluations.Length == 0 || policy.UnevaluatedPaths.Contains(filePath, FileSystemPath.Comparer)))
                {
                    // Only the authored nearest file could answer for this project.
                    if (skippedNearest is not null)
                    {
                        throw new PublicInvalidOperationException(
                            $"{CentralPackagePolicy.NotRead(skippedNearest)} Whether every referencing project manages " +
                            "package versions centrally could not be determined. Edit the package references directly.");
                    }

                    isCentral = nearestIsCentral;
                }

                var editCount = edits.Count;
                await BuildPackageReferenceEditAsync(
                    filePath, name, oldPackageId, newPackageId, newVersion, isCentral, edits, warnings, ct).ConfigureAwait(false);
                if (isCentral && edits.Count > editCount)
                {
                    editedCentral.Add(filePath);
                }
            }

            if (editedCentral.Count > 0)
            {
                await BuildCentralVersionEditsAsync(
                    workspaceId, policy, editedCentral, status, nearest, oldPackageId, newPackageId, newVersion,
                    edits, warnings, ct).ConfigureAwait(false);
            }
        }

        if (edits.Count == 0)
        {
            throw new InvalidOperationException($"No project references to '{oldPackageId}' were found in the loaded workspace.");
        }

        var description = $"Migrate package '{oldPackageId}' to '{newPackageId}'";
        // Refuses, before a token exists, a diff that cannot show every write.
        var changes = CompositeSolutionMutationPlanner.RenderReview(edits, ct);
        var token = _compositePreviewStore.Store(workspaceId, workspaceVersion, description, edits.Select(edit => edit.Mutation).ToArray());
        return new RefactoringPreviewDto(token, description, changes, warnings.Count == 0 ? null : warnings);
    }

    private static async Task BuildPackageReferenceEditAsync(
        string projectFilePath,
        string projectName,
        string oldPackageId,
        string newPackageId,
        string newVersion,
        bool usesCentralPackageManagement,
        List<CompositeSolutionMutationPlanner.FileEdit> edits,
        List<string> warnings,
        CancellationToken ct)
    {
        var originalContent = await File.ReadAllTextAsync(projectFilePath, ct).ConfigureAwait(false);
        var document = XDocument.Parse(originalContent, LoadOptions.PreserveWhitespace);
        var packageReferences = document.Descendants("PackageReference")
            .Where(element => string.Equals((string?)element.Attribute("Include"), oldPackageId, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (packageReferences.Length == 0)
        {
            return;
        }

        // migrate-package-preview-misses-analyzer-only-references: capture asset-isolation
        // metadata from the FIRST matching PackageReference (e.g. PrivateAssets, IncludeAssets,
        // ExcludeAssets, VersionOverride — both child-element and attribute-form) so the
        // replacement carries the same constraints. Pre-fix, an analyzer-only reference carrying
        // `<PrivateAssets>all</PrivateAssets>` + `<IncludeAssets>analyzers; build</IncludeAssets>`
        // was rewritten as a bare runtime dependency, silently dropping asset isolation.
        var firstReference = packageReferences[0];
        var preservedAttributes = firstReference.Attributes()
            .Where(attr => !string.Equals(attr.Name.LocalName, "Include", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(attr.Name.LocalName, "Version", StringComparison.OrdinalIgnoreCase))
            .Select(attr => new XAttribute(attr))
            .ToArray();
        var preservedChildElements = firstReference.Elements()
            .Select(child => new XElement(child))
            .ToArray();
        var hasVersionOverrideChild = preservedChildElements.Any(child =>
            string.Equals(child.Name.LocalName, "VersionOverride", StringComparison.OrdinalIgnoreCase));

        foreach (var packageReference in packageReferences)
        {
            OrchestrationMsBuildXml.RemoveElementCleanly(packageReference);
        }

        if (document.Descendants("PackageReference").Any(element =>
                string.Equals((string?)element.Attribute("Include"), newPackageId, StringComparison.OrdinalIgnoreCase)))
        {
            warnings.Add($"Project '{projectName}' already referenced '{newPackageId}'. Removed '{oldPackageId}' only.");
        }
        else
        {
            var replacement = new XElement("PackageReference", new XAttribute("Include", newPackageId));
            // Non-CPM path adds Version directly; CPM path leaves the version to Directory.Packages.props.
            // VersionOverride (CPM-only) is preserved as a child element below; do not add bare Version
            // when the original carried VersionOverride so callers do not get conflicting versions.
            if (!usesCentralPackageManagement && !hasVersionOverrideChild)
            {
                replacement.Add(new XAttribute("Version", newVersion));
            }

            foreach (var attribute in preservedAttributes)
            {
                replacement.Add(attribute);
            }
            foreach (var child in preservedChildElements)
            {
                replacement.Add(child);
            }

            var itemGroup = OrchestrationMsBuildXml.GetOrCreateItemGroup(document, "PackageReference");
            OrchestrationMsBuildXml.AddChildElementPreservingIndentation(itemGroup, replacement);
        }

        var updatedContent = OrchestrationMsBuildXml.FormatProjectXml(document, originalContent);
        if (!string.Equals(originalContent, updatedContent, StringComparison.Ordinal))
        {
            edits.Add(new(new(projectFilePath, updatedContent, CompositeFileMutationMode.Edit), originalContent));
        }
    }

    private static async Task<bool> ReferencesAsync(string projectFilePath, string packageId, CancellationToken ct)
    {
        var content = await File.ReadAllTextAsync(projectFilePath, ct).ConfigureAwait(false);
        return XDocument.Parse(content).Descendants("PackageReference").Any(element =>
            string.Equals((string?)element.Attribute("Include"), packageId, StringComparison.OrdinalIgnoreCase));
    }

    private async Task BuildCentralVersionEditsAsync(
        string workspaceId,
        CentralPackagePolicy policy,
        IReadOnlySet<string> editedProjects,
        WorkspaceStatusDto status,
        string? nearest,
        string oldPackageId,
        string newPackageId,
        string newVersion,
        List<CompositeSolutionMutationPlanner.FileEdit> edits,
        List<string> warnings,
        CancellationToken ct)
    {
        var loadedPath = status.LoadedPath!;
        var targets = policy.Projects
            .Where(evaluation => evaluation.IsCentral && editedProjects.Contains(evaluation.ProjectFilePath))
            .ToArray();
        var documents = new Dictionary<string, (string Original, XDocument Document)>(FileSystemPath.Comparer);

        async Task<XDocument> OpenAsync(string path)
        {
            if (!documents.TryGetValue(path, out var entry))
            {
                var content = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
                documents[path] = entry = (content, XDocument.Parse(content, LoadOptions.PreserveWhitespace));
            }

            return entry.Document;
        }

        // With no edited project evaluated, only the authored nearest file is known.
        var basePath = targets.Length == 0 ? nearest : policy.BaseFile(loadedPath);
        var newTarget = targets.Length == 0
            ? nearest!
            : await ResolveNewVersionTargetAsync().ConfigureAwait(false);

        var oldOwners = CentralPackagePolicy.Owners(targets, oldPackageId);
        var oldDeclaringFile = oldOwners.Count == 1 ? oldOwners[0] : basePath;
        var removable = oldOwners.Count == 0 ||
            (oldOwners.Count == 1 && await IsEditableAsync(oldOwners[0], oldPackageId).ConfigureAwait(false));
        if (oldOwners.Count == 0 && basePath is not null &&
            await _validatePath.TryResolveAllowedAsync(workspaceId, basePath, ct).ConfigureAwait(false) is null)
        {
            oldDeclaringFile = null;
            warnings.Add($"Kept central PackageVersion '{oldPackageId}': {CentralPackagePolicy.NotRead(basePath)}");
        }

        if (!removable)
        {
            warnings.Add(
                $"Kept central PackageVersion '{oldPackageId}': its declaration in {string.Join(", ", oldOwners)} " +
                "cannot be removed safely. Remove it manually once no project references it.");
        }
        else if (oldDeclaringFile is not null)
        {
            // migrate-package-removes-shared-central-version: projects outside the loaded workspace
            // were not rewritten, so they still reference oldPackageId and rely on its central
            // PackageVersion. Keep that entry when any such consumer exists (removing it breaks their
            // restore with NU1010) and tell the operator which files still need migrating.
            var scan = await CentralPackagePolicy.ScanConsumersAsync(
                _validatePath, workspaceId, oldPackageId,
                new[] { loadedPath, basePath, oldDeclaringFile }.OfType<string>().ToArray(),
                status.Projects.Select(project => project.FilePath), ct).ConfigureAwait(false);
            if (scan.SkippedLinks)
            {
                warnings.Add(CentralPackagePolicy.ConsumerScan.SkippedLinksWarning);
            }

            if (scan.Consumers.Count > 0)
            {
                warnings.Add(
                    $"Kept central PackageVersion '{oldPackageId}' in '{oldDeclaringFile}' because it is still referenced by " +
                    $"file(s) outside the loaded workspace: {string.Join(", ", scan.Consumers)}. " +
                    "Migrate those files, then remove the old central version.");
            }
            else if (!scan.Complete || scan.SkippedLinks || !policy.IsConsumerReachKnown(basePath ?? oldDeclaringFile))
            {
                warnings.Add($"Kept central PackageVersion '{oldPackageId}' in '{oldDeclaringFile}': " + (scan.Anchors.Count == 0
                    ? "consumers were not searched: no search directory is inside the configured roots."
                    : $"consumers were searched only under {scan.SearchedDirectories}; projects elsewhere may still reference it."));
            }
            else
            {
                var document = await OpenAsync(oldDeclaringFile).ConfigureAwait(false);
                var element = document.Descendants("PackageVersion").FirstOrDefault(candidate =>
                    string.Equals((string?)candidate.Attribute("Include"), oldPackageId, StringComparison.OrdinalIgnoreCase));
                if (element is not null)
                {
                    OrchestrationMsBuildXml.RemoveElementCleanly(element);
                }
            }
        }

        UpsertCentralPackageVersion(await OpenAsync(newTarget).ConfigureAwait(false), newPackageId, newVersion);

        foreach (var (path, (original, document)) in documents)
        {
            var updated = OrchestrationMsBuildXml.FormatProjectXml(document, original);
            if (!string.Equals(original, updated, StringComparison.Ordinal))
            {
                edits.Add(new(new(path, updated, CompositeFileMutationMode.Edit), original));
            }
        }

        // The one file whose declaration of newPackageId every edited central project will see.
        async Task<string> ResolveNewVersionTargetAsync()
        {
            var newOwners = CentralPackagePolicy.Owners(targets, newPackageId);
            if (newOwners.Count > 0)
            {
                if (await IsSoleEditableOwnerAsync(newOwners, newPackageId).ConfigureAwait(false))
                {
                    var document = await OpenAsync(newOwners[0]).ConfigureAwait(false);
                    var authored = (string?)CentralPackagePolicy.LiteralDeclarations(document, newPackageId).Single().Attribute("Version");
                    // Setting Version there changes nothing when another declaration or a property decides it.
                    if (targets.SelectMany(target => target.PackageVersions)
                        .Where(item => string.Equals(item.Include, newPackageId, StringComparison.OrdinalIgnoreCase))
                        .All(item => string.Equals(item.Version, authored, StringComparison.Ordinal)))
                    {
                        return newOwners[0];
                    }
                }

                throw UnsafeNewVersion();
            }

            var oldOwners = CentralPackagePolicy.Owners(targets, oldPackageId);
            string addTarget;
            if (await IsSoleEditableOwnerAsync(oldOwners, oldPackageId).ConfigureAwait(false))
            {
                addTarget = oldOwners[0];
            }
            else if (basePath is not null && targets.All(target => !string.IsNullOrWhiteSpace(target.PropsPath) &&
                         FileSystemPath.Comparer.Equals(Path.GetFullPath(target.PropsPath), basePath)))
            {
                addTarget = basePath;
            }
            else
            {
                throw UnsafeNewVersion();
            }

            await _validatePath(workspaceId, addTarget, ct).ConfigureAwait(false);
            // An inactive declaration already there would be rewritten without becoming visible.
            var targetDocument = await OpenAsync(addTarget).ConfigureAwait(false);
            return CentralPackagePolicy.LiteralDeclarations(targetDocument, newPackageId).Any()
                ? throw UnsafeNewVersion()
                : addTarget;
        }

        // Every target sees the id, all from the same file, and that file may be edited.
        async Task<bool> IsSoleEditableOwnerAsync(IReadOnlyList<string> owners, string packageId) =>
            owners.Count == 1 &&
            targets.All(target => CentralPackagePolicy.Owners([target], packageId).Count == 1) &&
            await IsEditableAsync(owners[0], packageId).ConfigureAwait(false);

        async Task<bool> IsEditableAsync(string owner, string packageId) =>
            await policy.FindEditBlockerAsync(_validatePath, workspaceId, owner, packageId, loadedPath, ct)
                .ConfigureAwait(false) is null;

        PublicInvalidOperationException UnsafeNewVersion() => new(
            $"Package '{newPackageId}' cannot be given central version '{newVersion}' safely: the projects being migrated " +
            "do not share one editable central declaration. Edit the central package file(s) directly.");
    }

    private static void UpsertCentralPackageVersion(XDocument propsDocument, string packageId, string newVersion)
    {
        var existing = CentralPackagePolicy.LiteralDeclarations(propsDocument, packageId).FirstOrDefault();
        if (existing is null)
        {
            var itemGroup = OrchestrationMsBuildXml.GetOrCreateItemGroup(propsDocument, "PackageVersion");
            OrchestrationMsBuildXml.AddChildElementPreservingIndentation(
                itemGroup,
                new XElement("PackageVersion",
                    new XAttribute("Include", packageId),
                    new XAttribute("Version", newVersion)));
        }
        else
        {
            existing.SetAttributeValue("Version", newVersion);
        }
    }
}
