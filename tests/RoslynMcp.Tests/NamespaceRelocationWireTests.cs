using System.Text.Json.Nodes;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// Wire evidence for two <c>change_type_namespace_preview</c> behaviors on both protocol eras: a
/// malformed destination namespace is a tool error that echoes no input, and a relocated
/// declaration with an extern-qualified namespace import previews, applies and compiles.
/// </summary>
[TestClass]
public sealed class NamespaceRelocationWireTests : IsolatedWorkspaceTestBase
{
    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    [TestMethod]
    [DataRow("2025-11-25")]
    [DataRow("2026-07-28")]
    public async Task ChangeTypeNamespace_RefusesMalformedDestinationAndKeepsExternImportOnTheWire(string version)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var appProjectPath = workspace.GetPath("SampleApp", "SampleApp.csproj");
        var app = XDocument.Load(appProjectPath);
        app.Descendants("ProjectReference").Single().SetAttributeValue("Aliases", "Dep");
        app.Save(appProjectPath);
        await File.WriteAllTextAsync(workspace.GetPath("SampleApp", "Program.cs"), "System.Console.WriteLine();\n");
        await File.WriteAllTextAsync(workspace.GetPath("SampleLib", "WireTarget.cs"), "namespace P; public class WireTarget { }\n");
        var sourcePath = workspace.GetPath("SampleApp", "WireExternSource.cs");
        var destinationPath = workspace.GetPath("SampleApp", "WireExternMoved.cs");
        await File.WriteAllTextAsync(sourcePath,
            "extern alias Dep;\n\nnamespace Old;\nusing Q = Dep::P.WireTarget;\npublic class WireSelected { public Q? Value; }\n");

        await using var harness = await ProductionParityMcpHarness.CreateAsync("relocation-extern-import", version,
            services => services.AddSingleton(new SecurityOptions { SanctionedRoots = [workspace.RootPath] }));
        var loaded = await harness.Client.CallToolAsync("workspace_load",
            new Dictionary<string, object?> { ["path"] = workspace.SolutionPath, ["autoRestore"] = false },
            cancellationToken: CancellationToken.None);
        Assert.AreNotEqual(true, loaded.IsError);
        var id = JsonNode.Parse(loaded.Content.OfType<TextContentBlock>().Single().Text)!["workspaceId"]!.GetValue<string>();

        async Task<JsonObject> CallAsync(string tool, Dictionary<string, object?> arguments)
        {
            var prior = harness.RawServerMessages.Count;
            await harness.Client.CallToolAsync(tool, arguments, cancellationToken: CancellationToken.None);
            var frame = harness.RawServerMessages.Skip(prior).Select(s => JsonNode.Parse(s)!.AsObject())
                .Single(node => node.ContainsKey("id") && (node.ContainsKey("result") || node.ContainsKey("error")));
            Console.WriteLine("OBSERVED-WIRE:" + version + ":" + tool + ":" + frame.ToJsonString());
            Assert.IsNull(frame["error"], frame.ToJsonString());
            return frame["result"]!.AsObject();
        }

        static string Text(JsonObject result) => result["content"]!.AsArray().Single()!["text"]!.GetValue<string>();

        Dictionary<string, object?> PreviewArguments(string toNamespace) => new()
        {
            ["workspaceId"] = id,
            ["typeName"] = "WireSelected",
            ["fromNamespace"] = "Old",
            ["toNamespace"] = toNamespace,
            ["newFilePath"] = destinationPath,
        };

        var refused = await CallAsync("change_type_namespace_preview", PreviewArguments("Injected;class Payload{}"));
        Assert.AreEqual(true, refused["isError"]?.GetValue<bool>(), refused.ToJsonString());
        StringAssert.Contains(Text(refused), "InvalidArgument");
        Assert.IsFalse(refused.ToJsonString().Contains("Payload", StringComparison.Ordinal), refused.ToJsonString());
        Assert.IsFalse(refused.ToJsonString().Contains("previewToken", StringComparison.Ordinal), refused.ToJsonString());

        var preview = await CallAsync("change_type_namespace_preview", PreviewArguments("New"));
        Assert.AreNotEqual(true, preview["isError"]?.GetValue<bool>(), preview.ToJsonString());
        var token = JsonNode.Parse(Text(preview))!["previewToken"]!.GetValue<string>();
        var applied = await CallAsync("rename_apply", new() { ["previewToken"] = token });
        Assert.AreNotEqual(true, applied["isError"]?.GetValue<bool>(), applied.ToJsonString());

        StringAssert.Contains(await File.ReadAllTextAsync(destinationPath), "using Q = Dep::P.WireTarget;");
        await workspace.LoadAsync(CancellationToken.None);
        var compilation = await WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId)
            .Projects.Single(project => project.Name == "SampleApp").GetCompilationAsync();
        Assert.IsNotNull(compilation!.GetTypeByMetadataName("New.WireSelected"));
        var errors = compilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(diagnostic => diagnostic.ToString()).ToArray();
        Assert.IsEmpty(errors, string.Join("\n", errors));
    }
}
