using System.Text.Json.Nodes;
using System.Xml.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Helpers;
using RoslynMcp.Roslyn.Services;

namespace RoslynMcp.Tests;

/// <summary>
/// MSBuildWorkspace reports every build event as a failure, so a NuGet restore warning the build
/// replays from <c>project.assets.json</c> arrives like an error. The load reports it as a warning
/// unless the restore or an MSBuild property made it an error.
/// </summary>
[TestClass]
public sealed class WorkspaceRestoreWarningTests : IsolatedWorkspaceTestBase
{
    private const string _vulnerable =
        "Package 'Probe.Package' 1.0.0 has a known high severity vulnerability, https://github.com/advisories/GHSA-0000-0000-0000";

    private const string _notPruned =
        "PackageReference Probe.Package will not be pruned. This package is automatically available and does not need to be referenced explicitly. Remove the PackageReference item.";

    private const string _treatAll = "<MSBuildTreatWarningsAsErrors>true</MSBuildTreatWarningsAsErrors>";

    public TestContext TestContext { get; set; } = null!;

    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    [TestMethod]
    [DataRow("NU1903", _vulnerable, "Warning", "", "Warning")]
    [DataRow("NU1510", _notPruned, "Warning", "", "Warning")]
    [DataRow("NU1903", _vulnerable, "Error", "", "Error")]
    [DataRow("NU1903", _vulnerable, "Warning", _treatAll, "Error")]
    [DataRow("NU1903", _vulnerable, "Warning", "<MSBuildWarningsAsErrors>NU1903</MSBuildWarningsAsErrors>", "Error")]
    [DataRow("NU1903", _vulnerable, "Warning", _treatAll + "<MSBuildWarningsNotAsErrors>NU1903</MSBuildWarningsNotAsErrors>", "Warning")]
    public async Task Load_ReplayedRestoreDiagnostic_ReportsItsEffectiveSeverity(
        string code, string message, string recordedLevel, string properties, string expectedSeverity)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        RecordRestoreDiagnostic(workspace, code, message, recordedLevel, properties);

        var workspaceId = await workspace.LoadAsync(TestContext.CancellationToken);

        var status = await WorkspaceManager.GetStatusAsync(workspaceId, TestContext.CancellationToken);
        var replayed = status.WorkspaceDiagnostics.Where(d => d.Message.Contains(message, StringComparison.Ordinal)).ToArray();
        Assert.AreEqual(1, replayed.Length, Describe(status.WorkspaceDiagnostics));
        Assert.AreEqual(expectedSeverity, replayed[0].Severity, Describe(status.WorkspaceDiagnostics));
        Assert.AreEqual(
            expectedSeverity == "Warning",
            WorkspaceStatusSummaryDto.From(status).IsReady,
            Describe(status.WorkspaceDiagnostics));
    }

    [TestMethod]
    public async Task ForkAdmissionLoad_WithRestoreWarning_IsNotRefused()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        RecordRestoreDiagnostic(workspace, "NU1903", _vulnerable, "Warning", properties: "");
        var diagnostics = new WorkspaceDiagnosticsSink(20);

        var (loaded, lease) = await WorkspaceUnsupportedProjectTests.CreateAdmittedLoader().CreateAndOpenAsync(
            "fork-restore-warning", workspace.SolutionPath, globalProperties: null, diagnostics,
            NullLogger.Instance, TestContext.CancellationToken);
        using (loaded)
        using (lease)
        {
            Assert.IsTrue(diagnostics.Queue.All(d => d.Severity == "Warning"), Describe(diagnostics.Queue));
        }
    }

    [TestMethod]
    public async Task ForkAdmissionLoad_WithPromotedRestoreWarning_IsRefused()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        RecordRestoreDiagnostic(workspace, "NU1903", _vulnerable, "Warning", _treatAll);

        await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(
            () => WorkspaceUnsupportedProjectTests.CreateAdmittedLoader().CreateAndOpenAsync(
                "fork-promoted-warning", workspace.SolutionPath, globalProperties: null,
                new WorkspaceDiagnosticsSink(0), NullLogger.Instance, TestContext.CancellationToken));
    }

    private const string _recorded =
        "{\"logs\":[{\"code\":\"NU1903\",\"level\":\"Warning\",\"message\":\"" + _vulnerable + "\"}]}";

    private const string _promotedForOneFramework =
        "<PropertyGroup Condition=\"'$(TargetFramework)' == 'net9.0'\"><MSBuildWarningsAsErrors>NU1903</MSBuildWarningsAsErrors></PropertyGroup>";

    [TestMethod]
    [DataRow("", _recorded, _vulnerable, true)]
    [DataRow(_promotedForOneFramework, _recorded, _vulnerable, false)]
    [DataRow("", _recorded, "Task activation failed.", false)]
    [DataRow("", "not json", _vulnerable, false)]
    public async Task IsRestoreWarning_RequiresARecordedUnpromotedWarning(
        string projectContent, string assets, string body, bool expected)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var projectPath = workspace.GetPath("Multi", "Multi.csproj");
        Directory.CreateDirectory(workspace.GetPath("Multi", "obj"));
        File.WriteAllText(projectPath,
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFrameworks>net10.0;net9.0</TargetFrameworks></PropertyGroup>"
            + projectContent + "</Project>");
        File.WriteAllText(workspace.GetPath("Multi", "obj", "project.assets.json"), assets);
        using var warnings = new RestoreWarningDiagnostics([projectPath], new Dictionary<string, string>());

        var actual = warnings.IsRestoreWarning($"Msbuild failed when processing the file '{projectPath}' with message: {body}");

        Assert.AreEqual(expected, actual);
    }

    [TestMethod]
    public void IsRestoreWarning_CancelledBeforeReadingAProject_Throws()
    {
        var projectPath = Path.Combine(Path.GetTempPath(), "Cancelled.csproj");
        using var warnings = new RestoreWarningDiagnostics([projectPath], new Dictionary<string, string>());

        Assert.ThrowsExactly<OperationCanceledException>(() => warnings.IsRestoreWarning(
            $"Msbuild failed when processing the file '{projectPath}' with message: {_vulnerable}",
            new CancellationToken(canceled: true)));
    }

    /// <summary>
    /// Adds one log entry to SampleLib's restore output, which the SDK replays during the load, and
    /// the given MSBuild properties to its project file.
    /// </summary>
    private static void RecordRestoreDiagnostic(
        IsolatedWorkspaceScope workspace, string code, string message, string level, string properties)
    {
        var projectPath = workspace.GetPath("SampleLib", "SampleLib.csproj");
        if (properties.Length > 0)
        {
            var project = XDocument.Load(projectPath);
            project.Root!.Add(XElement.Parse($"<PropertyGroup>{properties}</PropertyGroup>"));
            project.Save(projectPath);
        }

        var assetsPath = workspace.GetPath("SampleLib", "obj", "project.assets.json");
        var assets = JsonNode.Parse(File.ReadAllText(assetsPath))!.AsObject();
        assets["logs"] = new JsonArray(new JsonObject
        {
            ["code"] = code,
            ["level"] = level,
            ["warningLevel"] = 1,
            ["message"] = message,
            ["libraryId"] = "Probe.Package",
            ["targetGraphs"] = new JsonArray("net10.0"),
        });
        File.WriteAllText(assetsPath, assets.ToJsonString());
    }

    private static string Describe(IEnumerable<DiagnosticDto> diagnostics) =>
        string.Join(Environment.NewLine, diagnostics.Select(d => $"[{d.Severity}] {d.Id}: {d.Message}"));
}
