using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// Removed-member documentation wire evidence (release-policy Rule 1), both protocol eras:
/// <c>move_type_to_file_preview</c> and <c>remove_dead_code_preview</c> keep their response shape and
/// no longer leave the removed declaration's documentation behind. Raw frames are printed as
/// OBSERVED-WIRE before the assertions, so a run on the base commit still emits them.
/// </summary>
[TestClass]
public sealed class MemberCommentRemovalWireTests : IsolatedWorkspaceTestBase
{
    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    [TestMethod]
    [DataRow("2025-11-25")]
    [DataRow("2026-07-28")]
    public async Task MoveTypeToFile_TakesTheDocumentationWithTheType(string version)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var sourcePath = workspace.GetPath("SampleLib", "WireSource.cs");
        await File.WriteAllTextAsync(sourcePath,
            "namespace SampleLib;\n\npublic class WireStays { }\n\n/// <summary>MOVED-DOC</summary>\npublic class WireMoves { }\n");
        var targetPath = workspace.GetPath("SampleLib", "WireMoves.cs");

        await using var harness = await CreateHarnessAsync("member-comment-move", workspace, version);
        var id = await LoadAsync(harness, workspace);

        var preview = await CallPayloadAsync(harness, "move_type_to_file_preview",
            new() { ["workspaceId"] = id, ["sourceFilePath"] = sourcePath, ["typeName"] = "WireMoves" }, version);
        var sourceDiff = DiffFor(preview, sourcePath);
        StringAssert.Contains(sourceDiff, "-/// <summary>MOVED-DOC</summary>");

        await CallPayloadAsync(harness, "move_type_to_file_apply",
            new() { ["previewToken"] = preview["previewToken"]!.GetValue<string>() }, version);
        Assert.DoesNotContain("MOVED-DOC", await File.ReadAllTextAsync(sourcePath));
        StringAssert.Contains(await File.ReadAllTextAsync(targetPath), "MOVED-DOC");
    }

    [TestMethod]
    [DataRow("2025-11-25")]
    [DataRow("2026-07-28")]
    public async Task RemoveDeadCode_RemovesTheDocumentationOfTheRemovedMemberOnly(string version)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var sourcePath = workspace.GetPath("SampleLib", "WireDead.cs");
        await File.WriteAllTextAsync(sourcePath,
            "namespace SampleLib;\n\npublic class WireDead\n{\n    /// <summary>DEAD-DOC</summary>\n" +
            "    private void DeadOne() { }\n\n    /// <summary>KEPT-DOC</summary>\n    public void Kept() { }\n}\n");

        await using var harness = await CreateHarnessAsync("member-comment-dead-code", workspace, version);
        var id = await LoadAsync(harness, workspace);

        var unused = await CallPayloadAsync(harness, "find_unused_symbols",
            new() { ["workspaceId"] = id, ["projectName"] = "SampleLib", ["limit"] = 200 }, version);
        var handle = unused["unusedSymbols"]!.AsArray()
            .Single(symbol => symbol!["symbolName"]!.GetValue<string>() == "DeadOne")!["symbolHandle"]!.GetValue<string>();

        var preview = await CallPayloadAsync(harness, "remove_dead_code_preview",
            new() { ["workspaceId"] = id, ["symbolHandles"] = new[] { handle } }, version);
        var removedLines = DiffFor(preview, sourcePath).Split('\n').Where(line => line.StartsWith('-')).ToArray();
        Assert.IsTrue(removedLines.Any(line => line.Contains("DEAD-DOC", StringComparison.Ordinal)), preview.ToJsonString());
        Assert.IsFalse(removedLines.Any(line => line.Contains("KEPT-DOC", StringComparison.Ordinal)), preview.ToJsonString());

        await CallPayloadAsync(harness, "remove_dead_code_apply",
            new() { ["previewToken"] = preview["previewToken"]!.GetValue<string>() }, version);
        var applied = await File.ReadAllTextAsync(sourcePath);
        Assert.DoesNotContain("DEAD-DOC", applied);
        StringAssert.Contains(applied, "/// <summary>KEPT-DOC</summary>");
    }

    private static string DiffFor(JsonObject preview, string filePath) =>
        preview["changes"]!.AsArray()
            .Single(change => string.Equals(
                change!["filePath"]!.GetValue<string>(), filePath, StringComparison.OrdinalIgnoreCase))!
            ["unifiedDiff"]!.GetValue<string>();

    private static Task<InMemoryMcpClientServerHarness> CreateHarnessAsync(
        string name, IsolatedWorkspaceScope workspace, string version) =>
        ProductionParityMcpHarness.CreateAsync(
            name, version,
            services => services.AddSingleton(new SecurityOptions { SanctionedRoots = [workspace.RootPath] }));

    private static async Task<string> LoadAsync(
        InMemoryMcpClientServerHarness harness, IsolatedWorkspaceScope workspace)
    {
        var loaded = await harness.Client.CallToolAsync("workspace_load",
            new Dictionary<string, object?> { ["path"] = workspace.SolutionPath, ["autoRestore"] = false },
            cancellationToken: CancellationToken.None);
        return JsonNode.Parse(loaded.Content.OfType<TextContentBlock>().Single().Text)!["workspaceId"]!.GetValue<string>();
    }

    private static async Task<JsonObject> CallPayloadAsync(
        InMemoryMcpClientServerHarness harness, string tool, Dictionary<string, object?> args, string version)
    {
        Console.WriteLine("OBSERVED-WIRE:" + version + ":request:" + tool + ":" + JsonSerializer.Serialize(args));
        var prior = harness.RawServerMessages.Count;
        await harness.Client.CallToolAsync(tool, args, cancellationToken: CancellationToken.None);
        var frame = harness.RawServerMessages.Skip(prior).Select(s => JsonNode.Parse(s)!.AsObject())
            .Single(node => node.ContainsKey("id") && (node.ContainsKey("result") || node.ContainsKey("error")));
        Console.WriteLine("OBSERVED-WIRE:" + version + ":response:" + tool + ":" + frame.ToJsonString());

        Assert.IsNull(frame["error"], frame.ToJsonString());
        var result = frame["result"]!.AsObject();
        Assert.AreNotEqual(true, result["isError"]?.GetValue<bool>(), frame.ToJsonString());
        return JsonNode.Parse(result["content"]!.AsArray().Single()!["text"]!.GetValue<string>())!.AsObject();
    }
}
