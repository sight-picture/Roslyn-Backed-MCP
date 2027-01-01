using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// <c>extract_type_preview</c> refuses moved code that can observe which object it runs on, because that
/// object becomes the extracted type.
/// </summary>
[TestClass]
public sealed class TypeExtractionThisIdentityTests : TypeExtractionTestBase
{
    private const string Usings = """
        using System;
        using System.Runtime.CompilerServices;

        namespace SampleLib;

        public class Base { public override string ToString() => "base"; }

        """;

    private const string GetTypeName = "public string Probe() => GetType().Name;";

    private static string Src(string members, string bases = "") =>
        Usings + "public class Src" + bases + "\n{\n" + members + "\n}\n";

    private static readonly Dictionary<string, string> Refused = new()
    {
        ["implicit-inherited-member"] = Src(GetTypeName),
        ["lock-this"] = Src("public void Probe() { lock (this) { } }"),
        ["this-as-argument"] = Src("public void Probe() => ObjectDisposedException.ThrowIf(false, this);"),
        ["base-access"] = Src("public string? Probe() => base.ToString();"),
        ["base-class-override"] = Src("public string Probe() => ToString();", " : Base"),
        ["synchronized-method"] = Src("[MethodImpl(MethodImplOptions.Synchronized)]\npublic void Probe() { }"),
        ["synchronized-accessor"] = Src("public int Probe { [MethodImpl(MethodImplOptions.Synchronized)] get => 1; }"),
    };

    private static readonly Dictionary<string, (string Source, string[] Members)> Allowed = new()
    {
        ["moved-method-on-this"] = (Src("public int Probe() => this.Helper();\nprivate int Helper() => 1;"), ["Probe", "Helper"]),
        ["moved-field-on-this"] = (Src("private int _count = 1;\npublic int Probe() => this._count;"), ["Probe", "_count"]),
        ["nameof-inherited"] = (Src("public string Probe() => nameof(ToString);"), ["Probe"]),
        ["conditional-access-on-other"] = (Src("public string? Probe(Src? other) => other?.ToString();"), ["Probe"]),
    };

    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [TestMethod]
    [DataRow("implicit-inherited-member")]
    [DataRow("lock-this")]
    [DataRow("this-as-argument")]
    [DataRow("base-access")]
    [DataRow("base-class-override")]
    [DataRow("synchronized-method")]
    [DataRow("synchronized-accessor")]
    public async Task RefusesInstanceObservation(string name)
    {
        var preview = await PreviewAsync(Refused[name], ["Probe"]);

        Assert.AreEqual(string.Empty, preview.PreviewToken);
        StringAssert.Contains(preview.GuidanceMessage, "'Probe'");
    }

    [TestMethod]
    [DataRow("moved-method-on-this")]
    [DataRow("moved-field-on-this")]
    [DataRow("nameof-inherited")]
    [DataRow("conditional-access-on-other")]
    public async Task UseThatTheMovePreserves_StillPreviews(string name)
    {
        var preview = await PreviewAsync(Allowed[name].Source, Allowed[name].Members);

        Assert.AreNotEqual(string.Empty, preview.PreviewToken, preview.GuidanceMessage);
        await AssertModifiedSolutionCompilesAsync(preview.PreviewToken);
    }

    [TestMethod]
    [DataRow("2025-11-25")]
    [DataRow("2026-07-28")]
    public async Task InstanceIdentityRefusal_RawWireContract(string version)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var path = workspace.GetPath("SampleLib", "Identity.cs");
        await File.WriteAllTextAsync(path, Src(GetTypeName), CancellationToken.None);
        await using var harness = await ProductionParityMcpHarness.CreateAsync("extraction-identity", version,
            services => services.AddSingleton(new SecurityOptions { SanctionedRoots = [workspace.RootPath] }));
        var loaded = await harness.Client.CallToolAsync("workspace_load",
            new Dictionary<string, object?> { ["path"] = workspace.SolutionPath, ["autoRestore"] = false },
            cancellationToken: CancellationToken.None);
        Assert.IsFalse(loaded.IsError == true, string.Concat(loaded.Content.OfType<TextContentBlock>().Select(content => content.Text)));
        var id = JsonNode.Parse(loaded.Content.OfType<TextContentBlock>().Single().Text)!["workspaceId"]!.GetValue<string>();
        var prior = harness.RawServerMessages.Count;

        await harness.Client.CallToolAsync("extract_type_preview",
            new Dictionary<string, object?>
            {
                ["workspaceId"] = id,
                ["filePath"] = path,
                ["typeName"] = "Src",
                ["memberNames"] = new[] { "Probe" },
                ["newTypeName"] = "Worker",
            },
            cancellationToken: CancellationToken.None);

        var raw = harness.RawServerMessages.Skip(prior).Single(message => message.Contains("\"result\"", StringComparison.Ordinal));
        Console.WriteLine("OBSERVED-WIRE:" + version + ":" + raw);
        var result = JsonNode.Parse(raw)!["result"]!.AsObject();
        Assert.AreNotEqual(true, result["isError"]?.GetValue<bool>(), raw);
        var payload = JsonNode.Parse(result["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
        Assert.AreEqual(string.Empty, payload["previewToken"]!.GetValue<string>(), raw);
        StringAssert.Contains(payload["guidanceMessage"]?.GetValue<string>() ?? string.Empty, "'Probe'", raw);
        var root = Path.GetDirectoryName(workspace.SolutionPath)!;
        Assert.IsFalse(raw.Contains(JsonSerializer.Serialize(root).Trim('"'), StringComparison.Ordinal), raw);
    }

    private async Task<RefactoringPreviewDto> PreviewAsync(string source, string[] members)
    {
        var (workspaceId, filePath, _) = await CreateExtractionFixtureAsync("Identity.cs", source);
        return await TypeExtractionService.PreviewExtractTypeAsync(
            workspaceId, filePath, "Src", members, "Worker", null, CancellationToken.None);
    }
}
