using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Roslyn.Services;

internal static class MinimalSymbolDisplayExtensions
{
    /// <summary>
    /// Concise display form used when emitting scaffolded interface stubs. Keeps generic
    /// arguments readable without full namespace qualification.
    /// </summary>
    public static string ToMinimalDisplay(this ITypeSymbol symbol) =>
        symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
}

public sealed partial class ScaffoldingService : IScaffoldingService
{
    private readonly IWorkspaceManager _workspace;
    private readonly IFileOperationService _fileOperationService;
    private readonly Contracts.IPreviewStore _previewStore;
    private readonly ILogger<ScaffoldingService>? _logger;
    private readonly IUnexpectedExceptionReporter? _exceptionReporter;
    private readonly TypeScaffolder _typeScaffolder;
    private readonly BatchTestScaffolder _batchTestScaffolder;
    private readonly SanctionedPathValidator _validatePath;

    public ScaffoldingService(
        IWorkspaceManager workspace,
        IFileOperationService fileOperationService,
        Contracts.IPreviewStore previewStore,
        SanctionedPathValidator validatePath,
        ILogger<ScaffoldingService>? logger = null,
        IUnexpectedExceptionReporter? exceptionReporter = null)
    {
        _workspace = workspace;
        _fileOperationService = fileOperationService;
        _previewStore = previewStore;
        _validatePath = validatePath;
        _logger = logger;
        _exceptionReporter = exceptionReporter;
        _typeScaffolder = new TypeScaffolder(workspace, fileOperationService);
        // Logger-bound resolution helpers stay on the facade (their only logging paths); the
        // collaborator receives them as delegates rather than re-declaring copies.
        _batchTestScaffolder = new BatchTestScaffolder(
            workspace, fileOperationService, previewStore,
            ResolveProject, ReadEvaluatedPackageNames, ValidateIsTestProject, ResolveTestFramework,
            validatePath, exceptionReporter);
    }

    /// <summary>
    /// Delegates <c>scaffold_type</c> preview to the <see cref="TypeScaffolder"/> collaborator.
    /// The <see cref="IScaffoldingService"/> facade contract and DI lifetime are unchanged.
    /// </summary>
    public Task<RefactoringPreviewDto> PreviewScaffoldTypeAsync(string workspaceId, ScaffoldTypeDto request, CancellationToken ct) =>
        _typeScaffolder.PreviewScaffoldTypeAsync(workspaceId, request, ct);

    private string ResolveTestFramework(
        string? requested, string? projectFilePath, Lazy<IReadOnlySet<string>> evaluatedPackageNames)
    {
        if (string.IsNullOrWhiteSpace(requested) ||
            string.Equals(requested, "auto", StringComparison.OrdinalIgnoreCase))
        {
            return DetectTestFrameworkFromProjectFile(projectFilePath, evaluatedPackageNames);
        }

        if (string.Equals(requested, "mstest", StringComparison.OrdinalIgnoreCase)) return "mstest";
        if (string.Equals(requested, "xunit", StringComparison.OrdinalIgnoreCase)) return "xunit";
        if (string.Equals(requested, "nunit", StringComparison.OrdinalIgnoreCase)) return "nunit";

        throw new InvalidOperationException(
            $"Unsupported testFramework '{requested}'. Use mstest, xunit, nunit, or auto.");
    }

    private static readonly string[] DetectableTestFrameworks = ["xunit", "nunit", "mstest"];

    private string DetectTestFrameworkFromProjectFile(
        string? projectFilePath, Lazy<IReadOnlySet<string>> evaluatedPackageNames)
    {
        if (string.IsNullOrWhiteSpace(projectFilePath) || !File.Exists(projectFilePath))
            return "mstest";

        XDocument document;
        try
        {
            document = XmlFileLoader.Load(projectFilePath);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(
                "{ScaffoldingParseDiagnostic}",
                ScaffoldingReadFailurePolicy.CreateProjectParseDiagnostic(
                    _exceptionReporter, ex, projectFilePath, "defaulting to mstest"));
            return "mstest";
        }

        var authored = ReadAuthoredPackageNames(document);
        var evaluated = evaluatedPackageNames.Value;

        // A reference MSBuild conditions out must not beat an active one; authored names decide among
        // active references and stand in when evaluation yields none.
        return DetectableTestFrameworks.FirstOrDefault(kind => References(authored, kind) && References(evaluated, kind))
            ?? DetectableTestFrameworks.FirstOrDefault(kind => References(evaluated, kind))
            ?? DetectableTestFrameworks.FirstOrDefault(kind => References(authored, kind))
            ?? "mstest";
    }

    private static List<string> ReadAuthoredPackageNames(XDocument document) =>
        document.Descendants("PackageReference")
            .Select(e => e.Attribute("Include")?.Value)
            .OfType<string>()
            .Where(include => !string.IsNullOrWhiteSpace(include))
            .ToList();

    private static bool References(IEnumerable<string> packageNames, string fragment) =>
        packageNames.Any(name => name.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    /// <summary>TUnit with no framework the scaffolder can render.</summary>
    private static bool IsTUnitOnly(IReadOnlyList<string> packageNames) =>
        packageNames.Any(name =>
            name.Equals("TUnit", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("TUnit.", StringComparison.OrdinalIgnoreCase)) &&
        !DetectableTestFrameworks.Any(kind => References(packageNames, kind));

    private Lazy<IReadOnlySet<string>> ReadEvaluatedPackageNames(
        Solution solution, string projectFilePath, CancellationToken ct) =>
        new(() => ProjectMetadataParser.EvaluatedPackageNames(
            solution,
            projectFilePath,
            (exception, _) => _logger?.LogWarning(
                "{ScaffoldingParseDiagnostic}",
                ScaffoldingReadFailurePolicy.CreateProjectParseDiagnostic(
                    _exceptionReporter, exception, projectFilePath, "ignoring its evaluated package references")),
            ct));

    private ProjectStatusDto ResolveProject(string workspaceId, string projectName) =>
        WorkspaceProjectResolver.Resolve(_workspace, workspaceId, projectName);

    private void ValidateIsTestProject(
        ProjectStatusDto project,
        IReadOnlyList<ProjectStatusDto> statuses,
        Lazy<IReadOnlySet<string>> evaluatedPackageNames)
    {
        if (string.IsNullOrWhiteSpace(project.FilePath) || !File.Exists(project.FilePath))
            return; // Can't validate — allow and let framework detection handle it

        XDocument document;
        try
        {
            document = XmlFileLoader.Load(project.FilePath);
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            // If we can't parse the project file, allow and let downstream handle it.
            _logger?.LogWarning(
                "{ScaffoldingParseDiagnostic}",
                ScaffoldingReadFailurePolicy.CreateProjectParseDiagnostic(
                    _exceptionReporter, ex, project.FilePath, "allowing operation to proceed"));
            return;
        }

        var authored = ReadAuthoredPackageNames(document);

        // Evaluation sees imports. TUnit is excluded because its evaluated status is also true and
        // the scaffolder cannot render it.
        if (statuses.Any(status => status.IsTestProject &&
                string.Equals(status.FilePath, project.FilePath, FileSystemPath.Comparison)) &&
            !IsTUnitOnly([.. authored, .. evaluatedPackageNames.Value]))
        {
            return;
        }

        // Check <IsTestProject>true</IsTestProject>
        var isTestProject = document.Descendants("IsTestProject")
            .Any(e => string.Equals(e.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase));
        if (isTestProject) return;

        // Check for test framework PackageReferences
        if (DetectableTestFrameworks.Any(kind => References(authored, kind)) ||
            References(authored, "microsoft.net.test.sdk"))
        {
            return;
        }

        throw new InvalidOperationException(
            $"Project '{project.Name}' does not appear to be a test project. " +
            "It has no <IsTestProject>true</IsTestProject> property and no test framework package references (MSTest, xUnit, NUnit). " +
            "Please specify a test project instead.");
    }

    /// <summary>
    /// Collects the namespaces referenced by <paramref name="type"/> (its containing namespace,
    /// plus generic type-argument and array-element namespaces) into <paramref name="requiredUsings"/>.
    /// Widened to <c>internal</c> so the extracted <see cref="TypeScaffolder"/> collaborator and
    /// the shared <see cref="TestScaffoldRenderer"/> can reuse it without back-referencing the facade.
    /// </summary>
    internal static void CollectNamespaces(ITypeSymbol type, HashSet<string> requiredUsings)
    {
        if (type is null) return;
        var ns = type.ContainingNamespace;
        if (ns is not null && !ns.IsGlobalNamespace)
        {
            var display = ns.ToDisplayString();
            if (!string.IsNullOrEmpty(display))
                requiredUsings.Add(display);
        }
        if (type is INamedTypeSymbol named && named.IsGenericType)
        {
            foreach (var arg in named.TypeArguments)
                CollectNamespaces(arg, requiredUsings);
        }
        if (type is IArrayTypeSymbol array)
            CollectNamespaces(array.ElementType, requiredUsings);
    }
}
