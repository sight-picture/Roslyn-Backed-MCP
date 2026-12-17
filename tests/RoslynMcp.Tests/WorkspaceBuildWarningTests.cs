using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

[TestClass]
public sealed class WorkspaceBuildWarningTests : IsolatedWorkspaceTestBase
{
    private const string _plainWarningText = "plain task warning";
    private const string _sdkWarningSubstring =
        "Task failed: Unable to locate repository with working directory that contains directory 'C:\\detached'.";
    private const string _tempBuildLogRootName = "RoslynMcpBuildLogs";

    public TestContext TestContext { get; set; } = null!;

    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    [TestMethod]
    [DataRow("Warning", "ABC1", _plainWarningText, "", "Warning")]
    [DataRow("Warning", "", _plainWarningText, "", "Warning")]
    [DataRow("Warning", "ABC1", _plainWarningText, "<TreatWarningsAsErrors>true</TreatWarningsAsErrors>", "Warning")]
    [DataRow("Error", "ABC1", _plainWarningText, "", "Error")]
    [DataRow("Error", "ERR1", _sdkWarningSubstring, "", "Error")]
    [DataRow("Warning", "ABC1", _plainWarningText, "<MSBuildTreatWarningsAsErrors>true</MSBuildTreatWarningsAsErrors>", "Error")]
    [DataRow("Warning", "ABC1", _plainWarningText, "<WarningsAsErrors>ABC1</WarningsAsErrors>", "Error")]
    [DataRow("Warning", "ABC1", _plainWarningText, "<MSBuildWarningsAsErrors>ABC1</MSBuildWarningsAsErrors>", "Error")]
    [DataRow("Warning", "ABC1", _plainWarningText,
        "<MSBuildTreatWarningsAsErrors>true</MSBuildTreatWarningsAsErrors><WarningsNotAsErrors>ABC1</WarningsNotAsErrors>",
        "Warning")]
    public async Task Load_BuildTaskDiagnostic_ReportsEffectiveSeverityAndReadiness(
        string elementName, string code, string text, string properties, string expectedSeverity)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        AddBuildTaskDiagnostic(workspace.GetPath("SampleLib", "SampleLib.csproj"), elementName, code, text, properties);

        var workspaceId = await workspace.LoadAsync(TestContext.CancellationToken);
        await AssertDiagnosticAsync();

        await workspace.ReloadAsync(TestContext.CancellationToken);
        await AssertDiagnosticAsync();

        async Task AssertDiagnosticAsync()
        {
            var status = await WorkspaceManager.GetStatusAsync(workspaceId, TestContext.CancellationToken);
            var matched = status.WorkspaceDiagnostics
                .Where(d => d.Message.Contains(text, StringComparison.Ordinal))
                .ToArray();
            Assert.AreEqual(1, matched.Length, Describe(status.WorkspaceDiagnostics));
            Assert.AreEqual(expectedSeverity, matched[0].Severity, Describe(status.WorkspaceDiagnostics));
            Assert.AreEqual(
                expectedSeverity == "Warning",
                WorkspaceStatusSummaryDto.From(status).IsReady,
                Describe(status.WorkspaceDiagnostics));
        }
    }

    [TestMethod]
    public async Task Load_DirectCsprojWithBuildWarning_ReportsWarningAndReady()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var projectPath = workspace.GetPath("SampleLib", "SampleLib.csproj");
        AddBuildTaskDiagnostic(projectPath, "Warning", "ABC1", _plainWarningText, properties: "");

        var status = await WorkspaceManager.LoadAsync(projectPath, TestContext.CancellationToken);
        try
        {
            var matched = status.WorkspaceDiagnostics
                .Where(d => d.Message.Contains(_plainWarningText, StringComparison.Ordinal))
                .ToArray();
            Assert.AreEqual(1, matched.Length, Describe(status.WorkspaceDiagnostics));
            Assert.AreEqual("Warning", matched[0].Severity, Describe(status.WorkspaceDiagnostics));
            Assert.IsTrue(WorkspaceStatusSummaryDto.From(status).IsReady, Describe(status.WorkspaceDiagnostics));
        }
        finally
        {
            WorkspaceManager.Close(status.WorkspaceId);
        }
    }

    [TestMethod]
    public async Task Load_NonEnglishUiCulture_BuildWarningStillClassifiedAsWarning()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        AddBuildTaskDiagnostic(
            workspace.GetPath("SampleLib", "SampleLib.csproj"),
            "Warning",
            "ABC1",
            _plainWarningText,
            properties: "");

        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            var german = CultureInfo.GetCultureInfo("de-DE");
            CultureInfo.CurrentCulture = german;
            CultureInfo.CurrentUICulture = german;

            var workspaceId = await workspace.LoadAsync(TestContext.CancellationToken);
            var status = await WorkspaceManager.GetStatusAsync(workspaceId, TestContext.CancellationToken);
            var matched = status.WorkspaceDiagnostics
                .Where(d => d.Message.Contains(_plainWarningText, StringComparison.Ordinal))
                .ToArray();
            Assert.AreEqual(1, matched.Length, Describe(status.WorkspaceDiagnostics));
            Assert.AreEqual("Warning", matched[0].Severity, Describe(status.WorkspaceDiagnostics));
            Assert.IsTrue(WorkspaceStatusSummaryDto.From(status).IsReady, Describe(status.WorkspaceDiagnostics));
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    [TestMethod]
    public async Task ForkAdmissionLoad_WithBuildWarning_IsNotRefused()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        AddBuildTaskDiagnostic(
            workspace.GetPath("SampleLib", "SampleLib.csproj"),
            "Warning",
            "ABC1",
            _plainWarningText,
            properties: "");
        var diagnostics = new WorkspaceDiagnosticsSink(20);

        var (loaded, lease) = await WorkspaceUnsupportedProjectTests.CreateAdmittedLoader().CreateAndOpenAsync(
            "fork-build-warning",
            workspace.SolutionPath,
            globalProperties: null,
            diagnostics,
            NullLogger.Instance,
            TestContext.CancellationToken);
        using (loaded)
        using (lease)
        {
            var matched = diagnostics.Queue
                .Where(d => d.Message.Contains(_plainWarningText, StringComparison.Ordinal))
                .ToArray();
            Assert.AreEqual(1, matched.Length, Describe(diagnostics.Queue));
            Assert.IsTrue(diagnostics.Queue.All(d => d.Severity == "Warning"), Describe(diagnostics.Queue));
        }
    }

    [TestMethod]
    [DataRow("Error", "", false)]
    [DataRow("Warning", "<MSBuildTreatWarningsAsErrors>true</MSBuildTreatWarningsAsErrors>", false)]
    [DataRow("Warning", "<WarningsAsErrors>ABC1</WarningsAsErrors>", false)]
    [DataRow("Warning", "", true)]
    public async Task ForkAdmissionLoad_WithBuildErrorOrPromotedWarning_IsRefused(
        string elementName, string properties, bool multiTargetSingleHeadPromotion)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var projectPath = workspace.GetPath("SampleLib", "SampleLib.csproj");
        if (multiTargetSingleHeadPromotion)
        {
            AddMultiTargetSingleHeadPromotionWarning(workspace, projectPath, "ABC1", _plainWarningText);
            var restore = await DotnetCommandRunner.RunAsync(
                workspace.RootPath,
                workspace.RootPath,
                ["restore", workspace.SolutionPath, "--nologo"],
                TestContext.CancellationToken);
            Assert.IsTrue(restore.Succeeded, $"StdOut={restore.StdOut} StdErr={restore.StdErr}");
        }
        else
        {
            AddBuildTaskDiagnostic(projectPath, elementName, "ABC1", _plainWarningText, properties);
        }

        await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(
            () => WorkspaceUnsupportedProjectTests.CreateAdmittedLoader().CreateAndOpenAsync(
                "fork-build-error",
                workspace.SolutionPath,
                globalProperties: null,
                new WorkspaceDiagnosticsSink(0),
                NullLogger.Instance,
                TestContext.CancellationToken));
    }

    [TestMethod]
    [DoNotParallelize] // snapshots process-shared %TEMP%/RoslynMcpBuildLogs while other parallel tests load workspaces
    public async Task Load_CleansUpTemporaryBuildLogDirectory_OnSuccessAndFailure()
    {
        var logRoot = Path.Combine(Path.GetTempPath(), _tempBuildLogRootName);
        var before = SnapshotDirectories(logRoot);

        await using (var successWorkspace = CreateIsolatedWorkspaceCopy())
        {
            AddBuildTaskDiagnostic(
                successWorkspace.GetPath("SampleLib", "SampleLib.csproj"),
                "Warning",
                "ABC1",
                _plainWarningText,
                properties: "");
            _ = await successWorkspace.LoadAsync(TestContext.CancellationToken);
        }

        CollectionAssert.AreEquivalent(before, SnapshotDirectories(logRoot));

        await using (var failingWorkspace = CreateIsolatedWorkspaceCopy())
        {
            AddBuildTaskDiagnostic(
                failingWorkspace.GetPath("SampleLib", "SampleLib.csproj"),
                "Error",
                "ABC1",
                _plainWarningText,
                properties: "");
            await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(
                () => WorkspaceUnsupportedProjectTests.CreateAdmittedLoader().CreateAndOpenAsync(
                    "cleanup-failure-probe",
                    failingWorkspace.SolutionPath,
                    globalProperties: null,
                    new WorkspaceDiagnosticsSink(16),
                    NullLogger.Instance,
                    TestContext.CancellationToken));
        }

        CollectionAssert.AreEquivalent(before, SnapshotDirectories(logRoot));
    }

    [TestMethod]
    [DataRow("2024-11-05", "2024-11-05")]
    [DataRow("2025-11-25", "2025-11-25")]
    [DataRow(null, "2026-07-28")]
    public async Task Wire_WorkspaceLoadWithBuildWarning_ReportsReadyAcrossBothProtocolEras(
        string? requestedProtocol, string expectedProtocol)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        AddBuildTaskDiagnostic(
            workspace.GetPath("SampleLib", "SampleLib.csproj"),
            "Warning",
            "ABC1",
            _plainWarningText,
            properties: "");

        await using var harness = await ProductionParityMcpHarness.CreateAsync(
            $"build-warning-{expectedProtocol}",
            requestedProtocol,
            services => services.AddSingleton(new SecurityOptions { SanctionedRoots = [workspace.RootPath] }));
        Assert.AreEqual(expectedProtocol, harness.Client.NegotiatedProtocolVersion);

        var prior = harness.RawServerMessages.Count;
        var result = await harness.Client.CallToolAsync(
            "workspace_load",
            new Dictionary<string, object?> { ["path"] = workspace.SolutionPath },
            cancellationToken: TestContext.CancellationToken);
        Assert.IsFalse(result.IsError is true);

        var frame = harness.RawServerMessages.Skip(prior)
            .Select(raw => JsonNode.Parse(raw))
            .OfType<JsonObject>()
            .Single(message => message["result"] is not null || message["error"] is not null);
        Assert.IsNull(frame["error"]);
        var wireResult = Assert.IsInstanceOfType<JsonObject>(frame["result"]);
        Assert.IsFalse(wireResult["isError"]?.GetValue<bool>() is true);
        if (expectedProtocol == "2026-07-28")
        {
            Assert.AreEqual("complete", wireResult["resultType"]?.GetValue<string>());
        }

        var payloadText = wireResult["content"]![0]!["text"]!.GetValue<string>();
        using var payload = JsonDocument.Parse(payloadText);
        var root = payload.RootElement;
        Assert.IsTrue(root.GetProperty("isLoaded").GetBoolean(), payloadText);
        Assert.IsTrue(root.GetProperty("isReady").GetBoolean(), payloadText);
        Assert.AreEqual(0, root.GetProperty("workspaceErrorCount").GetInt32(), payloadText);
        Assert.IsGreaterThanOrEqualTo(1, root.GetProperty("workspaceWarningCount").GetInt32(), payloadText);

        var workspaceId = root.GetProperty("workspaceId").GetString()!;
        var statusResult = await harness.Client.CallToolAsync(
            "workspace_status",
            new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["verbose"] = true },
            cancellationToken: TestContext.CancellationToken);
        Assert.IsFalse(statusResult.IsError is true);
        var statusText = ((TextContentBlock)statusResult.Content[0]).Text;
        using var statusDoc = JsonDocument.Parse(statusText);
        var diagnostics = statusDoc.RootElement.GetProperty("workspaceDiagnostics").EnumerateArray().ToArray();
        var warning = diagnostics.Single(d =>
            d.GetProperty("message").GetString()!.Contains(_plainWarningText, StringComparison.Ordinal));
        Assert.AreEqual("WORKSPACE_FAILURE", warning.GetProperty("id").GetString());
        Assert.AreEqual("Warning", warning.GetProperty("severity").GetString());
        Assert.AreEqual("Workspace", warning.GetProperty("category").GetString());
    }

    private static void AddBuildTaskDiagnostic(
        string projectPath, string elementName, string code, string text, string properties)
    {
        var project = XDocument.Load(projectPath);
        project.Root!.Add(XElement.Parse(
            $"<PropertyGroup><EnableSourceControlManagerQueries>false</EnableSourceControlManagerQueries>{properties}</PropertyGroup>"));

        var taskElement = new XElement(elementName, new XAttribute("Text", text));
        if (code.Length > 0)
        {
            taskElement.SetAttributeValue("Code", code);
        }

        project.Root!.Add(new XElement("Target",
            new XAttribute("Name", "EmitBuildDiagnosticProbe"),
            new XAttribute("BeforeTargets", "CoreCompile"),
            taskElement));
        project.Save(projectPath);
    }

    private static void AddMultiTargetSingleHeadPromotionWarning(
        IsolatedWorkspaceScope workspace, string projectPath, string code, string text)
    {
        var project = XDocument.Load(projectPath);
        var targetFramework = project.Root!.Descendants("TargetFramework").FirstOrDefault();
        if (targetFramework is not null)
        {
            targetFramework.Name = "TargetFrameworks";
            targetFramework.Value = "net10.0;net9.0";
        }
        else
        {
            project.Root.Add(new XElement("PropertyGroup", new XElement("TargetFrameworks", "net10.0;net9.0")));
        }

        project.Root.Add(new XElement("PropertyGroup",
            new XElement("EnableSourceControlManagerQueries", "false")));
        project.Root.Add(new XElement("PropertyGroup",
            new XAttribute("Condition", "'$(TargetFramework)' == 'net9.0'"),
            new XElement("WarningsAsErrors", code)));
        project.Root.Add(new XElement("Target",
            new XAttribute("Name", "EmitBuildDiagnosticProbe"),
            new XAttribute("BeforeTargets", "CoreCompile"),
            new XElement("Warning", new XAttribute("Code", code), new XAttribute("Text", text))));
        project.Save(projectPath);

        var consumer9Dir = workspace.GetPath("SampleApp9");
        Directory.CreateDirectory(consumer9Dir);
        var consumer9Path = Path.Combine(consumer9Dir, "SampleApp9.csproj");
        File.WriteAllText(consumer9Path, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net9.0</TargetFramework>
                <EnableSourceControlManagerQueries>false</EnableSourceControlManagerQueries>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="..\SampleLib\SampleLib.csproj" />
              </ItemGroup>
            </Project>
            """);
        var solution = XDocument.Load(workspace.SolutionPath);
        solution.Root!.Add(new XElement("Project", new XAttribute("Path", "SampleApp9/SampleApp9.csproj")));
        solution.Save(workspace.SolutionPath);
    }

    private static string[] SnapshotDirectories(string root) =>
        Directory.Exists(root)
            ? Directory.GetDirectories(root)
            : [];

    private static string Describe(IEnumerable<DiagnosticDto> diagnostics) =>
        string.Join(Environment.NewLine, diagnostics.Select(d => $"[{d.Severity}] {d.Id}: {d.Message}"));
}
