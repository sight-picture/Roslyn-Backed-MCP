using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Helpers;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// Test-project classification follows MSBuild evaluation (imports, conditions, loaded target
/// framework and global properties), while runnable surfaces also keep accepting authored-XML
/// test projects.
/// </summary>
[TestClass]
public sealed class EvaluatedTestProjectClassificationTests : TestBase
{
    private const string Xunit = """<PackageReference Include="xunit" Version="2.9.3" />""";
    private const string TestSdk = """<PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.11.1" />""";
    private const string TUnit = """<PackageReference Include="TUnit" Version="1.65.38" />""";
    private const string NotTest = "<IsTestProject>false</IsTestProject>";

    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    private sealed record ProjectSpec(
        string Name,
        string Properties = "",
        string Items = "",
        string Imported = "",
        string ImportedTargets = "",
        string? Assets = null,
        string Frameworks = "net10.0",
        string Code = "");

    [TestMethod]
    [DataRow("imported property", true)]
    [DataRow("imported package", true)]
    [DataRow("conditioned out", false)]
    [DataRow("overridden by targets", false)]
    [DataRow("restored explicit false", false)]
    [DataRow("plain package", true)]
    [DataRow("unrestored imported false", true)]
    [DataRow("unrestored project false", true)]
    [DataRow("stale restore", true)]
    public async Task Status_SingleTargetProject_PublishesEvaluatedClassification(string shape, bool expected)
    {
        var restored = """{"version":3,"libraries":{"Microsoft.NET.Test.Sdk/17.11.1":{"type":"package"}}}""";
        var fixture = shape switch
        {
            "imported property" => new ProjectSpec("App", Imported: "<PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup>"),
            "imported package" => new ProjectSpec("App", Imported: $"<ItemGroup>{Xunit}</ItemGroup>"),
            "conditioned out" => new ProjectSpec("App",
                Properties: """<IsTestProject Condition="'$(EnableTests)'=='true'">true</IsTestProject>""",
                Items: """<PackageReference Include="xunit" Version="2.9.3" Condition="'$(EnableTests)'=='true'" />"""),
            "overridden by targets" => new ProjectSpec("App",
                Properties: "<IsTestProject>true</IsTestProject>",
                ImportedTargets: $"<PropertyGroup>{NotTest}</PropertyGroup>"),
            "restored explicit false" => new ProjectSpec("App", Properties: NotTest, Items: TestSdk, Assets: restored),
            "plain package" => new ProjectSpec("App", Items: Xunit),
            "unrestored imported false" => new ProjectSpec("App", Items: TestSdk, Imported: $"<PropertyGroup>{NotTest}</PropertyGroup>"),
            "unrestored project false" => new ProjectSpec("App", Properties: NotTest, Items: TestSdk),
            "stale restore" => new ProjectSpec("App", Properties: NotTest, Items: TestSdk, Assets: """{"version":3,"libraries":{}}"""),
            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };

        await RunAsync([fixture], async (workspaceId, _) =>
        {
            var status = await WorkspaceManager.GetStatusAsync(workspaceId, CancellationToken.None);
            Assert.AreEqual(expected, status.Projects.Single().IsTestProject);
        });
    }

    [TestMethod]
    public async Task Status_MultiTargetedProject_ClassifiesEachTargetFramework()
    {
        var fixture = new ProjectSpec("Multi", Frameworks: "net10.0;netstandard2.0",
            Items: """<PackageReference Include="xunit" Version="2.9.3" Condition="'$(TargetFramework)'=='netstandard2.0'" />""");

        await RunAsync([fixture], async (workspaceId, _) =>
        {
            var status = await WorkspaceManager.GetStatusAsync(workspaceId, CancellationToken.None);
            CollectionAssert.AreEqual(
                new[] { ("Multi(net10.0)", false), ("Multi(netstandard2.0)", true) },
                status.Projects.Select(project => (project.Name, project.IsTestProject)).ToArray());
        });
    }

    [TestMethod]
    [DataRow("true")]
    [DataRow("false")]
    public async Task Status_LoadedGlobalProperty_DecidesThePackageCondition(string enabled)
    {
        var fixture = new ProjectSpec("App",
            Items: """<PackageReference Include="xunit" Version="2.9.3" Condition="'$(EnableTests)'=='true'" />""");

        await WithRootAsync([fixture], async (root, solutionPath) =>
        {
            var (workspace, lease) = await new WorkspaceSessionLoader().CreateAndOpenAsync(
                "evaluated-globals", solutionPath, new Dictionary<string, string> { ["EnableTests"] = enabled },
                new WorkspaceDiagnosticsSink(200), NullLogger.Instance, CancellationToken.None);
            using (lease)
            using (workspace)
            {
                var projection = new WorkspaceLoadFinalizer(new RestoreStalenessDetector())
                    .BuildLoadProjection(workspace, new ConcurrentQueue<DiagnosticDto>(), NullLogger.Instance);

                Assert.AreEqual(enabled == "true", projection.ProjectStatuses.Single().IsTestProject);
            }
        });
    }

    [TestMethod]
    public async Task Status_EvaluationFails_UsesAuthoredXmlAndWarns()
    {
        var fixture = new ProjectSpec("App", Properties: "<IsTestProject>true</IsTestProject>");

        await WithRootAsync([fixture], async (root, solutionPath) =>
        {
            var (workspace, lease) = await new WorkspaceSessionLoader().CreateAndOpenAsync(
                "evaluated-failure", solutionPath, globalProperties: null,
                new WorkspaceDiagnosticsSink(200), NullLogger.Instance, CancellationToken.None);
            using (lease)
            using (workspace)
            {
                File.WriteAllText(
                    Path.Combine(root, "App", "Directory.Build.props"),
                    """<Project><Import Project="missing.props" /></Project>""");
                var logger = new WarningLogger();

                var projection = new WorkspaceLoadFinalizer(new RestoreStalenessDetector())
                    .BuildLoadProjection(workspace, new ConcurrentQueue<DiagnosticDto>(), logger);

                Assert.IsTrue(projection.ProjectStatuses.Single().IsTestProject);
                Assert.IsTrue(logger.Warnings.Any(message => message.Contains("authored project XML", StringComparison.Ordinal)),
                    string.Join(Environment.NewLine, logger.Warnings));
            }
        });
    }

    [TestMethod]
    public void Classification_ProjectWithoutAFile_IsNotATestAndDoesNotWarn()
    {
        using var workspace = new AdhocWorkspace();
        var logger = new WarningLogger();

        var isTest = ProjectMetadataParser.EvaluateIsTestProject(
            workspace.AddProject("Loose", LanguageNames.CSharp), document: null, evaluation: null, logger);

        Assert.IsFalse(isTest);
        Assert.IsEmpty(logger.Warnings);
    }

    [TestMethod]
    public async Task ReferenceMap_OnlySecondTargetFrameworkIsATest_ScansThatHead()
    {
        var fixture = new ProjectSpec("Multi", Frameworks: "net10.0;netstandard2.0",
            Imported: $"""<ItemGroup Condition="'$(TargetFramework)'=='netstandard2.0'">{Xunit}</ItemGroup>""");

        await RunAsync([fixture], async (workspaceId, _) =>
        {
            var map = await new TestReferenceMapService(WorkspaceManager, new CompilationCache(WorkspaceManager))
                .BuildAsync(workspaceId, projectName: null, offset: 0, limit: 50, maxMockDriftWarnings: 5, CancellationToken.None);

            CollectionAssert.AreEqual(new[] { "Multi(netstandard2.0)" }, map.InspectedTestProjects.ToArray());
        });
    }

    [TestMethod]
    public async Task AnalysisServices_ImportedTestProject_IsTreatedAsTest()
    {
        const string code = """
            namespace Checks;

            public sealed class Usage
            {
                private int _count;
                public Lib.Point First() { _count++; return new Lib.Point(1, 2); }
                public int Second() => _count;
            }
            """;
        var library = new ProjectSpec("Lib", Code: "namespace Lib; public sealed record Point(int X, int Y);");
        var checks = new ProjectSpec("Checks",
            Items: """<ProjectReference Include="../Lib/Lib.csproj" />""",
            Imported: $"<ItemGroup>{Xunit}</ItemGroup>",
            Code: code);

        await RunAsync([library, checks], async (workspaceId, _) =>
        {
            var coupling = await CouplingAnalysisService.GetCouplingMetricsAsync(
                workspaceId, projectFilter: null, limit: 50, excludeTestProjects: true, includeInterfaces: false,
                CancellationToken.None);
            var cohesion = await CohesionAnalysisService.GetCohesionMetricsAsync(
                workspaceId, filePath: null, projectFilter: null, minMethods: null, limit: 50,
                includeInterfaces: false, excludeTestProjects: true, CancellationToken.None);
            var impact = await RecordFieldAdditionService.PreviewAdditionAsync(
                workspaceId, "Lib.Point", "Z", "int", defaultValueExpression: null, CancellationToken.None);

            Assert.IsFalse(coupling.Any(metric => metric.TypeName == "Usage"), "coupling");
            Assert.IsFalse(cohesion.Any(metric => metric.TypeName == "Usage"), "cohesion");
            Assert.AreEqual(1, impact.TestFilesConstructing.Count, "record field");
        });
    }

    [TestMethod]
    [DataRow("imported")]
    [DataRow("conditioned out")]
    public async Task TestRun_ByName_AcceptsEvaluatedAndAuthoredTestProjects(string shape)
    {
        var fixture = shape == "imported"
            ? new ProjectSpec("App", Imported: "<PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup>")
            : new ProjectSpec("App", Items: """<PackageReference Include="xunit" Version="2.9.3" Condition="'$(EnableTests)'=='true'" />""");

        await RunAsync([fixture], async (workspaceId, _) =>
        {
            var plan = await TestRunnerService.PrepareTestRunAsync(workspaceId, "App", filter: null, CancellationToken.None);

            Assert.IsFalse(plan.RequiresMtpNative);
            StringAssert.EndsWith(plan.TargetPath, "App.csproj");
        });
    }

    [TestMethod]
    public async Task Coverage_ImportedTestProject_IsACandidate()
    {
        var fixture = new ProjectSpec("App", Imported: $"<ItemGroup>{Xunit}</ItemGroup>");

        await RunAsync([fixture], async (workspaceId, _) =>
        {
            var status = await WorkspaceManager.GetStatusAsync(workspaceId, CancellationToken.None);

            var partition = await TestCoverageCoordinator.PartitionTestProjectsByCoverletAsync(
                status, projectName: null, MsBuildEvaluationService, CancellationToken.None);

            CollectionAssert.AreEqual(new[] { "App" }, partition.WithoutCoverlet.ToArray());
        });
    }

    [TestMethod]
    [DataRow("authored TUnit beside imported xunit")]
    [DataRow("authored VSTest beside imported TUnit")]
    public async Task TestRun_Unnamed_KeepsTargetingTheAuthoredTestProject(string shape)
    {
        var tunitFirst = shape == "authored TUnit beside imported xunit";
        var authored = new ProjectSpec("Authored", Items: tunitFirst ? TUnit : TestSdk);
        var imported = new ProjectSpec("Imported", Imported: $"<ItemGroup>{(tunitFirst ? Xunit : TUnit)}</ItemGroup>");

        await RunAsync([authored, imported], async (workspaceId, _) =>
        {
            var plan = await TestRunnerService.PrepareTestRunAsync(workspaceId, projectName: null, filter: null, CancellationToken.None);

            Assert.AreEqual(tunitFirst, plan.RequiresMtpNative);
            StringAssert.EndsWith(plan.TargetPath, "Authored.csproj");
        });
    }

    [TestMethod]
    public async Task TestRun_Unnamed_ImportedTUnitBesideImportedXunit_RefusesTheMixedRun()
    {
        var tunit = new ProjectSpec("Tunit", Imported: $"<ItemGroup>{TUnit}</ItemGroup>");
        var xunit = new ProjectSpec("Xunit", Imported: $"<ItemGroup>{Xunit}</ItemGroup>");

        await RunAsync([tunit, xunit], async (workspaceId, _) =>
        {
            var exception = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() =>
                TestRunnerService.PrepareTestRunAsync(workspaceId, projectName: null, filter: null, CancellationToken.None));

            StringAssert.Contains(exception.Message, "Microsoft.Testing.Platform");
        });
    }

    [TestMethod]
    public async Task TestRun_ImportedTUnit_WithNativeOptIn_PlansMtp()
    {
        var fixture = new ProjectSpec("App", Imported: $"<ItemGroup>{TUnit}</ItemGroup>");

        await RunAsync([fixture], async (workspaceId, _) =>
        {
            var plan = await TestRunnerService.PrepareTestRunAsync(workspaceId, "App", filter: null, CancellationToken.None);

            Assert.IsTrue(plan.RequiresMtpNative);
        });
    }

    [TestMethod]
    public async Task TestRun_ImportedTUnit_WithoutNativeOptIn_RefusesForTheOptIn()
    {
        var fixture = new ProjectSpec("App", Imported: $"<ItemGroup>{TUnit}</ItemGroup>");

        await RunAsync([fixture], async (workspaceId, _) =>
        {
            var exception = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() =>
                TestRunnerService.PrepareTestRunAsync(workspaceId, "App", filter: null, CancellationToken.None));

            StringAssert.Contains(exception.Message, "global.json");
        }, nativeOptIn: false);
    }

    [TestMethod]
    public async Task TestRun_AuthoredTestProjectWithImportedTUnit_WithoutNativeOptIn_KeepsVsTest()
    {
        var fixture = new ProjectSpec("App", Items: TestSdk, Imported: $"<ItemGroup>{TUnit}</ItemGroup>");

        await RunAsync([fixture], async (workspaceId, _) =>
        {
            var plan = await TestRunnerService.PrepareTestRunAsync(workspaceId, "App", filter: null, CancellationToken.None);

            Assert.IsFalse(plan.RequiresMtpNative);
        }, nativeOptIn: false);
    }

    [TestMethod]
    public async Task TestRun_FilterOnNonTestHeadOfMultiTargetedTUnit_KnowsTheTestHeadsTests()
    {
        const string code = """
            namespace Sample;

            public sealed class Cases
            {
                [TUnit.Core.Test]
                public void Runs() { }
            }
            """;
        var fixture = new ProjectSpec("Multi", Frameworks: "net10.0;netstandard2.0", Code: code,
            Imported: $"""<ItemGroup Condition="'$(TargetFramework)'=='netstandard2.0'">{TUnit}</ItemGroup>""");

        await RunAsync([fixture], async (workspaceId, _) =>
        {
            var plan = await TestRunnerService.PrepareTestRunAsync(
                workspaceId, "Multi(net10.0)", "FullyQualifiedName=Sample.Cases.Runs", CancellationToken.None);

            Assert.AreEqual("/*/Sample/Cases/Runs", plan.TreeNodeFilter);
        });
    }

    [TestMethod]
    public async Task TestRun_RestoredTUnitDeclaringFalse_StaysDiscoverableAndFilterable()
    {
        const string code = """
            namespace Sample;

            public sealed class Cases
            {
                [TUnit.Core.Test]
                public void Runs() { }
            }
            """;
        var fixture = new ProjectSpec("App", Properties: NotTest, Items: TUnit, Code: code,
            Assets: """{"version":3,"libraries":{"TUnit/1.65.38":{"type":"package"}}}""");

        await RunAsync([fixture], async (workspaceId, _) =>
        {
            var status = await WorkspaceManager.GetStatusAsync(workspaceId, CancellationToken.None);
            var plan = await TestRunnerService.PrepareTestRunAsync(
                workspaceId, "App", "FullyQualifiedName=Sample.Cases.Runs", CancellationToken.None);

            Assert.IsTrue(status.Projects.Single().IsTestProject);
            Assert.AreEqual("/*/Sample/Cases/Runs", plan.TreeNodeFilter);
        });
    }

    [TestMethod]
    [DataRow("imported xunit", "using Xunit;")]
    [DataRow("imported nunit", "using NUnit.Framework;")]
    [DataRow("imported property only", "using Microsoft.VisualStudio.TestTools.UnitTesting;")]
    [DataRow("conditioned-out xunit, imported nunit", "using NUnit.Framework;")]
    [DataRow("conditioned-out xunit only", "using Xunit;")]
    public async Task ScaffoldPreview_EvaluatedTestProject_UsesReferencedFramework(string shape, string expectedUsing)
    {
        const string nunit = """<PackageReference Include="NUnit" Version="4.3.2" />""";
        const string conditionedXunit = """<PackageReference Include="xunit" Version="2.9.3" Condition="'$(EnableTests)'=='true'" />""";
        var fixture = shape switch
        {
            "imported xunit" => new ProjectSpec("App", Imported: $"<ItemGroup>{Xunit}</ItemGroup>"),
            "imported nunit" => new ProjectSpec("App", Imported: $"<ItemGroup>{nunit}</ItemGroup>"),
            "imported property only" => new ProjectSpec("App", Imported: "<PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup>"),
            "conditioned-out xunit, imported nunit" => new ProjectSpec("App", Items: conditionedXunit, Imported: $"<ItemGroup>{nunit}</ItemGroup>"),
            "conditioned-out xunit only" => new ProjectSpec("App", Items: conditionedXunit),
            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };

        await RunAsync([fixture with { Code = ScaffoldTarget }], async (workspaceId, _) =>
        {
            var preview = await ScaffoldingService.PreviewScaffoldTestAsync(
                workspaceId, new ScaffoldTestDto("App", "Widget", ReferenceTestFile: string.Empty), CancellationToken.None);

            StringAssert.Contains(preview.Changes.Single().UnifiedDiff, expectedUsing);
        });
    }

    [TestMethod]
    [DataRow("authored")]
    [DataRow("imported")]
    public async Task ScaffoldPreview_TUnitOnlyProject_StaysRefused(string shape)
    {
        var fixture = shape == "authored"
            ? new ProjectSpec("App", Items: TUnit)
            : new ProjectSpec("App", Imported: $"<PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup><ItemGroup>{TUnit}</ItemGroup>");

        await RunAsync([fixture with { Code = ScaffoldTarget }], async (workspaceId, _) =>
        {
            var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                ScaffoldingService.PreviewScaffoldTestAsync(
                    workspaceId, new ScaffoldTestDto("App", "Widget", ReferenceTestFile: string.Empty), CancellationToken.None));

            StringAssert.Contains(exception.Message, "does not appear to be a test project");
        });
    }

    [TestMethod]
    public async Task ScaffoldFirstTestFile_ImportedTestProject_UsesReferencedFramework()
    {
        var library = new ProjectSpec("Lib", Code: ScaffoldTarget);
        var tests = new ProjectSpec("Lib.Tests",
            Items: """<ProjectReference Include="../Lib/Lib.csproj" />""",
            Imported: $"<ItemGroup>{Xunit}</ItemGroup>");

        await RunAsync([library, tests], async (workspaceId, _) =>
        {
            var preview = await ScaffoldingService.PreviewScaffoldFirstTestFileAsync(
                workspaceId, new ScaffoldFirstTestFileDto("Sample.Widget"), CancellationToken.None);

            StringAssert.Contains(preview.Changes.Single().UnifiedDiff, "using Xunit;");
        });
    }

    private const string ScaffoldTarget = "namespace Sample; public sealed class Widget { public int Get() => 1; }";

    private static Task RunAsync(ProjectSpec[] fixtures, Func<string, string, Task> assert, bool nativeOptIn = true) =>
        WithRootAsync(fixtures, async (root, solutionPath) =>
        {
            var workspaceId = (await WorkspaceManager.LoadAsync(solutionPath, CancellationToken.None)).WorkspaceId;
            try
            {
                await assert(workspaceId, root);
            }
            finally
            {
                WorkspaceManager.Close(workspaceId);
            }
        }, nativeOptIn);

    private static async Task WithRootAsync(ProjectSpec[] fixtures, Func<string, string, Task> assert, bool nativeOptIn = true)
    {
        var root = Path.Combine(TestTempRoot.Current, nameof(EvaluatedTestProjectClassificationTests), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        if (nativeOptIn)
        {
            File.WriteAllText(Path.Combine(root, "global.json"), """{ "test": { "runner": "Microsoft.Testing.Platform" } }""");
        }

        foreach (var fixture in fixtures)
        {
            var directory = Path.Combine(root, fixture.Name);
            Directory.CreateDirectory(directory);
            var frameworkElement = fixture.Frameworks.Contains(';') ? "TargetFrameworks" : "TargetFramework";
            File.WriteAllText(Path.Combine(directory, $"{fixture.Name}.csproj"), $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <{frameworkElement}>{fixture.Frameworks}</{frameworkElement}>
                    {fixture.Properties}
                  </PropertyGroup>
                  <ItemGroup>{fixture.Items}</ItemGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(directory, "Directory.Build.props"), $"<Project>{fixture.Imported}</Project>");
            File.WriteAllText(Path.Combine(directory, "Directory.Build.targets"), $"<Project>{fixture.ImportedTargets}</Project>");
            File.WriteAllText(Path.Combine(directory, "Code.cs"), fixture.Code);
            if (fixture.Assets is not null)
            {
                Directory.CreateDirectory(Path.Combine(directory, "obj"));
                File.WriteAllText(Path.Combine(directory, "obj", "project.assets.json"), fixture.Assets);
            }
        }

        var solutionPath = Path.Combine(root, "Fixture.slnx");
        File.WriteAllText(solutionPath,
            $"<Solution>{string.Concat(fixtures.Select(f => $"<Project Path=\"{f.Name}/{f.Name}.csproj\" />"))}</Solution>");
        await assert(root, solutionPath);
    }

    private sealed class WarningLogger : ILogger
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }
}
