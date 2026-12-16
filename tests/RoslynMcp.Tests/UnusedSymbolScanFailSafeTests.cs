using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Helpers;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// Covers the unused-symbol-scan-fail-unsafe-reference-count fix:
/// <see cref="UnusedCodeAnalyzer"/>'s per-candidate reference scan (used by both
/// <c>find_unused_symbols</c> and <c>remove_dead_code_preview</c>'s independent
/// removal guard) must never treat a failed reference-count verification as a
/// confident zero. (a)/(b) pin the pre-existing correct-classification behavior
/// as a baseline; (c)/(d) exercise the new fail-closed behavior via the internal
/// injectable reference-finder seam.
/// </summary>
[TestClass]
public sealed class UnusedSymbolScanFailSafeTests
{
    private readonly List<UnusedCodeAnalyzerTestHarness> _harnesses = [];

    [TestCleanup]
    public async Task CleanupAsync()
    {
        try
        {
            await CleanupFailureCollector.RunAsync(
                "Failed to dispose analyzer fixtures.",
                _harnesses.Select(harness => CleanupFailureCollector.FromAction(harness.Dispose)).ToArray());
        }
        finally
        {
            _harnesses.Clear();
        }
    }

    private const string WorkspaceId = "unused-scan-fail-safe-test-ws";

    [TestMethod]
    [DataRow(true, false, false, false)]
    [DataRow(false, false, false, false)]
    [DataRow(false, true, false, false)]
    [DataRow(true, false, true, false)]
    [DataRow(true, false, true, true)]
    public async Task FindUnusedSymbols_ConventionAndFixtureExclusions_AreIndependent(
        bool excludeConventions, bool excludeTests, bool includePublic, bool excludeShapes)
    {
        const string source = """
            namespace Sample;
            class FactAttribute : System.Attribute { }
            class TheoryAttribute : System.Attribute { }
            class TestAttribute : System.Attribute { }
            class TestMethodAttribute : System.Attribute { }
            class TestCaseAttribute : System.Attribute { }
            class DataMemberAttribute : System.Attribute { }
            class JsonPropertyAttribute : System.Attribute { }
            class JsonRequiredAttribute : System.Attribute { }
            class JsonIncludeAttribute : System.Attribute { }
            class RequiredAttribute : System.Attribute { }
            class KeyAttribute : System.Attribute { }
            class ColumnAttribute : System.Attribute { }
            class TableAttribute : System.Attribute { }
            class HttpGetAttribute : System.Attribute { }
            class HttpPostAttribute : System.Attribute { }
            class HttpPutAttribute : System.Attribute { }
            class HttpDeleteAttribute : System.Attribute { }
            class HttpPatchAttribute : System.Attribute { }
            class RouteAttribute : System.Attribute { }
            class ApiControllerAttribute : System.Attribute { }
            class ControllerAttribute : System.Attribute { }
            class EventHandlerAttribute : System.Attribute { }
            class MessageHandlerAttribute : System.Attribute { }
            class SubscribeAttribute : System.Attribute { }
            class TestFixtureAttribute : System.Attribute { }
            class TestClassAttribute : System.Attribute { }
            class CollectionAttribute : System.Attribute { }
            class DbContextAttribute : System.Attribute { }
            class McpServerToolTypeAttribute : System.Attribute { }
            class MigrationAttribute : System.Attribute { }
            class HttpContext { }
            class HealthReport { }
            class Hub { }
            class Intermediate : Hub { }
            class Chat : Intermediate { void OnChat() { } }
            class DataModelSnapshot { void OnSnapshot() { } }
            [McpServerToolType] class Tools { void OnTool() { } }
            class Middleware { public void InvokeAsync(HttpContext context, int count) { } void OnRequest() { } }
            class Writer { public void Write(HttpContext context, HealthReport report) { } void OnReport() { } }
            class ExampleTests { void OnFixture() { } }
            class SyncMiddleware { public void Invoke(HttpContext context) { } void OnSyncRequest() { } }
            class Migration { }
            class AddColumns : Migration { void OnUp() { } }
            class ModelSnapshot { }
            class SnapshotOfModel : ModelSnapshot { void OnBuildModel() { } }
            [TestFixture] class OnTestFixtureType { void OnInTestFixture() { } }
            [TestClass] class OnTestClassType { void OnInTestClass() { } }
            [Collection] class OnCollectionType { void OnInCollection() { } }
            class OnSuffixedTest { void OnInSuffixedTest() { } }
            class Attributed
            {
                [Theory] void OnTheory() { }
                [Test] void OnTest() { }
                [TestMethod] void OnTestMethod() { }
                [TestCase] void OnTestCase() { }
                [DataMember] void OnDataMember() { }
                [JsonProperty] void OnJsonProperty() { }
                [JsonRequired] void OnJsonRequired() { }
                [JsonInclude] void OnJsonInclude() { }
                [Required] void OnRequired() { }
                [Key] void OnKey() { }
                [Column] void OnColumn() { }
                [Table] void OnTable() { }
                [HttpGet] void OnHttpGet() { }
                [HttpPost] void OnHttpPost() { }
                [HttpPut] void OnHttpPut() { }
                [HttpDelete] void OnHttpDelete() { }
                [HttpPatch] void OnHttpPatch() { }
                [Route] void OnRoute() { }
                [ApiController] void OnApiController() { }
                [Controller] void OnController() { }
                [EventHandler] void OnEventHandler() { }
                [MessageHandler] void OnMessageHandler() { }
                [Subscribe] void OnSubscribe() { }
            }
            class Kinds
            {
                Kinds() { }
                static Kinds() { }
                ~Kinds() { }
                public static Kinds operator +(Kinds left, Kinds right) => left;
                public static implicit operator int(Kinds value) => 0;
                static void Main() { }
            }
            class VirtualBase
            {
                protected virtual void OnVirtual() { }
                protected virtual int OnVirtualProperty => 0;
            }
            class Overriding : VirtualBase
            {
                protected override void OnVirtual() { }
                protected override int OnVirtualProperty => 1;
            }
            class Disposer : System.IDisposable { void System.IDisposable.Dispose() { } }
            enum Shade { OnShade }
            record Payload { int OnPayload { get; set; } }
            class Ordinary
            {
                void Invoke(HttpContext context) { }
                public void Write(HealthReport report, HttpContext context) { }
                void OnOrdinary() { }
                [Migration] void OnMigration() { }
                [Fact] void OnFact() { }
                [DbContext] void OnDbContext() { }
                public void OnPublic() { }
            }
            """;
        var (analyzer, manager, _) = BuildAnalyzerWithSource(source);
        var compilation = await manager.GetCurrentSolution(WorkspaceId).Projects.Single().GetCompilationAsync();
        Assert.IsNotNull(compilation);
        Assert.IsEmpty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));

        var hits = await analyzer.FindUnusedSymbolsAsync(
            WorkspaceId,
            new UnusedSymbolsAnalysisOptions
            {
                ExcludeConventionInvoked = excludeConventions,
                ExcludeTests = excludeTests,
                IncludePublic = includePublic,
                ExcludeEnums = excludeShapes,
                ExcludeRecordProperties = excludeShapes,
                Limit = 500
            },
            default);

        // Method kinds, the entry point, overrides and explicit interface implementations never appear.
        // Each virtual base declaration appears once; its override must not add a second entry.
        var expected = new List<string> { "OnOrdinary", "OnVirtual", "OnVirtualProperty" };
        if (includePublic) expected.Add("OnPublic");
        if (includePublic && !excludeShapes) expected.Add("OnShade");
        if (!excludeShapes) expected.Add("OnPayload");
        if (!excludeConventions)
        {
            expected.AddRange(["OnChat", "OnSnapshot", "OnTool", "OnRequest", "OnReport", "OnMigration",
                "OnSyncRequest", "OnUp", "OnBuildModel", "OnDbContext"]);
            if (!excludeTests)
            {
                expected.AddRange(["OnFixture",
                    "OnTestFixtureType", "OnInTestFixture",
                    "OnTestClassType", "OnInTestClass",
                    "OnCollectionType", "OnInCollection",
                    "OnSuffixedTest", "OnInSuffixedTest"]);
            }
        }

        string[] neverReported =
            [".ctor", ".cctor", "Finalize", "op_Addition", "op_Implicit", "Main", "System.IDisposable.Dispose"];
        CollectionAssert.AreEquivalent(expected, hits.Select(hit => hit.SymbolName)
            .Where(name => name.StartsWith("On", StringComparison.Ordinal) || neverReported.Contains(name))
            .ToArray());
    }

    [TestMethod]
    [DataRow("Sample.Tests", true, false)]
    [DataRow("Sample.Tests.Unit", true, false)]
    [DataRow("SampleTests", true, false)]
    [DataRow("SampleTesting", true, true)]
    [DataRow("Sample.Tests", false, true)]
    public async Task FindUnusedSymbols_ExcludeTestProjects_MatchesTestProjectNames(
        string projectName, bool excludeTestProjects, bool expectHit)
    {
        var references = new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) };
        var workspace = UnusedCodeAnalyzerTestHarness.CreateWorkspace(string.Empty, references);
        var harness = new UnusedCodeAnalyzerTestHarness(WorkspaceId, workspace);
        _harnesses.Add(harness);
        var project = workspace.AddProject(ProjectInfo.Create(
            ProjectId.CreateNewId(), VersionStamp.Create(), projectName, projectName, LanguageNames.CSharp,
            metadataReferences: references));
        workspace.AddDocument(project.Id, "Named.cs",
            Microsoft.CodeAnalysis.Text.SourceText.From("class Named { void OnNamed() { } }"));

        var hits = await harness.Analyzer.FindUnusedSymbolsAsync(
            WorkspaceId,
            new UnusedSymbolsAnalysisOptions
            {
                ProjectFilter = projectName,
                ExcludeTestProjects = excludeTestProjects
            },
            default);

        Assert.AreEqual(expectHit, hits.Any(hit => hit.SymbolName == "OnNamed"));
    }

    [TestMethod]
    public async Task FindUnusedSymbols_PrivateStaticMethodInvokedEarlierInFile_IsNeverReportedUnused()
    {
        const string source = """
            namespace Sample;
            internal sealed class Runner
            {
                public void Run() => Helper();

                private static void Helper()
                {
                }
            }
            """;

        var (analyzer, _, _) = BuildAnalyzerWithSource(source);

        var hits = await analyzer.FindUnusedSymbolsAsync(
            WorkspaceId,
            new UnusedSymbolsAnalysisOptions { IncludePublic = true },
            default);

        Assert.IsFalse(
            hits.Any(hit => hit.SymbolName == "Helper"),
            "A private static method invoked earlier in the same file must not be reported unused.");
    }

    [TestMethod]
    public async Task FindDeadFields_PrivateReadonlyFieldOfNestedStructReadInFile_IsNeverReportedUnused()
    {
        const string source = """
            namespace Sample;
            internal sealed class Container
            {
                private struct Info
                {
                    private readonly int _value;

                    public Info(int value)
                    {
                        _value = value;
                    }

                    public int Get() => _value;
                }
            }
            """;

        var (analyzer, _, _) = BuildAnalyzerWithSource(source);

        var hits = await analyzer.FindDeadFieldsAsync(
            WorkspaceId,
            new DeadFieldsAnalysisOptions(),
            default);

        Assert.IsFalse(
            hits.Any(hit => hit.SymbolName == "_value"),
            "A private readonly field of a nested struct that is read in the same file must not be reported unused.");
    }

    [TestMethod]
    public async Task FindUnusedSymbols_ReferenceFinderThrowsForOneCandidate_ThrowsInsteadOfSilentlyOmitting()
    {
        const string source = """
            namespace Sample;
            internal sealed class Unreferenced
            {
                private static void Foo()
                {
                }

                private static void Bar()
                {
                }
            }
            """;

        var exceptionReporter = new RecordingUnexpectedExceptionReporter();
        var (analyzer, _, _) = BuildAnalyzerWithSource(
            source,
            referenceFinder: (symbol, solution, ct) => symbol.Name == "Bar"
                ? throw new InvalidOperationException("simulated reference-scan failure")
                : SymbolFinder.FindReferencesAsync(symbol, solution, ct),
            exceptionReporter: exceptionReporter);

        var ex = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() =>
            analyzer.FindUnusedSymbolsAsync(
                WorkspaceId,
                new UnusedSymbolsAnalysisOptions(),
                default));

        StringAssert.Contains(ex.Message, "1 candidate");
        Assert.AreEqual(1, exceptionReporter.ReportCount);
        Assert.AreEqual(UnexpectedExceptionCategory.AnalysisScan, exceptionReporter.Categories.Single());
        // The MCP tool boundary (ToolErrorHandler) surfaces PublicMessage verbatim for a
        // PublicInvalidOperationException instead of its generic InvalidOperationException
        // fallback — pin that the scan-failure text actually reaches the caller, not just the
        // raw C# exception.
        StringAssert.Contains(ex.PublicMessage, "1 candidate");
    }

    [TestMethod]
    public async Task PreviewRemoveDeadCode_ReferenceFinderThrows_RefusesRemovalInsteadOfProceeding()
    {
        const string source = """
            namespace Sample;
            internal sealed class Unreferenced
            {
                private static void Foo()
                {
                }
            }
            """;

        var (analyzer, workspaceManager, previewStore) = BuildAnalyzerWithSource(
            source,
            referenceFinder: (_, _, _) => throw new InvalidOperationException("simulated reference-scan failure"));

        var solution = workspaceManager.GetCurrentSolution(WorkspaceId);
        var fooSymbol = await FindMethodSymbolAsync(solution, "Foo");
        var handle = SymbolHandleSerializer.CreateHandle(fooSymbol);

        var deadCodeService = new DeadCodeService(
            workspaceManager,
            previewStore,
            (_, _, _) => throw new InvalidOperationException("simulated reference-scan failure"));

        var ex = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() =>
            deadCodeService.PreviewRemoveDeadCodeAsync(
                WorkspaceId,
                new DeadCodeRemovalDto([handle]),
                default));

        StringAssert.Contains(ex.Message, "Cannot verify");
        StringAssert.Contains(ex.Message, "refusing removal");
        // Same MCP-boundary pin as the scan-failure test above: PublicMessage is what
        // ToolErrorHandler actually surfaces to the remove_dead_code_preview caller.
        StringAssert.Contains(ex.PublicMessage, "Cannot verify");

        // The UnusedCodeAnalyzer built above is not exercised by this DeadCodeService-focused
        // test; discard it so the shared BuildAnalyzerWithSource helper stays reusable across
        // all tests in this file without an unused-variable warning.
        _ = analyzer;
    }

    private static async Task<ISymbol> FindMethodSymbolAsync(Solution solution, string methodName)
    {
        foreach (var project in solution.Projects)
        {
            var compilation = await project.GetCompilationAsync().ConfigureAwait(false);
            if (compilation is null) continue;

            foreach (var tree in compilation.SyntaxTrees)
            {
                var root = await tree.GetRootAsync().ConfigureAwait(false);
                var semanticModel = compilation.GetSemanticModel(tree);
                foreach (var methodDecl in root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>())
                {
                    var symbol = semanticModel.GetDeclaredSymbol(methodDecl);
                    if (symbol is not null && symbol.Name == methodName)
                    {
                        return symbol;
                    }
                }
            }
        }

        throw new InvalidOperationException($"Method '{methodName}' was not found in the test solution.");
    }

    private (UnusedCodeAnalyzer Analyzer, FailClosedWorkspaceManagerStub WorkspaceManager, PreviewStore PreviewStore) BuildAnalyzerWithSource(
        string source,
        Func<ISymbol, Solution, CancellationToken, Task<IEnumerable<ReferencedSymbol>>>? referenceFinder = null,
        IUnexpectedExceptionReporter? exceptionReporter = null)
    {
        var workspace = UnusedCodeAnalyzerTestHarness.CreateWorkspace(source,
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
        var harness = new UnusedCodeAnalyzerTestHarness(WorkspaceId, workspace, referenceFinder, exceptionReporter);
        _harnesses.Add(harness);
        return (harness.Analyzer, harness.WorkspaceManager, new PreviewStore());
    }

    private sealed class RecordingUnexpectedExceptionReporter : IUnexpectedExceptionReporter
    {
        public int ReportCount { get; private set; }

        public List<UnexpectedExceptionCategory> Categories { get; } = [];

        public UnexpectedExceptionDetails ReportUnexpected(
            Exception exception,
            UnexpectedExceptionCategory category)
        {
            ReportCount++;
            Categories.Add(category);
            return PublicExceptionDetailPolicy.ProjectUnexpected(exception, $"unused-scan-test-{ReportCount}");
        }
    }
}
