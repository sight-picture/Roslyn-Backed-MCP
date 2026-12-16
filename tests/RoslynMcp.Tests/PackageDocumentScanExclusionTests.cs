using System.Xml.Linq;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// Documents a NuGet package injects into a project (for example the test SDK entry point) are not
/// the user's source, wherever the packages folder lives. Every reporting or rewriting scan skips
/// them. The fixture's package folder carries only the marker NuGet writes into extracted packages:
/// no <c>.nuget</c>, <c>obj</c> or <c>contentFiles</c> path segment. A linked source file outside the
/// project directory is user code and stays scanned.
/// </summary>
[TestClass]
public sealed class PackageDocumentScanExclusionTests : IsolatedWorkspaceTestBase
{
    private const string Project = "SampleLib";

    private const string InjectedSource = """
        using Microsoft.Extensions.DependencyInjection;

        namespace Injected.Pkg
        {
        public class InjectedType
        {
                private int _left;
                private int _right;
              public   void  LeftOnly() { _left++; if (_left > 1) { _left--; } }
            public void RightOnly() { _right++; }
            private void InjectedUnused() { }
            public static string Join() => System.IO.Path.Combine("shared-literal", "injected");
            public static void Register(IServiceCollection services) => services.AddSingleton<IInjectedService, InjectedService>();
            public static void CallDrift(SampleLib.IProductionDrift drift) => drift.Ping();
        }
        public interface IInjectedService { }
        public class InjectedService : IInjectedService { }
        }
        """;

    private const string LinkedSource = """
        namespace SampleLib;

        public class LinkedShared
        {
              private   void  LinkedUnused() { }
            public static string Join() => System.IO.Path.Combine("shared-literal", "linked");
        }
        """;

    private const string ProductionSource = """
        namespace SampleLib;

        public interface IProductionDrift { void Ping(); }

        public interface IPackageMocked { void Pong(); }

        public static class Constants { public const string Shared = "value"; }

        public class ProductionTargets
        {
            public void OnlyThePackageTestCallsThis() { }
            public void CallPong(IPackageMocked mocked) => mocked.Pong();
        }
        """;

    private const string UserTestSource = """
        namespace SampleLib.Tests;

        public static class Substitute
        {
            public static T For<T>() => default!;
        }

        public class UserDriftTests
        {
            public void Arrange() => Substitute.For<SampleLib.IProductionDrift>();
        }
        """;

    private const string PackageTestSource = """
        namespace Injected.PackageTests;

        public class PackageDriftTests
        {
            public void Cover() => new SampleLib.ProductionTargets().OnlyThePackageTestCallsThis();
            public void Arrange() => SampleLib.Tests.Substitute.For<SampleLib.IPackageMocked>();
        }
        """;

    private static IsolatedWorkspaceScope _workspace = null!;

    private static string WorkspaceId => _workspace.WorkspaceId;

    [ClassInitialize]
    public static async Task ClassInit(TestContext _)
    {
        InitializeServices();
        _workspace = CreateIsolatedWorkspaceCopy();

        Write(Path.Combine("fake-packages", "fake.pkg", "1.0.0", ".nupkg.metadata"), "{}");
        Write(Path.Combine("fake-packages", "fake.pkg", "1.0.0", "build", "Injected.cs"), InjectedSource);
        Write(Path.Combine("fake-packages", "fake.pkg", "1.0.0", "build", "InjectedTests.cs"), PackageTestSource);
        Write(Path.Combine("shared", "Linked.cs"), LinkedSource);
        Write(Path.Combine(Project, "ProductionTargets.cs"), ProductionSource);
        Write(Path.Combine("SampleLib.Tests", "UserDriftTests.cs"), UserTestSource);
        AddCompileItems(Project,
            @"..\fake-packages\fake.pkg\1.0.0\build\Injected.cs",
            @"..\shared\Linked.cs");
        AddCompileItems("SampleLib.Tests", @"..\fake-packages\fake.pkg\1.0.0\build\InjectedTests.cs");
        AddDependencyInjectionReferences(_workspace, Project);
        await _workspace.LoadAsync(CancellationToken.None);
    }

    [ClassCleanup]
    public static void ClassCleanup()
    {
        _workspace.Dispose();
        DisposeServices();
    }

    [TestMethod]
    public async Task FindUnusedSymbols_SkipsPackageDocuments_AndKeepsLinkedSource()
    {
        var unused = await UnusedCodeAnalyzer.FindUnusedSymbolsAsync(
            WorkspaceId,
            new UnusedSymbolsAnalysisOptions { ProjectFilter = Project, Limit = 1000 },
            CancellationToken.None);

        AssertNoInjected(unused.Select(symbol => symbol.FilePath));
        Assert.IsTrue(unused.Any(symbol => symbol.SymbolName == "LinkedUnused"));
    }

    [TestMethod]
    public async Task FormatCheck_SkipsPackageDocuments_AndKeepsLinkedSource()
    {
        var result = await FormatVerifyService.CheckAsync(WorkspaceId, Project, CancellationToken.None);

        AssertNoInjected(result.Violations.Select(violation => violation.FilePath));
        Assert.IsTrue(result.Violations.Any(violation => violation.FilePath.EndsWith("Linked.cs", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task SemanticGrep_SkipsPackageDocuments()
    {
        var hits = await SemanticGrepService.SearchAsync(
            WorkspaceId, "^(InjectedType|LinkedShared)$", "identifiers", Project, 500, CancellationToken.None);

        AssertNoInjected(hits.Select(hit => hit.FilePath));
        Assert.IsTrue(hits.Any(hit => hit.Snippet == "LinkedShared"));
    }

    [TestMethod]
    public async Task SemanticSearch_SkipsPackageDocuments()
    {
        var response = await CodePatternAnalyzer.SemanticSearchAsync(
            WorkspaceId, "InjectedType", Project, 100, CancellationToken.None);

        AssertNoInjected(response.Results.Select(result => result.FilePath));
    }

    [TestMethod]
    public async Task ComplexityMetrics_SkipsPackageDocuments()
    {
        var metrics = await CodeMetricsService.GetComplexityMetricsAsync(
            WorkspaceId, null, null, Project, null, 5000, CancellationToken.None);

        Assert.IsNotEmpty(metrics);
        AssertNoInjected(metrics.Select(metric => metric.FilePath));
    }

    [TestMethod]
    public async Task CohesionMetrics_SkipsPackageDocuments()
    {
        var metrics = await CohesionAnalysisService.GetCohesionMetricsAsync(
            WorkspaceId, null, Project, 2, 5000, includeInterfaces: false, excludeTestProjects: false, CancellationToken.None);

        Assert.IsNotEmpty(metrics);
        Assert.IsFalse(metrics.Any(metric => metric.TypeName == "InjectedType"));
    }

    [TestMethod]
    public async Task CouplingMetrics_SkipsPackageDocuments()
    {
        var metrics = await CouplingAnalysisService.GetCouplingMetricsAsync(
            WorkspaceId, Project, 5000, excludeTestProjects: false, includeInterfaces: false, CancellationToken.None);

        Assert.IsTrue(metrics.Any(metric => metric.TypeName == "LinkedShared"));
        AssertNoInjected(metrics.Select(metric => metric.FilePath!));
    }

    [TestMethod]
    public async Task NamespaceDependencies_SkipsPackageDocuments()
    {
        var graph = await NamespaceDependencyService.GetNamespaceDependenciesAsync(
            WorkspaceId, Project, CancellationToken.None);

        Assert.IsTrue(graph.Nodes.Any(node => node.Namespace == "SampleLib"));
        Assert.IsFalse(graph.Nodes.Any(node => node.Namespace == "Injected.Pkg"));
    }

    [TestMethod]
    public async Task DiRegistrations_SkipsPackageDocuments()
    {
        var registrations = await DiRegistrationService.GetDiRegistrationsAsync(
            WorkspaceId, Project, CancellationToken.None);

        AssertNoInjected(registrations.Select(registration => registration.FilePath));
    }

    [TestMethod]
    public async Task RestructurePreview_DoesNotRewritePackageDocuments()
    {
        var service = new RoslynMcp.Roslyn.Services.RestructureService(WorkspaceManager, PreviewStore);

        var preview = await service.PreviewRestructureAsync(
            WorkspaceId,
            "System.IO.Path.Combine(\"shared-literal\", __tail__)",
            "System.IO.Path.Join(\"shared-literal\", __tail__)",
            new RestructureScope(ProjectName: Project),
            CancellationToken.None);

        AssertOnlyLinkedChanged(preview);
    }

    [TestMethod]
    public async Task ReplaceStringLiteralsPreview_DoesNotRewritePackageDocuments()
    {
        var service = new RoslynMcp.Roslyn.Services.StringLiteralReplaceService(WorkspaceManager, PreviewStore);

        var preview = await service.PreviewReplaceAsync(
            WorkspaceId,
            [new StringLiteralReplacementDto("shared-literal", "SampleLib.Constants.Shared")],
            new RestructureScope(ProjectName: Project),
            CancellationToken.None);

        AssertOnlyLinkedChanged(preview);
    }

    [TestMethod]
    public async Task TestReferenceMap_OmitsSymbolsDeclaredInPackageDocuments()
    {
        var map = await BuildReferenceMapAsync();

        var symbols = map.CoveredSymbols.Select(symbol => symbol.SymbolDisplay).Concat(map.UncoveredSymbols).ToArray();
        Assert.IsTrue(symbols.Any(symbol => symbol.Contains("CallPong", StringComparison.Ordinal)));
        Assert.IsFalse(
            symbols.Any(symbol => symbol.StartsWith("Injected.", StringComparison.Ordinal)),
            string.Join(Environment.NewLine, symbols));
    }

    [TestMethod]
    public async Task TestReferenceMap_DoesNotCreditTestsInPackageDocuments()
    {
        var map = await BuildReferenceMapAsync();

        Assert.IsTrue(map.UncoveredSymbols.Any(symbol => symbol.Contains("OnlyThePackageTestCallsThis", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task TestReferenceMap_RaisesNoMockDriftForClassesInPackageDocuments()
    {
        var map = await BuildReferenceMapAsync();

        Assert.IsFalse(map.MockDriftWarnings.Any(warning => warning.MockedInterfaceDisplay == "SampleLib.IPackageMocked"));
    }

    [TestMethod]
    public async Task TestReferenceMap_DoesNotCiteCallersInPackageDocuments()
    {
        var map = await BuildReferenceMapAsync();

        Assert.IsFalse(
            map.MockDriftWarnings.Any(warning => warning.ProductionCallerDisplay.Contains("Injected.cs", StringComparison.Ordinal)),
            string.Join(Environment.NewLine, map.MockDriftWarnings.Select(warning => warning.ProductionCallerDisplay)));
    }

    [TestMethod]
    public void IsPackageFile_UnderPackageMarker_IsTrue()
    {
        Assert.IsTrue(PathFilter.IsPackageFile(
            _workspace.GetPath("fake-packages", "fake.pkg", "1.0.0", "build", "Injected.cs")));
    }

    [TestMethod]
    [DataRow(new[] { ".nuget", "packages", "pkg", "build", "File.cs" }, true)]
    [DataRow(new[] { "src", "File.cs" }, false)]
    [DataRow(new[] { "contentFiles", "File.cs" }, false)]
    [DataRow(new[] { "_content", "File.cs" }, false)]
    public void IsPackageFile_WithoutMarker_DependsOnTheDefaultPackagesFolderOnly(string[] segments, bool expected)
    {
        Assert.AreEqual(expected, PathFilter.IsPackageFile(_workspace.GetPath(segments)));
    }

    private static Task<TestReferenceMapDto> BuildReferenceMapAsync()
    {
        var service = new RoslynMcp.Roslyn.Services.TestReferenceMapService(
            WorkspaceManager,
            new RoslynMcp.Roslyn.Services.CompilationCache(WorkspaceManager));
        return service.BuildAsync(WorkspaceId, null, 0, 5000, 500, CancellationToken.None);
    }

    private static void AssertNoInjected(IEnumerable<string> filePaths)
    {
        var injected = filePaths.Where(path => path.Contains("fake-packages", StringComparison.Ordinal)).ToArray();
        Assert.IsEmpty(injected, string.Join(Environment.NewLine, injected));
    }

    private static void AssertOnlyLinkedChanged(RefactoringPreviewDto preview)
    {
        AssertNoInjected(preview.Changes.Select(change => change.FilePath));
        Assert.IsTrue(preview.Changes.Any(change => change.FilePath.EndsWith("Linked.cs", StringComparison.Ordinal)));
    }

    private static void Write(string relativePath, string content)
    {
        var path = _workspace.GetPath(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static void AddCompileItems(string projectName, params string[] includes)
    {
        var projectPath = _workspace.GetPath(projectName, projectName + ".csproj");
        var document = XDocument.Load(projectPath);
        document.Root!.Add(new XElement("ItemGroup",
            includes.Select(include => new XElement("Compile", new XAttribute("Include", include)))));
        document.Save(projectPath);
    }
}
