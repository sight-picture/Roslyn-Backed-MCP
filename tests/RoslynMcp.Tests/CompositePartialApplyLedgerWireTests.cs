using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

[TestClass]
public sealed class CompositePartialApplyLedgerWireTests : IsolatedWorkspaceTestBase
{
    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    [TestMethod]
    [DataRow("2025-11-25")]
    [DataRow("2026-07-28")]
    public async Task PartialApplyComposite_IsListedByWorkspaceChangesOnTheWire(string version)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var written = workspace.GetPath("SampleLib", "Cat.cs");
        var blocker = workspace.GetPath("SampleLib", "blocker.txt");
        await File.WriteAllTextAsync(blocker, "not a directory");
        var store = new CompositePreviewStore();
        await using var harness = await ProductionParityMcpHarness.CreateAsync("composite-partial-apply", version, services =>
        {
            services.AddSingleton(new SecurityOptions { SanctionedRoots = [workspace.RootPath] });
            services.AddSingleton<ICompositePreviewStore>(store);
            services.AddMcpServer().WithMessageFilters(filters => filters.AddIncomingFilter(next => async (context, ct) =>
            {
                var frame = JsonSerializer.Serialize(context.JsonRpcMessage, McpJsonUtilities.DefaultOptions);
                Console.WriteLine($"OBSERVED-REQUEST era={version} frame={frame}");
                await next(context, ct);
            }));
        });
        var loaded = await harness.Client.CallToolAsync("workspace_load", new Dictionary<string, object?>
        {
            ["path"] = workspace.SolutionPath,
            ["autoRestore"] = false,
        }, cancellationToken: CancellationToken.None);
        Assert.AreNotEqual(true, loaded.IsError);
        var id = JsonNode.Parse(loaded.Content.OfType<TextContentBlock>().Single().Text)!["workspaceId"]!.GetValue<string>();
        var token = store.Store(id, 1, "partial apply",
            [new(written, await File.ReadAllTextAsync(written) + "// composite\n", CompositeFileMutationMode.Edit),
             new(Path.Combine(blocker, "nested.cs"), "never written", CompositeFileMutationMode.Edit)]);

        async Task<JsonObject> CallAsync(string tool, Dictionary<string, object?> arguments)
        {
            var prior = harness.RawServerMessages.Count;
            await harness.Client.CallToolAsync(tool, arguments, cancellationToken: CancellationToken.None);
            var frame = harness.RawServerMessages.Skip(prior).Select(s => JsonNode.Parse(s)!.AsObject())
                .Single(n => n.ContainsKey("id") && (n.ContainsKey("result") || n.ContainsKey("error")));
            var raw = frame.ToJsonString();
            Console.WriteLine($"OBSERVED-RESPONSE era={version} tool={tool} frame={raw}");
            Assert.IsNull(frame["error"], raw);
            Assert.AreNotEqual(true, frame["result"]!["isError"]?.GetValue<bool>(), raw);
            return JsonNode.Parse(frame["result"]!["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
        }

        var applied = await CallAsync("apply_composite", new() { ["previewToken"] = token });
        CollectionAssert.AreEquivalent(new[] { "success", "appliedFiles", "error", "mutatedSymbol", "_meta" },
            applied.Select(property => property.Key).ToArray(), applied.ToJsonString());
        Assert.IsFalse(applied["success"]!.GetValue<bool>(), applied.ToJsonString());
        Assert.AreEqual(written, applied["appliedFiles"]!.AsArray().Single()!.GetValue<string>());

        var changes = await CallAsync("workspace_changes", new() { ["workspaceId"] = id });
        Assert.AreEqual(1, changes["count"]!.GetValue<int>(), changes.ToJsonString());
        var entry = changes["changes"]!.AsArray().Single()!.AsObject();
        CollectionAssert.AreEquivalent(
            new[] { "sequenceNumber", "description", "affectedFiles", "toolName", "appliedAtUtc" },
            entry.Select(property => property.Key).ToArray(), changes.ToJsonString());
        Assert.AreEqual("apply_composite", entry["toolName"]!.GetValue<string>());
        Assert.AreEqual("Failed composite operation (1 files)", entry["description"]!.GetValue<string>());
        Assert.AreEqual(written, entry["affectedFiles"]!.AsArray().Single()!.GetValue<string>());
    }
}
