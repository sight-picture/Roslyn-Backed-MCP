using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// A preview that moves code into a new file is refused when a project head that compiles the source file
/// would not compile the new file, and still succeeds when every such head does.
/// </summary>
[TestClass]
[TestCategory("Process")]
public sealed class NewFileCompileCoverageTests : IsolatedWorkspaceTestBase
{
    private const string Source = "namespace Probe;\n\npublic class Keep { }\n\npublic class Moved\n{\n" +
        "    public int Value => 1;\n    public int Twice(int x) => x * 2;\n}\n";

    private const string Consumer =
        "namespace Probe;\n\npublic class UseB { public int Read() => new Moved().Twice(new Moved().Value); }\n";

    private const string LinkShared = "<Compile Include=\"..\\Shared\\Types.cs\" Link=\"Types.cs\" />";
    private const string LinkFromA = "<Compile Include=\"..\\A\\Types.cs\" Link=\"Types.cs\" />";
    private const string SharedGlob = "<Compile Include=\"..\\Shared\\**\\*.cs\" />";
    private const string NoDefaultItems = "<EnableDefaultCompileItems>false</EnableDefaultCompileItems>";

    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    [TestMethod]
    [DataRow("move_type_to_file", "target-literal", "(A)")]
    [DataRow("move_type_to_file", "target-glob-with-remove", "(A)")]
    [DataRow("move_type_to_file", "target-glob-conditioned", "(A)")]
    [DataRow("move_type_to_file", "target-glob-beside-static-source", "(A)")]
    [DataRow("move_type_to_file", "target-glob-excluding", "(A)")]
    [DataRow("move_type_to_file", "target-glob-in-conditioned-target", "(A)")]
    [DataRow("move_type_to_file", "target-glob-reached-conditionally", "(A)")]
    [DataRow("move_type_to_file", "two-linked", "(A, B)")]
    [DataRow("move_type_to_file", "owned-and-linked", "(B)")]
    [DataRow("move_type_to_file", "conditional-head", "(A)")]
    [DataRow("extract_type", "one-linked", "(A)")]
    [DataRow("extract_interface", "one-linked", "(A)")]
    [DataRow("split_class", "one-linked", "(A)")]
    [DataRow("split_service", "one-linked", "(A)")]
    [DataRow("change_type_namespace", "excluded-folder", "(A)")]
    public async Task Preview_WhereAHeadWouldNotCompileTheNewFile_IsRefused(string route, string layout, string uncovered)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var (solutionPath, sourcePath) = await CreateLayoutAsync(workspace, layout);
        var files = Directory.GetFiles(Path.GetDirectoryName(solutionPath)!, "*.cs*", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .ToDictionary(path => path, File.ReadAllText);
        var workspaceId = (await WorkspaceManager.LoadAsync(solutionPath, CancellationToken.None)).WorkspaceId;
        try
        {
            var preview = await PreviewAsync(route, workspaceId, sourcePath);

            Assert.AreEqual(string.Empty, preview.PreviewToken, preview.Description);
            StringAssert.Contains(preview.GuidanceMessage, "would not be compiled by every project");
            StringAssert.Contains(preview.GuidanceMessage, uncovered);
            Assert.IsEmpty(preview.Changes);
            foreach (var (path, text) in files)
                Assert.AreEqual(text, await File.ReadAllTextAsync(path), path);
        }
        finally
        {
            WorkspaceManager.Close(workspaceId);
        }
    }

    [TestMethod]
    [DataRow("move_type_to_file", "target-glob")]
    [DataRow("move_type_to_file", "target-glob-in-directory-targets")]
    [DataRow("move_type_to_file", "target-glob-beside-test-sdk")]
    [DataRow("move_type_to_file", "shared-glob")]
    [DataRow("move_type_to_file", "shared-glob-per-head")]
    [DataRow("move_type_to_file", "additional-file-elsewhere")]
    [DataRow("move_type_to_file", "linked-without-default-items")]
    [DataRow("extract_interface", "owned-linked-and-referenced")]
    [DataRow("move_type_to_file", "glob-in-directory-props")]
    [DataRow("move_type_to_file", "glob-in-directory-targets")]
    [DataRow("move_type_to_file", "glob-through-item-list")]
    [DataRow("move_type_to_file", "glob-behind-exists")]
    [DataRow("change_type_namespace", "glob-into-new-folder")]
    public async Task Preview_WhereEveryHeadStillBindsTheCode_AppliesAndBuilds(string route, string layout)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var (solutionPath, sourcePath) = await CreateLayoutAsync(workspace, layout);
        var workspaceId = (await WorkspaceManager.LoadAsync(solutionPath, CancellationToken.None)).WorkspaceId;
        try
        {
            var preview = await PreviewAsync(route, workspaceId, sourcePath);
            Assert.AreNotEqual(string.Empty, preview.PreviewToken, preview.GuidanceMessage);

            var applied = await RefactoringService.ApplyRefactoringAsync(preview.PreviewToken, "test_apply", CancellationToken.None);
            Assert.IsTrue(applied.Success, applied.Error);

            await RunDotnetAsync(solutionPath, "build", "--disable-build-servers");
        }
        finally
        {
            WorkspaceManager.Close(workspaceId);
        }
    }

    /// <summary>
    /// Wire shape of the refusal on both stable tools and both protocol eras: a non-error result whose payload
    /// keys equal a success preview's. Frames print before any assertion, so a run on the old source captures
    /// the success frame these inputs used to get.
    /// </summary>
    [TestMethod]
    [DataRow("2025-11-25")]
    [DataRow("2026-07-28")]
    public async Task StablePreviews_Refusal_KeepsTheSuccessShapeOnTheWire(string version)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var (solutionPath, linkedPath) = await CreateLayoutAsync(workspace, "one-linked");
        var localPath = Path.Combine(Path.GetDirectoryName(solutionPath)!, "A", "Local.cs");
        await File.WriteAllTextAsync(localPath,
            Source.Replace("Keep", "LocalKeep").Replace("Moved", "LocalMoved"));

        await using var harness = await ProductionParityMcpHarness.CreateAsync(
            "new-file-compile-coverage", version,
            services => services.AddSingleton(new SecurityOptions { SanctionedRoots = [workspace.RootPath] }));
        var loaded = await harness.Client.CallToolAsync("workspace_load",
            new Dictionary<string, object?> { ["path"] = solutionPath, ["autoRestore"] = false },
            cancellationToken: CancellationToken.None);
        Assert.AreNotEqual(true, loaded.IsError);
        var id = JsonNode.Parse(loaded.Content.OfType<TextContentBlock>().Single().Text)!["workspaceId"]!.GetValue<string>();

        async Task<JsonObject> CallAsync(string tool, string label, Dictionary<string, object?> arguments)
        {
            var prior = harness.RawServerMessages.Count;
            await harness.Client.CallToolAsync(tool, arguments, cancellationToken: CancellationToken.None);
            var frame = harness.RawServerMessages.Skip(prior).Select(s => JsonNode.Parse(s)!.AsObject())
                .Single(node => node.ContainsKey("id") && (node.ContainsKey("result") || node.ContainsKey("error")));
            Console.WriteLine("OBSERVED-WIRE:" + version + ":" + tool + ":" + label + ":" + frame.ToJsonString());
            return frame;
        }

        Dictionary<string, object?> Move(string path, string type) => new()
        {
            ["workspaceId"] = id,
            ["sourceFilePath"] = path,
            ["typeName"] = type,
        };
        Dictionary<string, object?> Extract(string path, string type, string newType) => new()
        {
            ["workspaceId"] = id,
            ["filePath"] = path,
            ["typeName"] = type,
            ["memberNames"] = new[] { "Twice" },
            ["newTypeName"] = newType,
        };

        var calls = new[]
        {
            (Tool: "move_type_to_file_preview", Control: Move(localPath, "LocalMoved"), Refused: Move(linkedPath, "Moved")),
            (Tool: "extract_type_preview", Control: Extract(localPath, "LocalMoved", "LocalDoubler"),
                Refused: Extract(linkedPath, "Moved", "Doubler")),
        };
        foreach (var (tool, control, refused) in calls)
        {
            var controlFrame = await CallAsync(tool, "control", control);
            var refusedFrame = await CallAsync(tool, "linked", refused);
            var expected = Payload(controlFrame);
            var actual = Payload(refusedFrame);
            CollectionAssert.AreEquivalent(
                expected.Select(p => p.Key).ToArray(), actual.Select(p => p.Key).ToArray(), refusedFrame.ToJsonString());
            Assert.AreNotEqual(string.Empty, expected["previewToken"]!.GetValue<string>(), controlFrame.ToJsonString());
            Assert.AreEqual(string.Empty, actual["previewToken"]!.GetValue<string>(), refusedFrame.ToJsonString());
            StringAssert.Contains(actual["guidanceMessage"]!.GetValue<string>(), "would not be compiled by every project");
        }

        static JsonObject Payload(JsonObject frame)
        {
            var result = frame["result"]!.AsObject();
            Assert.AreNotEqual(true, result["isError"]?.GetValue<bool>(), frame.ToJsonString());
            return JsonNode.Parse(result["content"]!.AsArray().Single()!["text"]!.GetValue<string>())!.AsObject();
        }
    }

    private static Task<RefactoringPreviewDto> PreviewAsync(string route, string workspaceId, string sourcePath)
    {
        var directory = Path.GetDirectoryName(sourcePath)!;
        return route switch
        {
            "move_type_to_file" => TypeMoveService.PreviewMoveTypeToFileAsync(
                workspaceId, sourcePath, "Moved", null, CancellationToken.None),
            "extract_type" => TypeExtractionService.PreviewExtractTypeAsync(
                workspaceId, sourcePath, "Moved", ["Twice"], "Doubler", null, CancellationToken.None),
            "extract_interface" => InterfaceExtractionService.PreviewExtractInterfaceAsync(
                workspaceId, sourcePath, "Moved", "IMoved", null, false, CancellationToken.None),
            "split_class" => ClassSplitOrchestrator.PreviewSplitClassAsync(
                workspaceId, sourcePath, "Moved", ["Twice"], "Moved.Twice.cs", CancellationToken.None),
            "split_service" => new SymbolRefactorService(
                    WorkspaceManager, RefactoringService, EditService, new RestructureService(WorkspaceManager, PreviewStore),
                    new CompositePreviewStore(), ForkStorageFixtureBoundary.ValidateAsync)
                .PreviewSplitServiceWithDiAsync(
                    workspaceId, sourcePath, "Moved", [new SplitServicePartition("Doubler", ["Twice"])], CancellationToken.None),
            "change_type_namespace" => new NamespaceRelocationService(
                    WorkspaceManager, PreviewStore, NullLogger<NamespaceRelocationService>.Instance)
                .PreviewChangeTypeNamespaceAsync(
                    workspaceId, "Moved", "Probe", "Probe.Other", Path.Combine(directory, Path.GetFileName(directory) == "Legacy" ? "Fresh" : string.Empty, "Moved.cs"),
                    CancellationToken.None),
            _ => throw new ArgumentOutOfRangeException(nameof(route)),
        };
    }

    /// <summary>Writes and restores a solution whose source file is compiled as <paramref name="layout"/> says.</summary>
    private static async Task<(string SolutionPath, string SourcePath)> CreateLayoutAsync(
        IsolatedWorkspaceScope workspace, string layout)
    {
        var root = workspace.GetPath("probe");
        var source = "Shared/Types.cs";
        var files = new Dictionary<string, string>();
        switch (layout)
        {
            case "target-glob":
                files["A/A.csproj"] = WithTarget("<Compile Include=\"..\\Shared\\**\\*.cs\" Exclude=\"@(Compile)\" />");
                break;
            case "target-glob-in-directory-targets":
                // Overrides the SDK's BeforeCompile extension point instead of hooking it.
                files["Directory.Build.targets"] = "<Project><Target Name=\"BeforeCompile\"><ItemGroup>" +
                    "<Compile Include=\"$(MSBuildThisFileDirectory)Shared\\**\\*.cs\" /></ItemGroup></Target></Project>";
                files["A/A.csproj"] = Project(string.Empty);
                break;
            case "target-literal":
                files["A/A.csproj"] = WithTarget("<Compile Include=\"..\\Shared\\Types.cs\" />");
                break;
            case "target-glob-with-remove":
                files["A/A.csproj"] = WithTarget(
                    "<Compile Include=\"..\\Shared\\**\\*.cs\" /><Compile Remove=\"..\\Shared\\Moved.cs\" />");
                break;
            case "target-glob-conditioned":
                files["A/A.csproj"] = WithTarget(
                    "<Compile Include=\"..\\Shared\\**\\*.cs\" Condition=\"'%(Filename)' != 'Moved'\" />");
                break;
            case "target-glob-beside-static-source":
                // The source is compiled statically, so no target is consulted.
                files["A/A.csproj"] = Project(LinkShared).Replace("</Project>",
                    Target("<Compile Include=\"..\\Shared\\**\\*.cs\" />") + "</Project>");
                break;
            case "target-glob-excluding":
                files["A/A.csproj"] = WithTarget("<Compile Include=\"..\\Shared\\**\\*.cs\" Exclude=\"..\\Shared\\Mov*.cs\" />");
                break;
            case "target-glob-beside-test-sdk":
                // The package removes Compile items in a target of its own.
                files["A/A.csproj"] = WithTarget("<Compile Include=\"..\\Shared\\**\\*.cs\" />")
                    .Replace("<ItemGroup></ItemGroup>",
                        "<ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" /></ItemGroup>");
                break;
            case "target-glob-in-conditioned-target":
                // Only the net10.0 head runs the wildcard; the other head lists the source literally.
                files["A/A.csproj"] = PerFrameworkTargets(
                    "<Target Name=\"AddAll\" BeforeTargets=\"BeforeCompile\" Condition=\"'$(TargetFramework)' == 'net10.0'\">" +
                    "<ItemGroup><Compile Include=\"..\\Shared\\**\\*.cs\" /></ItemGroup></Target>");
                break;
            case "target-glob-reached-conditionally":
                // The wildcard target has no condition, but only a conditioned target calls it.
                files["A/A.csproj"] = PerFrameworkTargets(
                    "<Target Name=\"Hook\" BeforeTargets=\"BeforeCompile\" DependsOnTargets=\"AddAll\" " +
                    "Condition=\"'$(TargetFramework)' == 'net10.0'\" />" +
                    "<Target Name=\"AddAll\"><ItemGroup><Compile Include=\"..\\Shared\\**\\*.cs\" /></ItemGroup></Target>");
                break;
            case "one-linked":
                files["A/A.csproj"] = Project(LinkShared);
                break;
            case "two-linked":
                files["A/A.csproj"] = Project(LinkShared);
                files["B/B.csproj"] = Project(LinkShared);
                break;
            case "owned-and-linked":
                source = "A/Types.cs";
                files["A/A.csproj"] = Project(string.Empty);
                files["B/B.csproj"] = Project(LinkFromA);
                break;
            case "owned-linked-and-referenced":
                source = "A/Types.cs";
                files["A/A.csproj"] = Project(string.Empty);
                // The linked copy duplicates a referenced type (CS0436), which the fixture's props make an error.
                files["B/B.csproj"] = Project(LinkFromA + "<ProjectReference Include=\"..\\A\\A.csproj\" />",
                    "<TreatWarningsAsErrors>false</TreatWarningsAsErrors>");
                break;
            case "conditional-head":
                files["A/A.csproj"] = Project(
                    "<Compile Include=\"..\\Shared\\Types.cs\" Condition=\"'$(TargetFramework)' == 'net10.0'\" />" +
                    "<Compile Include=\"..\\Shared\\**\\*.cs\" Condition=\"'$(TargetFramework)' == 'netstandard2.0'\" />",
                    frameworks: "<TargetFrameworks>net10.0;netstandard2.0</TargetFrameworks>");
                break;
            case "excluded-folder":
                source = "A/Legacy/Types.cs";
                files["A/A.csproj"] = Project("<Compile Remove=\"Legacy\\**\" /><Compile Include=\"Legacy\\Types.cs\" />");
                break;
            case "shared-glob":
                files["A/A.csproj"] = Project(SharedGlob);
                files["B/B.csproj"] = Project(SharedGlob);
                break;
            case "additional-file-elsewhere":
                // C reads the file without compiling it, so C need not compile the new one.
                files["A/A.csproj"] = Project(SharedGlob);
                files["C/C.csproj"] = Project("<AdditionalFiles Include=\"..\\Shared\\Types.cs\" />");
                break;
            case "shared-glob-per-head":
                // Covered only when the globs are evaluated with each head's TargetFramework.
                files["A/A.csproj"] = Project(
                    "<Compile Include=\"..\\Shared\\**\\*.cs\" Condition=\"'$(TargetFramework)' == 'net10.0'\" />" +
                    "<Compile Include=\"..\\Shared\\**\\*.cs\" Condition=\"'$(TargetFramework)' == 'netstandard2.0'\" />",
                    frameworks: "<TargetFrameworks>net10.0;netstandard2.0</TargetFrameworks>");
                break;
            case "glob-in-directory-props":
            case "glob-in-directory-targets":
                files[layout.EndsWith("props", StringComparison.Ordinal) ? "Directory.Build.props" : "Directory.Build.targets"] =
                    "<Project><ItemGroup><Compile Include=\"$(MSBuildThisFileDirectory)Shared\\**\\*.cs\" /></ItemGroup></Project>";
                files["A/A.csproj"] = Project(string.Empty);
                break;
            case "glob-through-item-list":
                files["A/A.csproj"] = Project("<Shared Include=\"..\\Shared\\**\\*.cs\" /><Compile Include=\"@(Shared)\" />");
                break;
            case "glob-behind-exists":
                // The second glob applies only once the moved type's file is there.
                files["A/A.csproj"] = Project(LinkShared +
                    "<Compile Include=\"..\\Shared\\Mov?d.cs\" Condition=\"Exists('..\\Shared\\Moved.cs')\" />");
                break;
            case "glob-into-new-folder":
                source = "A/Legacy/Types.cs";
                files["A/A.csproj"] = Project("<Compile Remove=\"Legacy\\**\" /><Compile Include=\"Legacy\\**\\*.cs\" />");
                break;
            case "linked-without-default-items":
                files["A/A.csproj"] = Project(LinkShared, NoDefaultItems);
                files["A/UseA.cs"] = Consumer.Replace("UseB", "UseA");
                files["A/A.csproj"] = files["A/A.csproj"].Replace(LinkShared, LinkShared + "<Compile Include=\"UseA.cs\" />");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(layout));
        }

        if (files.ContainsKey("B/B.csproj"))
            files["B/UseB.cs"] = Consumer;
        files[source] = Source;
        files["probe.slnx"] = "<Solution>\n" + string.Concat(files.Keys
            .Where(path => path.EndsWith(".csproj", StringComparison.Ordinal))
            .Select(path => $"  <Project Path=\"{path}\" />\n")) + "</Solution>\n";
        foreach (var (relative, text) in files)
        {
            var path = Path.Combine(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, text);
        }

        var solutionPath = Path.Combine(root, "probe.slnx");
        await RunDotnetAsync(solutionPath, "restore");
        return (solutionPath, Path.GetFullPath(Path.Combine(root, source)));
    }

    private static string Project(
        string items, string properties = "", string frameworks = "<TargetFramework>net10.0</TargetFramework>") =>
        $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup>{frameworks}{properties}</PropertyGroup>" +
        $"<ItemGroup>{items}</ItemGroup></Project>";

    private static string Target(string items) =>
        $"<Target Name=\"AddSources\" BeforeTargets=\"BeforeCompile\"><ItemGroup>{items}</ItemGroup></Target>";

    private static string WithTarget(string items) =>
        Project(string.Empty).Replace("</Project>", Target(items) + "</Project>");

    private static string PerFrameworkTargets(string net10Targets) =>
        Project(string.Empty, frameworks: "<TargetFrameworks>net10.0;netstandard2.0</TargetFrameworks>").Replace(
            "</Project>",
            net10Targets + "<Target Name=\"AddOne\" BeforeTargets=\"BeforeCompile\" " +
            "Condition=\"'$(TargetFramework)' == 'netstandard2.0'\">" +
            "<ItemGroup><Compile Include=\"..\\Shared\\Types.cs\" /></ItemGroup></Target></Project>");

    private static async Task RunDotnetAsync(string solutionPath, string verb, params string[] options)
    {
        var result = await DotnetCommandRunner.RunAsync(Path.GetDirectoryName(solutionPath)!, solutionPath,
            [verb, solutionPath, "--nologo", .. options], CancellationToken.None);
        Assert.IsTrue(result.Succeeded, result.StdOut + result.StdErr);
    }
}
