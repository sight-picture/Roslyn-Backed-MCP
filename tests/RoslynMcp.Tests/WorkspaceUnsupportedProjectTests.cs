using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Helpers;
using RoslynMcp.Roslyn.Services;

namespace RoslynMcp.Tests;

/// <summary>
/// A solution project Roslyn refuses by file extension (WiX, C++, shared items) is reported as a
/// skipped project at <c>Info</c>; every other load failure keeps its severity.
/// </summary>
[TestClass]
public sealed class WorkspaceUnsupportedProjectTests : IsolatedWorkspaceTestBase
{
    // Shared-items projects need an explicit type in a .slnx: the serializer does not know the extension.
    private const string _sharedItemsProjectType = "8BC9CEB8-8B4A-11D0-8D11-00A0C91BC942";

    public TestContext TestContext { get; set; } = null!;

    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    [TestMethod]
    public async Task Load_SolutionWithUnsupportedProjects_SkipsAtInfoAndStaysReady()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        // The earlier ".proj" in the directory name must not be taken for the project path.
        var installer = AddProject(workspace, "x.proj dir's/Set up/Setup.wixproj", "<Project />");
        var sharedItems = AddProject(workspace, "Shared/Shared.VcxItems", "<Project />", _sharedItemsProjectType);

        var workspaceId = await workspace.LoadAsync(TestContext.CancellationToken);
        await AssertSkippedAsync();

        await workspace.ReloadAsync(TestContext.CancellationToken);
        await AssertSkippedAsync();

        async Task AssertSkippedAsync()
        {
            var status = await WorkspaceManager.GetStatusAsync(workspaceId, TestContext.CancellationToken);
            var summary = WorkspaceStatusSummaryDto.From(status);
            Assert.AreEqual(0, summary.WorkspaceErrorCount, Describe(status.WorkspaceDiagnostics));
            Assert.IsTrue(summary.IsReady, Describe(status.WorkspaceDiagnostics));
            AssertSkipped(status.WorkspaceDiagnostics, installer, sharedItems);

            var filtered = await DiagnosticService.GetDiagnosticsAsync(
                workspaceId, projectFilter: null, fileFilter: installer, severityFilter: null,
                diagnosticIdFilter: null, ct: TestContext.CancellationToken);
            Assert.HasCount(1, filtered.WorkspaceDiagnostics, Describe(filtered.WorkspaceDiagnostics));
            AssertSkipped(filtered.WorkspaceDiagnostics, installer);
            Assert.IsNull(filtered.WorkspaceDiagnostics[0].Location);
            Assert.AreEqual(1, filtered.TotalInfo);
        }
    }

    [TestMethod]
    public async Task Load_RealFailuresBesideWixproj_StayErrors()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var installer = AddProject(workspace, "Installer/Installer.wixproj", "<Project />");
        var broken = AddProject(workspace, "Broken/Broken.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup></Project>");
        var missing = AddProject(workspace, "Gone/Setup.wixproj", content: null);

        var workspaceId = await workspace.LoadAsync(TestContext.CancellationToken);

        var status = await WorkspaceManager.GetStatusAsync(workspaceId, TestContext.CancellationToken);
        var errors = status.WorkspaceDiagnostics.Where(diagnostic => diagnostic.Severity == "Error").ToArray();
        Assert.AreEqual(2, errors.Length, Describe(status.WorkspaceDiagnostics));
        Assert.AreEqual(1, errors.Count(error => error.Message.Contains(broken, StringComparison.OrdinalIgnoreCase)));
        Assert.AreEqual(1, errors.Count(error => error.Message.Contains(missing, StringComparison.OrdinalIgnoreCase)));
        AssertSkipped(status.WorkspaceDiagnostics, installer);
    }

    [TestMethod]
    public async Task Load_ConsumedUnbuiltOutput_StaysError_UnrelatedSkipIsInfo()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var native = await AddConsumedUnbuiltNativeProjectAsync(workspace);
        var installer = AddProject(workspace, "Installer/Installer.wixproj", "<Project />");

        var workspaceId = await workspace.LoadAsync(TestContext.CancellationToken);

        var status = await WorkspaceManager.GetStatusAsync(workspaceId, TestContext.CancellationToken);
        var summary = WorkspaceStatusSummaryDto.From(status);
        var errors = status.WorkspaceDiagnostics.Where(diagnostic => diagnostic.Severity == "Error").ToArray();
        // One refusal for the solution entry, one for the ProjectReference.
        Assert.AreEqual(2, errors.Length, Describe(status.WorkspaceDiagnostics));
        Assert.IsTrue(errors.All(error => error.Message.Contains(native, StringComparison.OrdinalIgnoreCase)),
            Describe(status.WorkspaceDiagnostics));
        Assert.IsFalse(summary.IsReady);
        AssertSkipped(status.WorkspaceDiagnostics, installer);
    }

    [TestMethod]
    public async Task ForkAdmissionLoad_WithWixproj_IsNotRefused()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var installer = AddProject(workspace, "Installer/Installer.wixproj", "<Project />");
        var diagnostics = new WorkspaceDiagnosticsSink(20);

        var (loaded, lease) = await CreateAdmittedLoader().CreateAndOpenAsync(
            "fork-unsupported", workspace.SolutionPath, globalProperties: null, diagnostics,
            NullLogger.Instance, TestContext.CancellationToken);
        using (loaded)
        using (lease)
        {
            AssertSkipped([.. diagnostics.Queue], installer);
        }
    }

    [TestMethod]
    public async Task ForkAdmissionLoad_ConsumedUnbuiltOutput_IsRefused()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        await AddConsumedUnbuiltNativeProjectAsync(workspace);

        await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() => CreateAdmittedLoader().CreateAndOpenAsync(
            "fork-consumed", workspace.SolutionPath, globalProperties: null, new WorkspaceDiagnosticsSink(0),
            NullLogger.Instance, TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task FindSkippedProjectPath_OtherMessageNamingProject_ReturnsNull()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var installer = AddProject(workspace, "Installer/Installer.wixproj", "<Project />");
        using var empty = new AdhocWorkspace();
        using var msbuild = MSBuildWorkspace.Create();
        var refusal = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => msbuild.OpenProjectAsync(installer, cancellationToken: TestContext.CancellationToken));

        var skipped = await UnsupportedProjectDiagnostic.FindSkippedProjectPathAsync(
            refusal.Message, empty.CurrentSolution, TestContext.CancellationToken);
        var other = await UnsupportedProjectDiagnostic.FindSkippedProjectPathAsync(
            $"Msbuild failed when processing the file '{installer}' with message: boom",
            empty.CurrentSolution, TestContext.CancellationToken);

        Assert.AreEqual(installer, skipped);
        Assert.IsNull(other);
    }

    internal static WorkspaceSessionLoader CreateAdmittedLoader() => new()
    {
        AdmissionFactoryForTesting = _ => ValueTask.FromResult<IWorkspaceAdmissionLifetime?>(
            new WorkspaceOwnedResourceCleanupTests.FakeAdmissionLifetime()),
    };

    /// <summary>A C++-style project whose output a C# project needs and which was never built.</summary>
    private async Task<string> AddConsumedUnbuiltNativeProjectAsync(IsolatedWorkspaceScope workspace)
    {
        var native = AddProject(workspace, "Native/Native.vcxproj", """
            <Project DefaultTargets="Build">
              <PropertyGroup><TargetPath>$(MSBuildThisFileDirectory)out/Native.dll</TargetPath></PropertyGroup>
              <Target Name="Build" />
              <Target Name="GetTargetPath" Returns="$(TargetPath)" />
            </Project>
            """);
        var consumer = AddProject(workspace, "NativeConsumer/NativeConsumer.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="..\Native\Native.vcxproj" /></ItemGroup>
            </Project>
            """);

        var restore = await DotnetCommandRunner.RunAsync(
            workspace.RootPath, consumer, ["restore", consumer, "--nologo"], TestContext.CancellationToken);
        Assert.IsTrue(restore.Succeeded, $"StdOut={restore.StdOut} StdErr={restore.StdErr}");
        return native;
    }

    /// <summary>Lists a project in the copied solution; a null <paramref name="content"/> leaves its file missing.</summary>
    private static string AddProject(
        IsolatedWorkspaceScope workspace, string relativePath, string? content, string? projectType = null)
    {
        var projectPath = Path.GetFullPath(workspace.GetPath(relativePath.Split('/')));
        if (content is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(projectPath)!);
            File.WriteAllText(projectPath, content);
        }

        var solution = XDocument.Load(workspace.SolutionPath);
        var entry = new XElement("Project", new XAttribute("Path", relativePath));
        if (projectType is not null)
            entry.Add(new XAttribute("Type", projectType));
        solution.Root!.Add(entry);
        solution.Save(workspace.SolutionPath);
        return projectPath;
    }

    private static void AssertSkipped(IReadOnlyList<DiagnosticDto> diagnostics, params string[] projectPaths)
    {
        var skipped = diagnostics.Where(diagnostic => diagnostic.Severity == "Info").ToArray();
        CollectionAssert.AreEquivalent(
            projectPaths,
            skipped.Select(diagnostic => diagnostic.FilePath).ToArray(),
            Describe(diagnostics));
        Assert.IsTrue(skipped.All(diagnostic => diagnostic.Id == "WORKSPACE_FAILURE"), Describe(diagnostics));
    }

    private static string Describe(IEnumerable<DiagnosticDto> diagnostics) =>
        string.Join(Environment.NewLine, diagnostics.Select(d => $"[{d.Severity}] {d.Id} {d.FilePath}: {d.Message}"));
}
