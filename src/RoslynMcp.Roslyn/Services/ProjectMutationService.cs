using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Roslyn.Services;

public sealed class ProjectMutationService : IProjectMutationService
{
    private static readonly Regex SupportedConditionPattern = new(
        @"^\s*'\$\((Configuration|TargetFramework|Platform)\)'\s*==\s*'.+'\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> AllowedProperties = new(StringComparer.Ordinal)
    {
        "Nullable",
        "LangVersion",
        "ImplicitUsings",
        "TargetFramework",
        "DefineConstants",
        "Optimize",
        "DebugType",
        "NoWarn",
        "TreatWarningsAsErrors",
        "Version",
        "VersionPrefix"
    };

    private readonly IWorkspaceManager _workspace;
    private readonly IProjectMutationPreviewStore _previewStore;
    private readonly IMsBuildEvaluationService _msbuildEvaluation;
    private readonly SanctionedPathValidator _validatePath;
    private readonly ILogger<ProjectMutationService> _logger;
    private readonly IChangeTracker? _changeTracker;
    private readonly IUndoService? _undoService;

    public ProjectMutationService(
        IWorkspaceManager workspace,
        IProjectMutationPreviewStore previewStore,
        IMsBuildEvaluationService msbuildEvaluation,
        SanctionedPathValidator validatePath,
        ILogger<ProjectMutationService> logger,
        IChangeTracker? changeTracker = null,
        IUndoService? undoService = null)
    {
        _workspace = workspace;
        _previewStore = previewStore;
        _msbuildEvaluation = msbuildEvaluation;
        _validatePath = validatePath;
        _logger = logger;
        _changeTracker = changeTracker;
        _undoService = undoService;
    }

    public async Task<RefactoringPreviewDto> PreviewAddPackageReferenceAsync(string workspaceId, AddPackageReferenceDto request, CancellationToken ct)
    {
        var project = ResolveProject(workspaceId, request.ProjectName);
        var warnings = new List<string>();
        // add-package-reference-preview-cpm-duplicate-detection: Probe the evaluated
        // PackageReference item graph so we catch packages injected via
        // Directory.Build.props / Directory.Packages.props / SDK imports. The XDocument
        // check below only sees references declared in the .csproj itself, so an
        // implicit/transitive-via-imports reference would silently duplicate.
        var evaluatedPackages = await _msbuildEvaluation
            .EvaluateItemsAsync(workspaceId, request.ProjectName, "PackageReference", ct)
            .ConfigureAwait(false);
        if (evaluatedPackages.Items.Any(item =>
                string.Equals(item.Include, request.PackageId, StringComparison.OrdinalIgnoreCase)))
        {
            throw new PublicInvalidOperationException(
                $"Package reference '{request.PackageId}' is already present in the evaluated project graph " +
                "(declared in the .csproj or imported via Directory.Build.props / Directory.Packages.props / SDK imports). " +
                "No changes needed.");
        }

        // Only the target's own policy decides its reference; other projects may opt differently.
        var policy = CentralPackagePolicy.Evaluate(
            _workspace, workspaceId, CentralPackagePolicy.RoslynProjects(_workspace, workspaceId, project), ct);
        bool usesCentralPackageManagement;
        bool hasCentralVersion;
        if (!policy.AnyCentral && (policy.Projects.IsEmpty || !policy.UnevaluatedPaths.IsEmpty))
        {
            // The target could not be evaluated: decide from the authored Directory.Packages.props.
            var (packagesPropsPath, skipped) = await CentralPackagePolicy.FindNearestAsync(
                _validatePath, workspaceId, _workspace.GetStatus(workspaceId).LoadedPath, ct).ConfigureAwait(false);
            if (skipped is not null)
            {
                return EmptyPreview("No changes — the package reference was not added.") with
                {
                    GuidanceMessage = $"{CentralPackagePolicy.NotRead(skipped)} Whether the project manages package " +
                        "versions centrally could not be determined. Edit the project file directly.",
                };
            }

            usesCentralPackageManagement = packagesPropsPath is not null &&
                MsBuildMetadataHelper.IsCentralPackageManagementEnabled(packagesPropsPath);
            hasCentralVersion = packagesPropsPath is not null &&
                MsBuildMetadataHelper.ContainsCentralPackageVersion(packagesPropsPath, request.PackageId);
        }
        else
        {
            usesCentralPackageManagement = policy.AnyCentral;
            hasCentralVersion = policy.Projects.Any(evaluation => evaluation.PackageVersions.Any(item =>
                string.Equals(item.Include, request.PackageId, StringComparison.OrdinalIgnoreCase)));
        }

        return await PreviewProjectMutationAsync(workspaceId, project, document =>
        {
            if (document.Descendants("PackageReference").Any(element =>
                    string.Equals((string?)element.Attribute("Include"), request.PackageId, StringComparison.OrdinalIgnoreCase)))
            {
                throw new PublicInvalidOperationException($"Package reference '{request.PackageId}' already exists.");
            }

            var packageReference = new XElement("PackageReference",
                new XAttribute("Include", request.PackageId));

            if (usesCentralPackageManagement)
            {
                if (!hasCentralVersion)
                {
                    warnings.Add($"Central package management is enabled. Add '{request.PackageId}' to Directory.Packages.props before building or applying a central package version preview.");
                }
            }
            else
            {
                packageReference.Add(new XAttribute("Version", request.Version));
            }

            var itemGroup = OrchestrationMsBuildXml.GetOrCreateItemGroup(document, "PackageReference");
            OrchestrationMsBuildXml.AddChildElementPreservingIndentation(itemGroup, packageReference);
        }, $"Add package reference '{request.PackageId}'", ct, warnings).ConfigureAwait(false);
    }

    public async Task<RefactoringPreviewDto> PreviewRemovePackageReferenceAsync(string workspaceId, RemovePackageReferenceDto request, CancellationToken ct)
    {
        // remove-preview-family-invalidoperation-for-missing-items: pre-check absent item upfront
        // and return a structured empty preview instead of throwing InvalidOperationException from
        // the mutator. Mirrors StringLiteralReplaceService.cs:94-106 — empty token, empty changes,
        // descriptive Description. Shape-probing callers can detect no-ops without exception handling.
        var project = ResolveProject(workspaceId, request.ProjectName);
        if (!await ProjectXmlContainsElementAsync(project, "PackageReference", "Include", request.PackageId, ct).ConfigureAwait(false))
        {
            return EmptyPreview($"No changes — package reference '{request.PackageId}' was not found.");
        }

        return await PreviewProjectMutationAsync(workspaceId, project, document =>
        {
            var element = document.Descendants("PackageReference").First(candidate =>
                string.Equals((string?)candidate.Attribute("Include"), request.PackageId, StringComparison.OrdinalIgnoreCase));
            OrchestrationMsBuildXml.RemoveElementCleanly(element);
        }, $"Remove package reference '{request.PackageId}'", ct).ConfigureAwait(false);
    }

    public Task<RefactoringPreviewDto> PreviewAddProjectReferenceAsync(string workspaceId, AddProjectReferenceDto request, CancellationToken ct)
    {
        var project = ResolveProject(workspaceId, request.ProjectName);
        var referencedProject = ResolveProject(workspaceId, request.ReferencedProjectName);
        var roslynProject = ResolveRoslynProject(workspaceId, request.ProjectName);
        var referencedRoslynProject = ResolveRoslynProject(workspaceId, request.ReferencedProjectName);

        ValidateProjectReferenceCanBeAdded(roslynProject, referencedRoslynProject);

        if (string.IsNullOrWhiteSpace(project.FilePath) || string.IsNullOrWhiteSpace(referencedProject.FilePath))
        {
            throw new PublicInvalidOperationException("Both projects must have a file path on disk.");
        }

        return PreviewProjectMutationAsync(workspaceId, project, document =>
        {
            var relativePath = Path.GetRelativePath(
                Path.GetDirectoryName(project.FilePath)!,
                referencedProject.FilePath);

            if (document.Descendants("ProjectReference").Any(element =>
                    string.Equals(NormalizeInclude((string?)element.Attribute("Include")), NormalizeInclude(relativePath), StringComparison.OrdinalIgnoreCase)))
            {
                throw new PublicInvalidOperationException($"Project reference '{referencedProject.Name}' already exists.");
            }

            var itemGroup = OrchestrationMsBuildXml.GetOrCreateItemGroup(document, "ProjectReference");
            OrchestrationMsBuildXml.AddChildElementPreservingIndentation(
                itemGroup,
                new XElement("ProjectReference", new XAttribute("Include", relativePath)));
        }, $"Add project reference '{request.ReferencedProjectName}'", ct);
    }

    public async Task<RefactoringPreviewDto> PreviewRemoveProjectReferenceAsync(string workspaceId, RemoveProjectReferenceDto request, CancellationToken ct)
    {
        // remove-preview-family-invalidoperation-for-missing-items: pre-check absent item upfront
        // and return a structured empty preview instead of throwing.
        var project = ResolveProject(workspaceId, request.ProjectName);
        var referencedProject = ResolveProject(workspaceId, request.ReferencedProjectName);
        var targetFileName = Path.GetFileName(referencedProject.FilePath);

        var probeDoc = await LoadProjectDocumentAsync(project, ct).ConfigureAwait(false);
        var hasReference = probeDoc.Descendants("ProjectReference").Any(candidate =>
        {
            var include = (string?)candidate.Attribute("Include");
            return !string.IsNullOrWhiteSpace(include) &&
                   string.Equals(Path.GetFileName(include), targetFileName, StringComparison.OrdinalIgnoreCase);
        });
        if (!hasReference)
        {
            return EmptyPreview($"No changes — project reference '{request.ReferencedProjectName}' was not found.");
        }

        return await PreviewProjectMutationAsync(workspaceId, project, document =>
        {
            var element = document.Descendants("ProjectReference").First(candidate =>
            {
                var include = (string?)candidate.Attribute("Include");
                return !string.IsNullOrWhiteSpace(include) &&
                       string.Equals(Path.GetFileName(include), targetFileName, StringComparison.OrdinalIgnoreCase);
            });

            OrchestrationMsBuildXml.RemoveElementCleanly(element);
        }, $"Remove project reference '{request.ReferencedProjectName}'", ct).ConfigureAwait(false);
    }

    public async Task<RefactoringPreviewDto> PreviewSetProjectPropertyAsync(string workspaceId, SetProjectPropertyDto request, CancellationToken ct)
    {
        ValidateAllowedProperty(request.PropertyName);

        // Inspect the evaluated MSBuild property graph to detect values inherited from Directory.Build.props
        // or other imported targets — the XDocument-only check below cannot see those.
        var evaluated = await _msbuildEvaluation.EvaluatePropertyAsync(workspaceId, request.ProjectName, request.PropertyName, ct).ConfigureAwait(false);

        var project = ResolveProject(workspaceId, request.ProjectName);

        // A value the first PropertyGroup holds is refused as "already set" below; one that only a later
        // group holds is an empty preview.
        var current = await LoadProjectDocumentAsync(project, ct).ConfigureAwait(false);
        var firstGroupValue = current.Root?.Elements("PropertyGroup").FirstOrDefault()?.Element(request.PropertyName)?.Value;
        if (firstGroupValue != request.Value &&
            FindLastDeclaration(current, request.PropertyName, groupCondition: null)?.Value == request.Value)
        {
            return EmptyPreview($"No changes — property '{request.PropertyName}' is already set to '{request.Value}'.") with
            {
                GuidanceMessage = "The project file's last unconditional declaration already holds this value, so there is " +
                    "nothing to apply. Conditional declarations were not changed.",
            };
        }

        // Use a captured list so the mutator lambda can populate warnings; the list is passed to
        // PreviewProjectMutationAsync after the lambda executes (the overload reads it post-mutation).
        var warnings = new List<string>();

        var preview = await PreviewProjectMutationAsync(workspaceId, project, document =>
        {
            // The last unconditional declaration is the one that takes effect without a condition.
            var target = FindLastDeclaration(document, request.PropertyName, groupCondition: null);
            if (string.Equals(target?.Value, request.Value, StringComparison.Ordinal))
            {
                throw new PublicInvalidOperationException(
                    $"No changes needed — property '{request.PropertyName}' is already set to '{request.Value}'.");
            }

            // Warn (but do not block) when the evaluated effective value already matches the requested
            // value and the property is NOT declared in this .csproj — i.e. it is inherited from
            // Directory.Build.props or another imported file. Applying the preview would create a
            // redundant entry, so surface a warning annotation for the caller to inspect.
            if (!document.Descendants("PropertyGroup").Elements(request.PropertyName).Any()
                && !string.IsNullOrEmpty(evaluated.EvaluatedValue)
                && string.Equals(evaluated.EvaluatedValue, request.Value, StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add($"Property '{request.PropertyName}' is already set to '{request.Value}' via the inherited MSBuild property graph (e.g. Directory.Build.props). Applying this preview will create a redundant entry in the .csproj.");
            }

            if (target is not null)
            {
                target.Value = request.Value;
                return;
            }

            var propertyGroup = document.Root?.Elements("PropertyGroup")
                .FirstOrDefault(group => group.Attribute("Condition") is null);
            if (propertyGroup is null)
            {
                // Insert with line breaks so the project file does not become a single-line malformed document.
                propertyGroup = new XElement("PropertyGroup");
                OrchestrationMsBuildXml.InsertFirstElementChildWithFormatting(document, propertyGroup);
            }

            // project-mutation-preview-xml-formatting: SetElementValue inserts a new XElement with
            // no surrounding text nodes, which causes the serializer to emit
            // `<TargetFramework>...</TargetFramework><LangVersion>preview</LangVersion></PropertyGroup>`
            // on a single line. Route through AddChildElementPreservingIndentation so the new child
            // gets proper child-indent trivia.
            OrchestrationMsBuildXml.AddChildElementPreservingIndentation(
                propertyGroup,
                new XElement(request.PropertyName, request.Value));
        }, $"Set project property '{request.PropertyName}'", ct).ConfigureAwait(false);

        // Attach warnings collected by the mutator lambda (warnings.Count == 0 means no annotation).
        return warnings.Count > 0 ? preview with { Warnings = warnings } : preview;
    }

    public async Task<RefactoringPreviewDto> PreviewAddTargetFrameworkAsync(string workspaceId, AddTargetFrameworkDto request, CancellationToken ct)
    {
        var project = ResolveProject(workspaceId, request.ProjectName);
        string? evalTf = null;
        string? evalTfs = null;
        var projectPath = project.FilePath!;
        var sniffText = await File.ReadAllTextAsync(projectPath, ct).ConfigureAwait(false);
        var sniffDoc = XDocument.Parse(sniffText, LoadOptions.PreserveWhitespace);
        if (!sniffDoc.Descendants("TargetFramework").Any() && !sniffDoc.Descendants("TargetFrameworks").Any())
        {
            evalTf = (await _msbuildEvaluation.EvaluatePropertyAsync(workspaceId, request.ProjectName, "TargetFramework", ct).ConfigureAwait(false)).EvaluatedValue;
            evalTfs = (await _msbuildEvaluation.EvaluatePropertyAsync(workspaceId, request.ProjectName, "TargetFrameworks", ct).ConfigureAwait(false)).EvaluatedValue;
        }

        return await PreviewProjectMutationAsync(workspaceId, project, document =>
        {
            var frameworksElement = document.Descendants("TargetFrameworks").FirstOrDefault();
            if (frameworksElement is not null)
            {
                var frameworks = ParseTargetFrameworks(frameworksElement.Value);
                if (frameworks.Contains(request.TargetFramework, StringComparer.OrdinalIgnoreCase))
                {
                    throw new PublicInvalidOperationException($"Target framework '{request.TargetFramework}' already exists.");
                }

                frameworks.Add(request.TargetFramework);
                frameworksElement.Value = string.Join(";", frameworks);
                return;
            }

            var targetFrameworkElement = document.Descendants("TargetFramework").FirstOrDefault();
            if (targetFrameworkElement is not null)
            {
                if (string.Equals(targetFrameworkElement.Value, request.TargetFramework, StringComparison.OrdinalIgnoreCase))
                {
                    throw new PublicInvalidOperationException($"Target framework '{request.TargetFramework}' already exists.");
                }

                targetFrameworkElement.Name = "TargetFrameworks";
                targetFrameworkElement.Value = string.Join(";", new[] { targetFrameworkElement.Value, request.TargetFramework });
                return;
            }

            // No explicit TF in the .csproj — resolve via MSBuild (Directory.Build.props / SDK imports).
            var baseline = !string.IsNullOrWhiteSpace(evalTfs) ? evalTfs : evalTf;
            if (string.IsNullOrWhiteSpace(baseline))
            {
                throw new PublicInvalidOperationException(
                    "Project file does not declare <TargetFramework> or <TargetFrameworks>, and MSBuild evaluation did not return a value. " +
                    "Ensure the project loads in the workspace and that imports define TargetFramework, or add an explicit element to the .csproj.");
            }

            var list = ParseTargetFrameworks(baseline);
            if (list.Contains(request.TargetFramework, StringComparer.OrdinalIgnoreCase))
            {
                throw new PublicInvalidOperationException($"Target framework '{request.TargetFramework}' already exists.");
            }

            list.Add(request.TargetFramework);
            var propertyGroup = new XElement("PropertyGroup");
            // project-mutation-preview-xml-formatting: insert the empty PropertyGroup first so
            // AddChildElementPreservingIndentation can detect parent indentation from its
            // previous-sibling text node (without insertion first the new element has no
            // surrounding text, so child indentation defaults to "  " instead of the project's
            // "    " for nested elements).
            OrchestrationMsBuildXml.InsertFirstElementChildWithFormatting(document, propertyGroup);
            OrchestrationMsBuildXml.AddChildElementPreservingIndentation(
                propertyGroup,
                new XElement("TargetFrameworks", string.Join(";", list)));
        }, $"Add target framework '{request.TargetFramework}'", ct).ConfigureAwait(false);
    }

    public async Task<RefactoringPreviewDto> PreviewRemoveTargetFrameworkAsync(string workspaceId, RemoveTargetFrameworkDto request, CancellationToken ct)
    {
        var project = ResolveProject(workspaceId, request.ProjectName);
        string? evalTf = null;
        string? evalTfs = null;
        var projectPath = project.FilePath!;
        var sniffText = await File.ReadAllTextAsync(projectPath, ct).ConfigureAwait(false);
        var sniffDoc = XDocument.Parse(sniffText, LoadOptions.PreserveWhitespace);
        if (!sniffDoc.Descendants("TargetFramework").Any() && !sniffDoc.Descendants("TargetFrameworks").Any())
        {
            evalTf = (await _msbuildEvaluation.EvaluatePropertyAsync(workspaceId, request.ProjectName, "TargetFramework", ct).ConfigureAwait(false)).EvaluatedValue;
            evalTfs = (await _msbuildEvaluation.EvaluatePropertyAsync(workspaceId, request.ProjectName, "TargetFrameworks", ct).ConfigureAwait(false)).EvaluatedValue;
        }

        // remove-preview-family-invalidoperation-for-missing-items: pre-check absent target framework
        // across all three resolution paths (explicit <TargetFrameworks>, explicit <TargetFramework>,
        // and MSBuild-imported baseline) and short-circuit with a structured empty preview. The
        // remaining throws inside the mutator below cover invalid-operation cases (would-leave-empty),
        // not absent-item cases. Mirrors StringLiteralReplaceService.cs:94-106.
        var sniffFrameworksElement = sniffDoc.Descendants("TargetFrameworks").FirstOrDefault();
        if (sniffFrameworksElement is not null)
        {
            var frameworks = ParseTargetFrameworks(sniffFrameworksElement.Value);
            if (!frameworks.Contains(request.TargetFramework, StringComparer.OrdinalIgnoreCase))
            {
                return EmptyPreview($"No changes — target framework '{request.TargetFramework}' was not found.");
            }
        }
        else
        {
            var sniffSingleElement = sniffDoc.Descendants("TargetFramework").FirstOrDefault();
            if (sniffSingleElement is not null)
            {
                if (!string.Equals(sniffSingleElement.Value, request.TargetFramework, StringComparison.OrdinalIgnoreCase))
                {
                    return EmptyPreview($"No changes — target framework '{request.TargetFramework}' was not found.");
                }
                // matches — the mutator will throw "Cannot remove the only target framework" (invalid op, not absent)
            }
            else
            {
                // No explicit TF in the csproj — resolve via the MSBuild-evaluated baseline.
                var baseline = !string.IsNullOrWhiteSpace(evalTfs) ? evalTfs : evalTf;
                if (!string.IsNullOrWhiteSpace(baseline))
                {
                    var baselineList = ParseTargetFrameworks(baseline);
                    if (!baselineList.Contains(request.TargetFramework, StringComparer.OrdinalIgnoreCase))
                    {
                        return EmptyPreview($"No changes — target framework '{request.TargetFramework}' was not found.");
                    }
                }
                // baseline empty -> mutator throws "Project file does not declare ..." (invalid op, not absent)
            }
        }

        return await PreviewProjectMutationAsync(workspaceId, project, document =>
        {
            var frameworksElement = document.Descendants("TargetFrameworks").FirstOrDefault();
            if (frameworksElement is not null)
            {
                var frameworks = ParseTargetFrameworks(frameworksElement.Value);
                frameworks.RemoveAll(value => string.Equals(value, request.TargetFramework, StringComparison.OrdinalIgnoreCase));

                if (frameworks.Count == 0)
                {
                    throw new PublicInvalidOperationException("A project must keep at least one target framework.");
                }

                if (frameworks.Count == 1)
                {
                    frameworksElement.Name = "TargetFramework";
                    frameworksElement.Value = frameworks[0];
                    return;
                }

                frameworksElement.Value = string.Join(";", frameworks);
                return;
            }

            var targetFrameworkElement = document.Descendants("TargetFramework").FirstOrDefault();
            if (targetFrameworkElement is not null)
            {
                throw new PublicInvalidOperationException("Cannot remove the only target framework from a project.");
            }

            var baseline = !string.IsNullOrWhiteSpace(evalTfs) ? evalTfs : evalTf;
            if (string.IsNullOrWhiteSpace(baseline))
            {
                throw new PublicInvalidOperationException(
                    "Project file does not declare <TargetFramework> or <TargetFrameworks>, and MSBuild evaluation did not return a value.");
            }

            var list = ParseTargetFrameworks(baseline);
            list.RemoveAll(value => string.Equals(value, request.TargetFramework, StringComparison.OrdinalIgnoreCase));

            if (list.Count == 0)
            {
                throw new PublicInvalidOperationException(
                    "Removing this target framework would leave the project with none. The value currently comes from MSBuild imports (e.g. Directory.Build.props). " +
                    "Edit that file or add an explicit <TargetFramework> override in this .csproj.");
            }

            var propertyGroup = new XElement("PropertyGroup");
            // project-mutation-preview-xml-formatting: insert empty PropertyGroup first, then add
            // the TargetFramework(s) child via the trivia-aware helper. See note in
            // PreviewAddTargetFrameworkAsync for why this two-step ordering matters.
            OrchestrationMsBuildXml.InsertFirstElementChildWithFormatting(document, propertyGroup);
            var tfElement = list.Count == 1
                ? new XElement("TargetFramework", list[0])
                : new XElement("TargetFrameworks", string.Join(";", list));
            OrchestrationMsBuildXml.AddChildElementPreservingIndentation(propertyGroup, tfElement);
        }, $"Remove target framework '{request.TargetFramework}'", ct).ConfigureAwait(false);
    }

    public Task<RefactoringPreviewDto> PreviewSetConditionalPropertyAsync(string workspaceId, SetConditionalPropertyDto request, CancellationToken ct)
    {
        return PreviewProjectMutationAsync(workspaceId, request.ProjectName, document =>
        {
            ValidateAllowedProperty(request.PropertyName);
            ValidateSupportedCondition(request.Condition);

            // A later declaration under the same condition would override an earlier one.
            var existingElement = FindLastDeclaration(document, request.PropertyName, request.Condition);
            if (existingElement is not null)
            {
                existingElement.Value = request.Value;
                return;
            }

            var propertyGroup = document.Root?.Elements("PropertyGroup")
                .FirstOrDefault(candidate => string.Equals((string?)candidate.Attribute("Condition"), request.Condition, StringComparison.Ordinal))
                ?? AddConditionalPropertyGroup(document, request.Condition);

            // project-mutation-preview-xml-formatting: same trivia-collapse defect as
            // PreviewSetProjectPropertyAsync — see note there. SetElementValue produces collapsed
            // single-line PropertyGroup output for newly-inserted children.
            OrchestrationMsBuildXml.AddChildElementPreservingIndentation(
                propertyGroup,
                new XElement(request.PropertyName, request.Value));
        }, $"Set project property '{request.PropertyName}' when {request.Condition}", ct);
    }

    public async Task<RefactoringPreviewDto> PreviewAddCentralPackageVersionAsync(string workspaceId, AddCentralPackageVersionDto request, CancellationToken ct)
    {
        var policy = CentralPackagePolicy.Evaluate(
            _workspace, workspaceId, CentralPackagePolicy.RoslynProjects(_workspace, workspaceId), ct);
        if (CentralPackagePolicy.Owners(policy.Projects, request.PackageId).Count > 0)
        {
            throw new PublicInvalidOperationException($"Central package version '{request.PackageId}' already exists.");
        }

        var propsPaths = policy.CentralPropsPaths;
        if (propsPaths.Count > 1)
        {
            throw new PublicInvalidOperationException(
                $"Projects in this workspace take central package versions from different files ({string.Join(", ", propsPaths)}). " +
                "Add the version to the file the target projects import.");
        }

        var loadedPath = _workspace.GetStatus(workspaceId).LoadedPath!;
        var packagesPropsPath = policy.BaseFile(loadedPath)
            ?? throw MissingPackagesProps(workspaceId);
        await _validatePath(workspaceId, packagesPropsPath, ct).ConfigureAwait(false);

        return await PreviewXmlFileMutationAsync(workspaceId, packagesPropsPath, document =>
        {
            if (!policy.AnyCentral)
            {
                EnsureCentralPackageManagementEnabled(packagesPropsPath);
            }

            // Evaluated owners miss an entry whose condition is currently false.
            if (document.Descendants("PackageVersion").Any(element =>
                    string.Equals((string?)element.Attribute("Include"), request.PackageId, StringComparison.OrdinalIgnoreCase)))
            {
                throw new PublicInvalidOperationException($"Central package version '{request.PackageId}' already exists.");
            }

            var itemGroup = OrchestrationMsBuildXml.GetOrCreateItemGroup(document, "PackageVersion");
            var packageVersion = new XElement("PackageVersion",
                new XAttribute("Include", request.PackageId),
                new XAttribute("Version", request.Version));
            OrchestrationMsBuildXml.AddChildElementPreservingIndentation(itemGroup, packageVersion);
        }, $"Add central package version '{request.PackageId}'", ct, NullIfEmpty(policy.UnevaluatedWarnings.ToList()))
            .ConfigureAwait(false);
    }

    public async Task<RefactoringPreviewDto> PreviewRemoveCentralPackageVersionAsync(string workspaceId, RemoveCentralPackageVersionDto request, CancellationToken ct)
    {
        var loadedPath = _workspace.GetStatus(workspaceId).LoadedPath!;
        var policy = CentralPackagePolicy.Evaluate(
            _workspace, workspaceId, CentralPackagePolicy.RoslynProjects(_workspace, workspaceId), ct);
        var basePath = policy.BaseFile(loadedPath);
        var owners = CentralPackagePolicy.Owners(policy.Projects, request.PackageId);
        var warnings = policy.UnevaluatedWarnings.ToList();

        if (owners.Count > 0)
        {
            var blocker = owners.Count == 1
                ? await policy.FindEditBlockerAsync(
                    _validatePath, workspaceId, owners[0], request.PackageId, loadedPath, ct).ConfigureAwait(false)
                : "several files declare it";
            return blocker is null
                ? await PreviewCentralRemovalAsync(
                    policy, workspaceId, request.PackageId, loadedPath, basePath, owners[0], warnings, ct).ConfigureAwait(false)
                : NotRemoved(request.PackageId, warnings,
                    $"The active declaration of '{request.PackageId}' is in {string.Join(", ", owners)} and this tool " +
                    $"cannot remove it safely because {blocker}. Edit the file(s) directly.");
        }

        // No active declaration was evaluated; only the authored nearest file can still hold one.
        var (nearest, skipped) = await CentralPackagePolicy.FindNearestAsync(
            _validatePath, workspaceId, loadedPath, ct).ConfigureAwait(false);
        var notFound = EmptyPreview($"No changes — central package version '{request.PackageId}' was not found.");
        if (skipped is not null)
        {
            warnings.Add(CentralPackagePolicy.NotRead(skipped));
            return policy.AnyCentral
                ? notFound with { Warnings = warnings }
                : NotRemoved(request.PackageId, warnings,
                    $"{CentralPackagePolicy.NotRead(skipped)} Whether it declares '{request.PackageId}' could not be " +
                    "checked. Edit the file directly.");
        }

        var declaredInNearest = nearest is not null &&
            MsBuildMetadataHelper.IsCentralPackageManagementEnabled(nearest) &&
            MsBuildMetadataHelper.ContainsCentralPackageVersion(nearest, request.PackageId);
        if (!declaredInNearest && policy.AnyCentral)
        {
            return notFound with { Warnings = NullIfEmpty(warnings) };
        }

        // remove-preview-family-invalidoperation-for-missing-items: an absent item is a structured
        // empty preview, not a throw.
        if (nearest is null)
        {
            throw MissingPackagesProps(workspaceId);
        }

        EnsureCentralPackageManagementEnabled(nearest);
        return declaredInNearest
            ? await PreviewCentralRemovalAsync(
                policy, workspaceId, request.PackageId, loadedPath, basePath, nearest, warnings, ct).ConfigureAwait(false)
            : notFound with { Warnings = NullIfEmpty(warnings) };
    }

    private static RefactoringPreviewDto NotRemoved(string packageId, List<string> warnings, string guidance) =>
        EmptyPreview($"No changes — central package version '{packageId}' was not removed.") with
        {
            Warnings = NullIfEmpty(warnings),
            GuidanceMessage = guidance,
        };

    private async Task<RefactoringPreviewDto> PreviewCentralRemovalAsync(
        CentralPackagePolicy policy,
        string workspaceId,
        string packageId,
        string loadedPath,
        string? basePath,
        string declaringFile,
        List<string> warnings,
        CancellationToken ct)
    {
        // migrate-package-removes-shared-central-version: the removal is explicit operator intent, so it
        // is still emitted, but any file that still references the package (in or outside the loaded
        // workspace) will fail restore with NU1010 — name them so the operator can decide.
        var scan = await CentralPackagePolicy.ScanConsumersAsync(
            _validatePath, workspaceId, packageId,
            new[] { loadedPath, basePath, declaringFile }.OfType<string>().ToArray(), [], ct).ConfigureAwait(false);
        if (scan.Consumers.Count > 0)
        {
            warnings.Add($"Central package version '{packageId}' is still referenced by {scan.Consumers.Count} file(s): " +
                $"{string.Join(", ", scan.Consumers)}. Removing it breaks restore (NU1010) for those files until their references are removed.");
        }

        if (!scan.Complete || !policy.IsConsumerReachKnown(basePath ?? declaringFile))
        {
            warnings.Add(scan.Anchors.Count == 0
                ? $"Consumers of '{packageId}' were not searched: no search directory is inside the configured roots."
                : $"Consumers of '{packageId}' were searched only under {scan.SearchedDirectories}; " +
                    "projects elsewhere may still reference it.");
        }

        if (scan.SkippedLinks)
        {
            warnings.Add(CentralPackagePolicy.ConsumerScan.SkippedLinksWarning);
        }

        if (scan.Unsearched.Count > 0)
        {
            warnings.Add(scan.UnsearchedWarning);
        }

        return await PreviewXmlFileMutationAsync(workspaceId, declaringFile, document =>
        {
            var element = document.Descendants("PackageVersion").FirstOrDefault(candidate =>
                    string.Equals((string?)candidate.Attribute("Include"), packageId, StringComparison.OrdinalIgnoreCase))
                ?? CentralPackagePolicy.LiteralDeclarations(document, packageId).First();
            OrchestrationMsBuildXml.RemoveElementCleanly(element);
        }, $"Remove central package version '{packageId}'", ct, NullIfEmpty(warnings)).ConfigureAwait(false);
    }

    private FileNotFoundException MissingPackagesProps(string workspaceId) => new(
        $"Directory.Packages.props was not found for the loaded workspace " +
        $"(searched from '{_workspace.GetStatus(workspaceId).LoadedPath}'). " +
        "To use central package management, create a Directory.Packages.props file at the solution root " +
        "with <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>.");

    private static IReadOnlyList<string>? NullIfEmpty(List<string> warnings) => warnings.Count == 0 ? null : warnings;

    public async Task<ApplyResultDto> ApplyProjectMutationAsync(string previewToken, bool force, CancellationToken ct)
    {
        var entry = _previewStore.Retrieve(previewToken);
        if (entry is null)
        {
            return new ApplyResultDto(false, [], "Preview token is invalid, expired, or stale because the workspace changed since the preview was generated. Please create a new preview.");
        }

        var (workspaceId, projectFilePath, updatedContent, sourceSha256, _, _, diffTruncated) = entry.Value;
        // Refused before the project file is read or written; the token stays redeemable with force.
        if (diffTruncated && !force)
        {
            return RefactoringService.TruncatedPreviewResult();
        }

        try
        {
            var normalizedProjectFilePath = Path.GetFullPath(projectFilePath);
            // One read serves the drift check, the byte-exact undo snapshot and the BOM/encoding to keep.
            var preApplyBytes = File.Exists(projectFilePath)
                ? await File.ReadAllBytesAsync(projectFilePath, ct).ConfigureAwait(false)
                : null;
            // The preview is a full-file snapshot, so it applies only over the bytes it was computed from.
            if (!string.Equals(CompositeSourceFingerprint.Of(projectFilePath, preApplyBytes).Sha256, sourceSha256, StringComparison.Ordinal))
            {
                return new ApplyResultDto(false, [],
                    $"The project mutation was not applied: '{Path.GetFileName(projectFilePath)}' changed on disk after " +
                    "the preview was created, so applying it would overwrite that change. Restore the file to its " +
                    "previewed state, or create a new preview.");
            }

            var preApplySnapshot = FileSnapshotCapture.FromBytesOrFallback(
                normalizedProjectFilePath,
                preApplyBytes,
                fallbackText: null);
            var loadedProjectFiles = WorkspaceProjectLoss.LoadedProjectFiles(_workspace.GetStatus(workspaceId));
            var preparedUndo = _undoService?.Prepare(
                workspaceId,
                $"Project mutation: {Path.GetFileName(projectFilePath)}",
                preApplySolution: null,
                fileSnapshots: new[] { preApplySnapshot });

            await AtomicFileWriter.WriteAllTextAsync(
                projectFilePath,
                updatedContent,
                ct,
                logger: _logger,
                encoding: SourceFileEncoding.FromBytes(preApplyBytes)).ConfigureAwait(false);
            var capture = preparedUndo is null ? UndoCaptureId.None
                : _undoService!.Publish(preparedUndo, preparedUndo.FileSnapshots, UndoRecoveryMode.Full);
            // Spent once written: a reload failure must not leave a token that reads our own write as drift.
            _previewStore.Invalidate(previewToken);
            WorkspaceStatusDto? status = null;
            try
            {
                status = await _workspace.ReloadAsync(workspaceId, ct).ConfigureAwait(false);
            }
            finally
            {
                // The file is already written: a failed or canceled reload must still list it.
                if (status is null && UndoService.DiffersFromPreImage(preApplySnapshot))
                    _changeTracker?.RecordChange(workspaceId, $"Failed project mutation: {Path.GetFileName(projectFilePath)}", [projectFilePath], "apply_project_mutation", capture);
            }

            _changeTracker?.RecordChange(workspaceId, $"Project mutation: {Path.GetFileName(projectFilePath)}", [projectFilePath], "apply_project_mutation", capture);
            if (WorkspaceProjectLoss.FindLostProject(status, loadedProjectFiles) is { } lostProject)
            {
                _logger.LogWarning("Project mutation reload for {WorkspaceId} did not load project {ProjectFile}.",
                    workspaceId, lostProject);
                return new ApplyResultDto(false, [projectFilePath], WorkspaceProjectLoss.ForwardApplyError);
            }

            return new ApplyResultDto(true, [projectFilePath], null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Failed to apply project mutation for {ProjectFilePath}", projectFilePath);
            return new ApplyResultDto(false, [], "Failed to apply project mutation.");
        }
    }

    private async Task<RefactoringPreviewDto> PreviewProjectMutationAsync(
        string workspaceId,
        string projectName,
        Action<XDocument> mutator,
        string description,
        CancellationToken ct,
        IReadOnlyList<string>? warnings = null)
    {
        return await PreviewProjectMutationAsync(
            workspaceId,
            ResolveProject(workspaceId, projectName),
            mutator,
            description,
            ct,
            warnings).ConfigureAwait(false);
    }

    private Task<RefactoringPreviewDto> PreviewProjectMutationAsync(
        string workspaceId,
        ProjectStatusDto project,
        Action<XDocument> mutator,
        string description,
        CancellationToken ct,
        IReadOnlyList<string>? warnings = null)
    {
        if (string.IsNullOrWhiteSpace(project.FilePath) || !File.Exists(project.FilePath))
        {
            throw new PublicInvalidOperationException($"Project file was not found for '{project.Name}'.");
        }

        return PreviewXmlFileMutationAsync(workspaceId, project.FilePath, mutator, description, ct, warnings);
    }

    private async Task<RefactoringPreviewDto> PreviewXmlFileMutationAsync(
        string workspaceId,
        string filePath,
        Action<XDocument> mutator,
        string description,
        CancellationToken ct,
        IReadOnlyList<string>? warnings = null)
    {
        // The apply baseline is the hash of exactly these bytes, so there is no second read.
        var originalBytes = await File.ReadAllBytesAsync(filePath, ct).ConfigureAwait(false);
        var originalContent = CompositeSourceFingerprint.DecodeText(originalBytes);
        var document = XDocument.Parse(originalContent, LoadOptions.PreserveWhitespace);
        mutator(document);

        // Emit readable multi-line XML instead
        // of a single-line <Project> blob. Delegates to OrchestrationMsBuildXml.FormatProjectXml
        // which uses MemoryStream + XmlWriter (preserves UTF-8 encoding declaration when present).
        var updatedContent = OrchestrationMsBuildXml.FormatProjectXml(document, originalContent);
        var (diff, diffTruncated) = DiffGenerator.RenderUnifiedDiff(
            originalContent, updatedContent, filePath, SolutionDiffHelper.DefaultMaxTotalChars);
        var token = _previewStore.Store(workspaceId, filePath, updatedContent, CompositeSourceFingerprint.Of(filePath, originalBytes).Sha256, _workspace.GetCurrentVersion(workspaceId), description, diffTruncated);
        return new RefactoringPreviewDto(token, description, [new FileChangeDto(filePath, diff)], warnings);
    }

    private ProjectStatusDto ResolveProject(string workspaceId, string projectName) =>
        WorkspaceProjectResolver.Resolve(_workspace, workspaceId, projectName);

    private Project ResolveRoslynProject(string workspaceId, string projectName)
    {
        return _workspace.GetProject(workspaceId, projectName)
               ?? throw WorkspaceProjectResolver.NotFound(
                   _workspace.GetCurrentSolution(workspaceId).Projects.Select(project => project.Name));
    }

    private static void ValidateProjectReferenceCanBeAdded(Project project, Project referencedProject)
    {
        if (project.Id == referencedProject.Id)
        {
            throw new PublicInvalidOperationException(
                $"Project '{project.Name}' cannot reference itself.");
        }

        if (ProjectGraphHelpers.WouldCreateProjectReferenceCycle(project, referencedProject))
        {
            throw new PublicInvalidOperationException(
                $"Adding a project reference from '{project.Name}' to '{referencedProject.Name}' would create a project-reference cycle.");
        }
    }

    private static string NormalizeInclude(string? include)
    {
        return (include ?? string.Empty).Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
    }

    // Skips elements with their own condition. A null groupCondition selects unconditional root groups.
    private static XElement? FindLastDeclaration(XDocument document, string propertyName, string? groupCondition) =>
        document.Root?.Elements("PropertyGroup")
            .Where(group => string.Equals((string?)group.Attribute("Condition"), groupCondition, StringComparison.Ordinal))
            .Elements(propertyName)
            .LastOrDefault(element => element.Attribute("Condition") is null);

    private static void ValidateAllowedProperty(string propertyName)
    {
        if (!AllowedProperties.Contains(propertyName))
        {
            throw new PublicInvalidOperationException(
                $"Property '{propertyName}' is not supported. Allowed properties: {string.Join(", ", AllowedProperties.OrderBy(value => value, StringComparer.Ordinal))}.");
        }
    }

    private static void ValidateSupportedCondition(string condition)
    {
        if (!SupportedConditionPattern.IsMatch(condition))
        {
            throw new PublicInvalidOperationException(
                "Conditional property updates only support equality conditions on $(Configuration), $(TargetFramework), or $(Platform). " +
                "Use MSBuild-style single-quoting: '$(Configuration)' == 'Release'");
        }
    }

    private static void EnsureCentralPackageManagementEnabled(string packagesPropsPath)
    {
        if (!MsBuildMetadataHelper.IsCentralPackageManagementEnabled(packagesPropsPath))
        {
            throw new PublicInvalidOperationException("Central package management is not enabled for the loaded workspace.");
        }
    }

    private static XElement AddConditionalPropertyGroup(XDocument document, string condition)
    {
        // project-mutation-preview-xml-formatting: previously this called document.Root?.Add(propertyGroup)
        // which produced `</PreviousElement><PropertyGroup Condition="...">...</PropertyGroup></Project>`
        // on a single line (no trivia, no line breaks). Route through the trivia-aware splice helper
        // shared with GetOrCreateItemGroup so the new conditional group lands on its own line and
        // </Project> stays on the next line.
        var propertyGroup = new XElement("PropertyGroup", new XAttribute("Condition", condition));
        OrchestrationMsBuildXml.AppendRootChildWithFormatting(document, propertyGroup);
        return propertyGroup;
    }

    private static List<string> ParseTargetFrameworks(string value)
    {
        return value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
    }

    // remove-preview-family-invalidoperation-for-missing-items: helpers for the structured
    // empty-preview pattern shared by all four `*_remove_*_preview` tools. Mirrors
    // StringLiteralReplaceService.cs:94-106 — empty token + empty changes + descriptive Description.
    private static RefactoringPreviewDto EmptyPreview(string description)
    {
        return new RefactoringPreviewDto(
            PreviewToken: string.Empty,
            Description: description,
            Changes: Array.Empty<FileChangeDto>(),
            Warnings: null);
    }

    private static async Task<XDocument> LoadProjectDocumentAsync(ProjectStatusDto project, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(project.FilePath) || !File.Exists(project.FilePath))
        {
            throw new PublicInvalidOperationException($"Project file was not found for '{project.Name}'.");
        }

        var content = await File.ReadAllTextAsync(project.FilePath, ct).ConfigureAwait(false);
        return XDocument.Parse(content, LoadOptions.PreserveWhitespace);
    }

    private static async Task<bool> ProjectXmlContainsElementAsync(
        ProjectStatusDto project,
        string elementName,
        string attributeName,
        string attributeValue,
        CancellationToken ct)
    {
        var document = await LoadProjectDocumentAsync(project, ct).ConfigureAwait(false);
        return document.Descendants(elementName).Any(element =>
            string.Equals((string?)element.Attribute(attributeName), attributeValue, StringComparison.OrdinalIgnoreCase));
    }
}
