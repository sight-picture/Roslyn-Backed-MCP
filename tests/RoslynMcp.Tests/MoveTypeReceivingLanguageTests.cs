using System.Text.Json;
using System.Xml.Linq;
using RoslynMcp.Core.Services;
using RoslynMcp.Host.Stdio.Tools;
using RoslynMcp.Roslyn.Services;
using static RoslynMcp.Tests.TestInfrastructure.InterfaceExtractionTestContext;

namespace RoslynMcp.Tests;

/// <summary>
/// The receiving project's preprocessor symbols and language version decide whether move_type_to_project_preview may
/// store a token.
/// </summary>
[TestClass]
public sealed class MoveTypeReceivingLanguageTests : IsolatedWorkspaceTestBase
{
    private const string SingleFramework = "net10.0";
    private const string BothFrameworks = "net8.0;net10.0";
    private const string CompiledOut = "compiled out";
    private const string Guarded = "namespace Src\n{\n#if PROBE\n    public class Moved { }\n#endif\n}\n";

    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    [TestMethod]
    [DataRow(Guarded)]
    [DataRow("namespace Src;\n\n#if PROBE\npublic class Moved { }\n#endif\n")]
    public async Task RefusesADeclarationCompiledOutInTheSelectedHead(string source)
    {
        await using var workspace = await CreateAsync(SingleFramework, SingleFramework, source,
            sourceProperties: [Defines("PROBE")]);

        await AssertRefusesAsync(workspace, "Dst", CompiledOut, "Dst");
    }

    [TestMethod]
    public async Task RefusesADeclarationCompiledOutInTheHeadTheSourceBuildsAgainst()
    {
        // Nothing in the source uses the type, so the compile gate has no error to report.
        await using var workspace = await CreateAsync(SingleFramework, BothFrameworks, Guarded,
            sourceProperties: [Defines("PROBE")], targetProperties: [Defines("PROBE", "net8.0")]);

        await AssertRefusesAsync(workspace, "Dst(net8.0)", CompiledOut, "Dst(net10.0)");
    }

    [TestMethod]
    public async Task AllowsADeclarationCompiledOutOnlyInAHeadNoSourceBuildsAgainst()
    {
        await using var workspace = await CreateAsync(SingleFramework, BothFrameworks, Guarded,
            sourceProperties: [Defines("PROBE")], targetProperties: [Defines("PROBE", "net10.0")]);

        await AssertStoresAsync(workspace, "Dst(net10.0)");
    }

    [TestMethod]
    public async Task AllowsAMoveWhenAnotherSourceHeadDeclaresTheNameInADifferentFile()
    {
        await using var workspace = await CreateAsync(BothFrameworks, BothFrameworks,
            "namespace Src\n{\n#if NET8_0\n    public class Moved { }\n#endif\n}\n",
            otherSource: "namespace Src\n{\n#if NET10_0\n    public class Moved { }\n#endif\n}\n");

        await AssertStoresAsync(workspace, "Dst(net8.0)");
    }

    [TestMethod]
    public async Task StoresNoTokenWhenTheReceiverSwitchesOnADisabledNeighbouringNamespace()
    {
        await using var workspace = await CreateAsync(SingleFramework, SingleFramework,
            "#if !DST\nnamespace Sub { public class Helper { } }\n#endif\npublic class Moved { }\n",
            sourceProperties: [Defines("DST")]);
        var store = new PreviewStore();

        await Assert.ThrowsAsync<InvalidOperationException>(() => PreviewAsync(workspace, store, "Dst"));

        Assert.AreEqual(0, StoreCount(store));
    }

    [TestMethod]
    [DataRow("namespace Src;\npublic record Moved(int Value);\n")]
    [DataRow("namespace Src;\npublic record Moved\n{\n    public int Value { get; set; }\n    public int Read() => Value;\n}\n")]
    [DataRow("namespace Src;\npublic record class Moved { }\n")]
    [DataRow("namespace Src;\npublic partial record class Moved { }\n")]
    [DataRow("namespace Src;\npublic readonly record struct Moved(int Value);\n")]
    [DataRow("public record class Moved { }\n")]
    public async Task ReportsCompilerIdsForARecordTheReceiverCannotParse(string source)
    {
        await using var workspace = await CreateAsync(SingleFramework, SingleFramework, source,
            // C# 8 predates the global usings and the project-wide nullable context the SDK would add.
            targetProperties: [new XElement("LangVersion", "8.0"), new XElement("ImplicitUsings", "disable"),
                new XElement("Nullable", "disable")]);

        await AssertRefusesAsync(workspace, "Dst", "Moving the type would introduce compiler errors", "CS");
    }

    [TestMethod]
    [DataRow(SingleFramework, "Dst", null)]
    [DataRow(BothFrameworks, "Dst(net10.0)", "net8.0")]
    public async Task ReportsCompilerIdsForSyntaxAboveTheReceivingLanguageVersion(
        string targetFrameworks, string targetProject, string? olderHead)
    {
        var languageVersion = new XElement("LangVersion", "10.0");
        if (olderHead is not null)
            languageVersion.Add(HeadCondition(olderHead));
        await using var workspace = await CreateAsync(SingleFramework, targetFrameworks,
            "namespace Src;\npublic class Moved { public required int Value { get; set; } }\n",
            targetProperties: [languageVersion]);

        await AssertRefusesAsync(workspace, targetProject, "Moved.cs: CS", "compiler errors");
    }

    private static XElement Defines(string symbol, string? framework = null)
    {
        var defines = new XElement("DefineConstants", "$(DefineConstants);" + symbol);
        if (framework is not null)
            defines.Add(HeadCondition(framework));
        return defines;
    }

    private static XAttribute HeadCondition(string framework) =>
        new("Condition", $"'$(TargetFramework)'=='{framework}'");

    private static async Task<IsolatedWorkspaceScope> CreateAsync(
        string sourceFrameworks, string targetFrameworks, string source, string? otherSource = null,
        XElement[]? sourceProperties = null, XElement[]? targetProperties = null)
    {
        var workspace = CreateIsolatedSampleLibrarySolutionCopy();
        AddProject(workspace, "Src", sourceFrameworks, sourceProperties);
        AddProject(workspace, "Dst", targetFrameworks, targetProperties);
        await File.WriteAllTextAsync(workspace.GetPath("Src", "Moved.cs"), source);
        if (otherSource is not null)
            await File.WriteAllTextAsync(workspace.GetPath("Src", "Other.cs"), otherSource);
        await RestoreWorkspaceAsync(workspace);
        await workspace.LoadAsync();
        await AssertCompilesAsync(WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId));
        return workspace;
    }

    private static void AddProject(IsolatedWorkspaceScope workspace, string name, string frameworks, XElement[]? properties)
    {
        AddProjectToCopiedSolution(workspace.RootPath, name, SingleFramework);
        var path = workspace.GetPath(name, name + ".csproj");
        var project = XDocument.Load(path);
        if (frameworks != SingleFramework)
        {
            // The copied Directory.Build.props sets TargetFramework, which would win over TargetFrameworks.
            project.Descendants("TargetFramework").Single().ReplaceWith(
                new XElement("TargetFramework"), new XElement("TargetFrameworks", frameworks));
        }

        if (properties is not null)
            project.Root!.Add(new XElement("PropertyGroup", properties));
        project.Save(path);
    }

    private static async Task<(PreviewStore Store, string Json)> PreviewAsync(
        IsolatedWorkspaceScope workspace, PreviewStore store, string targetProject)
    {
        using var cache = new CompilationCache(WorkspaceManager);
        var service = new CrossProjectRefactoringService(WorkspaceManager, store, cache,
            Helpers.ForkStorageFixtureBoundary.ValidateAsync);
        var json = await CrossProjectRefactoringTools.PreviewMoveTypeToProject(WorkspaceExecutionGate, service,
            workspace.WorkspaceId, workspace.GetPath("Src", "Moved.cs"), "Moved", targetProject,
            // A global-namespace source then stays global in the receiver.
            preserveNamespace: true);
        return (store, json);
    }

    private static async Task AssertRefusesAsync(
        IsolatedWorkspaceScope workspace, string targetProject, params string[] messageParts)
    {
        var solution = WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId);
        var version = WorkspaceManager.GetCurrentVersion(workspace.WorkspaceId);
        var files = Snapshot(workspace.RootPath);
        var store = new PreviewStore();

        var exception = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(
            () => PreviewAsync(workspace, store, targetProject));

        foreach (var part in messageParts)
            StringAssert.Contains(exception.Message, part);
        Assert.AreEqual(0, StoreCount(store));
        Assert.AreSame(solution, WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId));
        Assert.AreEqual(version, WorkspaceManager.GetCurrentVersion(workspace.WorkspaceId));
        AssertSnapshot(files);
    }

    private static async Task AssertStoresAsync(IsolatedWorkspaceScope workspace, string targetProject)
    {
        var (store, json) = await PreviewAsync(workspace, new PreviewStore(), targetProject);

        using var envelope = JsonDocument.Parse(json);
        var token = envelope.RootElement.GetProperty("previewToken").GetString();
        Assert.IsFalse(string.IsNullOrWhiteSpace(token), json);
        Assert.IsNotNull(store.Retrieve(token));
    }
}
