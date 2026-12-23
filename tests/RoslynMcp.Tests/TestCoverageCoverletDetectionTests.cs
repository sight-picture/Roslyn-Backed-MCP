using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// <c>coverlet.collector</c> membership comes from the evaluated <c>PackageReference</c> items of each
/// test project, not from the authored project XML.
/// </summary>
[TestClass]
public sealed class TestCoverageCoverletDetectionTests : TestBase
{
    private const string CoverletReference = """<PackageReference Include="coverlet.collector" Version="6.0.4" />""";

    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    /// <summary>Breaks when membership is read from the project file text.</summary>
    [TestMethod]
    [DataRow(CoverletReference, "", true, DisplayName = "inherited from Directory.Build.props")]
    [DataRow("", """<PackageReference Include="coverlet.collector" Version="6.0.4" Condition="false" />""", false,
        DisplayName = "conditioned out")]
    public async Task Partition_UsesEvaluatedPackageReferences(
        string propsReference, string projectReference, bool expectCoverlet)
    {
        await RunWithSolutionAsync(
            propsReference,
            [("Sample.Tests/Sample.Tests.csproj", projectReference)],
            (status, partition) =>
            {
                Assert.HasCount(expectCoverlet ? 1 : 0, partition.WithCoverlet);
                Assert.HasCount(expectCoverlet ? 0 : 1, partition.WithoutCoverlet);
            });
    }

    /// <summary>Breaks when a project is evaluated by name alone: both resolve to the first match.</summary>
    [TestMethod]
    public async Task Partition_SameNamedProjects_ClassifiesEachByItsOwnFile()
    {
        await RunWithSolutionAsync(
            propsReference: "",
            [("a/Dup.Tests.csproj", ""), ("b/Dup.Tests.csproj", CoverletReference)],
            (status, partition) =>
            {
                Assert.HasCount(2, status.Projects);
                var covered = Assert.ContainsSingle(partition.WithCoverlet);
                Assert.AreEqual("b", Path.GetFileName(Path.GetDirectoryName(covered.FilePath)));
                CollectionAssert.AreEqual(new[] { "Dup.Tests" }, partition.WithoutCoverlet.ToArray());
            });
    }

    private static async Task RunWithSolutionAsync(
        string propsReference,
        (string RelativePath, string Reference)[] projects,
        Action<RoslynMcp.Core.Models.WorkspaceStatusDto, TestCoverageCoordinator.TestProjectPartition> assert)
    {
        var root = Path.Combine(TestTempRoot.Current, "CoverletDetection", Guid.NewGuid().ToString("N"));
        string? workspaceId = null;
        await FixtureCleanupScope.RunAsync(
            async () =>
            {
                Directory.CreateDirectory(root);
                File.WriteAllText(
                    Path.Combine(root, "Directory.Build.props"),
                    $"<Project><ItemGroup>{propsReference}</ItemGroup></Project>");
                foreach (var (relativePath, reference) in projects)
                {
                    var projectPath = Path.Combine(root, relativePath);
                    Directory.CreateDirectory(Path.GetDirectoryName(projectPath)!);
                    File.WriteAllText(
                        projectPath,
                        $"""
                        <Project Sdk="Microsoft.NET.Sdk">
                          <PropertyGroup>
                            <TargetFramework>net10.0</TargetFramework>
                          </PropertyGroup>
                          <ItemGroup>
                            <PackageReference Include="Microsoft.NET.Test.Sdk" Version="18.0.0" />
                            {reference}
                          </ItemGroup>
                        </Project>
                        """);
                }

                var solutionPath = Path.Combine(root, "Sample.slnx");
                // One solution folder per project: .slnx rejects a repeated project name in the same folder.
                var folders = projects.Select(p =>
                    $"<Folder Name=\"/{Path.GetDirectoryName(p.RelativePath)}/\"><Project Path=\"{p.RelativePath}\" /></Folder>");
                File.WriteAllText(solutionPath, $"<Solution>{string.Concat(folders)}</Solution>");

                workspaceId = (await WorkspaceManager.LoadAsync(solutionPath, CancellationToken.None)).WorkspaceId;
                var status = await WorkspaceManager.GetStatusAsync(workspaceId, CancellationToken.None);
                assert(status, await TestCoverageCoordinator.PartitionTestProjectsByCoverletAsync(
                    status, projectName: null, MsBuildEvaluationService, CancellationToken.None));
            },
            CleanupFailureCollector.FromAction(() =>
            {
                if (workspaceId is not null)
                    WorkspaceManager.Close(workspaceId);
            }),
            CleanupFailureCollector.FromAction(() => TestFixtureFileSystem.DeleteDirectoryIfExists(root)));
    }
}
