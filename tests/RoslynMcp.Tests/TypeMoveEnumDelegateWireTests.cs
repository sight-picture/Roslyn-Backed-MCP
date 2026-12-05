using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// relocation-support-enum-delegate-move-to-file wire evidence (stable tool, release-policy additive
/// input rule), both protocol eras. Base: a thrown InvalidOperation refusal (isError:true, "type-kind
/// ... not supported"). Change: a success preview whose payload keys equal the class case's keys, so
/// the response shape is unchanged. Raw frames print as OBSERVED-WIRE before any assertion, so a run
/// on the old source captures the base refusal frame.
/// </summary>
[TestClass]
public sealed class TypeMoveEnumDelegateWireTests : IsolatedWorkspaceTestBase
{
    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    [TestMethod]
    [DataRow("2025-11-25", "Enum")]
    [DataRow("2026-07-28", "Enum")]
    [DataRow("2025-11-25", "Delegate")]
    [DataRow("2026-07-28", "Delegate")]
    public async Task MoveTypeToFilePreview_EnumOrDelegate_SuccessShapeEqualsClassShapeOnTheWire(string version, string kind)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var path = workspace.GetPath("SampleLib", "WireKindSrc.cs");
        var declaration = kind == "Enum" ? "public enum WireKind { A, B }" : "public delegate int WireKind(int x);";
        await File.WriteAllTextAsync(path,
            "namespace SampleLib;\npublic class WireKindClass {}\n" + declaration + "\n", CancellationToken.None);

        await using var harness = await ProductionParityMcpHarness.CreateAsync(
            "type-move-enum-delegate", version,
            services => services.AddSingleton(new SecurityOptions { SanctionedRoots = [workspace.RootPath] }));
        var loaded = await harness.Client.CallToolAsync("workspace_load",
            new Dictionary<string, object?> { ["path"] = workspace.SolutionPath, ["autoRestore"] = false },
            cancellationToken: CancellationToken.None);
        Assert.IsFalse(loaded.IsError == true, string.Concat(loaded.Content.OfType<TextContentBlock>().Select(c => c.Text)));
        var id = JsonNode.Parse(loaded.Content.OfType<TextContentBlock>().Single().Text)!["workspaceId"]!.GetValue<string>();

        async Task<JsonObject> CallAsync(string tool, string label, Dictionary<string, object?> arguments)
        {
            var prior = harness.RawServerMessages.Count;
            await harness.Client.CallToolAsync(tool, arguments, cancellationToken: CancellationToken.None);
            var frame = harness.RawServerMessages.Skip(prior).Select(s => JsonNode.Parse(s)!.AsObject())
                .Single(node => node.ContainsKey("id") && (node.ContainsKey("result") || node.ContainsKey("error")));
            Console.WriteLine("OBSERVED-WIRE:" + version + ":" + label + ":" + frame.ToJsonString());
            return frame;
        }

        var classFrame = await CallAsync("move_type_to_file_preview", kind + "-control-class", new()
        {
            ["workspaceId"] = id,
            ["sourceFilePath"] = path,
            ["typeName"] = "WireKindClass",
        });
        var classPayload = SuccessPayload(classFrame, version);

        var frame = await CallAsync("move_type_to_file_preview", kind, new()
        {
            ["workspaceId"] = id,
            ["sourceFilePath"] = path,
            ["typeName"] = "WireKind",
        });
        var payload = SuccessPayload(frame, version);
        CollectionAssert.AreEquivalent(
            classPayload.Select(p => p.Key).ToArray(), payload.Select(p => p.Key).ToArray(), frame.ToJsonString());
        Assert.IsNotNull(payload["previewToken"], frame.ToJsonString());
        var diff = string.Join("\n", payload["changes"]!.AsArray().Select(change => change!["unifiedDiff"]!.GetValue<string>()));
        StringAssert.Contains(diff, kind == "Enum" ? "+public enum WireKind" : "+public delegate int WireKind");

        var applyFrame = await CallAsync("move_type_to_file_apply", kind + "-apply", new()
        {
            ["previewToken"] = payload["previewToken"]!.GetValue<string>(),
        });
        var applied = SuccessPayload(applyFrame, version);
        Assert.AreEqual(true, applied["success"]?.GetValue<bool>(), applyFrame.ToJsonString());
        Assert.IsTrue(File.Exists(workspace.GetPath("SampleLib", "WireKind.cs")));
    }


    [TestMethod]
    [DataRow("2025-11-25")]
    [DataRow("2026-07-28")]
    public async Task ChangeTypeNamespacePreview_StableApply_RawEnvelopeAndConsumerBinding(string version)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var sourcePath = workspace.GetPath("SampleLib", "WireSelected.cs");
        var consumerPath = workspace.GetPath("SampleApp", "WireConsumer.cs");
        await File.WriteAllTextAsync(sourcePath, "namespace Old; public class WireSelected { }\n");
        await File.WriteAllTextAsync(consumerPath, "using W = Old.WireSelected; public class WireConsumer { public W? Value; }\n");

        var requests = new ConcurrentQueue<string>();
        await using var harness = await ProductionParityMcpHarness.CreateAsync("relocation-consumer", version, services =>
        {
            services.AddSingleton(new SecurityOptions { SanctionedRoots = [workspace.RootPath] });
            services.AddMcpServer().WithMessageFilters(filters => filters.AddIncomingFilter(next => async (context, ct) =>
            {
                requests.Enqueue(JsonSerializer.Serialize(context.JsonRpcMessage, McpJsonUtilities.DefaultOptions));
                await next(context, ct);
            }));
        });

        try
        {
            var loaded = await harness.Client.CallToolAsync("workspace_load",
                new Dictionary<string, object?> { ["path"] = workspace.SolutionPath, ["autoRestore"] = false },
                cancellationToken: CancellationToken.None);
            Assert.AreNotEqual(true, loaded.IsError);
            var id = JsonNode.Parse(loaded.Content.OfType<TextContentBlock>().Single().Text)!["workspaceId"]!.GetValue<string>();
            var previewArguments = new Dictionary<string, object?>
            {
                ["workspaceId"] = id,
                ["typeName"] = "WireSelected",
                ["fromNamespace"] = "Old",
                ["toNamespace"] = "New",
            };
            var previewReply = await harness.Client.CallToolAsync("change_type_namespace_preview", previewArguments,
                cancellationToken: CancellationToken.None);
            var token = JsonNode.Parse(previewReply.Content.OfType<TextContentBlock>().Single().Text)!["previewToken"]!.GetValue<string>();
            var applyArguments = new Dictionary<string, object?> { ["previewToken"] = token };
            await harness.Client.CallToolAsync("rename_apply", applyArguments, cancellationToken: CancellationToken.None);

            var incoming = requests.Select(message => JsonNode.Parse(message)!.AsObject()).ToArray();
            var outgoing = harness.RawServerMessages.Select(message => JsonNode.Parse(message)!.AsObject()).ToArray();
            JsonObject ResponseFor(JsonNode request) => outgoing.Single(response => JsonNode.DeepEquals(request["id"], response["id"]));
            JsonObject CheckCall(string tool, Dictionary<string, object?> expectedArguments)
            {
                var request = incoming.Single(message => message["method"]?.GetValue<string>() == "tools/call" &&
                    message["params"]?["name"]?.GetValue<string>() == tool);
                Assert.AreEqual("2.0", request["jsonrpc"]!.GetValue<string>());
                Assert.IsNotNull(request["id"]);
                var parameters = request["params"]!.AsObject();
                Assert.IsTrue(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(expectedArguments), parameters["arguments"]));
                var response = ResponseFor(request);
                Assert.AreEqual("2.0", response["jsonrpc"]!.GetValue<string>());
                if (version == "2026-07-28")
                {
                    var meta = parameters["_meta"]!.AsObject();
                    Assert.AreEqual(version, meta["io.modelcontextprotocol/protocolVersion"]!.GetValue<string>());
                    Assert.IsNotNull(meta["io.modelcontextprotocol/clientInfo"]);
                    Assert.IsNotNull(meta["io.modelcontextprotocol/clientCapabilities"]);
                    Assert.IsNotNull(response["result"]!["_meta"]!["io.modelcontextprotocol/serverInfo"]);
                }
                var result = response["result"]!.AsObject();
                CollectionAssert.AreEquivalent(version == "2026-07-28" ? new[] { "content", "resultType", "_meta" } : new[] { "content" },
                    result.Select(pair => pair.Key).ToArray());
                var text = result["content"]!.AsArray().Single()!.AsObject();
                CollectionAssert.AreEquivalent(new[] { "type", "text" }, text.Select(pair => pair.Key).ToArray());
                Assert.AreEqual("text", text["type"]!.GetValue<string>());
                return SuccessPayload(response, version);
            }

            if (version == "2026-07-28")
            {
                var discovery = incoming.Single(message => message["method"]?.GetValue<string>() == "server/discover");
                Assert.IsNotNull(ResponseFor(discovery)["result"]);
                Assert.IsFalse(incoming.Any(message => message["method"]?.GetValue<string>() == "initialize"));
            }
            else
            {
                var initialize = incoming.Single(message => message["method"]?.GetValue<string>() == "initialize");
                Assert.AreEqual(version, initialize["params"]!["protocolVersion"]!.GetValue<string>());
                Assert.AreEqual(version, ResponseFor(initialize)["result"]!["protocolVersion"]!.GetValue<string>());
                Assert.IsTrue(incoming.Any(message => message["method"]?.GetValue<string>() == "notifications/initialized"));
            }

            var preview = CheckCall("change_type_namespace_preview", previewArguments);
            CollectionAssert.AreEquivalent(new[] { "previewToken", "description", "changes", "warnings", "callsiteUpdates", "guidanceMessage", "_meta" },
                preview.Select(pair => pair.Key).ToArray());
            Assert.AreEqual(token, preview["previewToken"]!.GetValue<string>());
            Assert.IsFalse(string.IsNullOrWhiteSpace(preview["description"]!.GetValue<string>()));
            var changes = preview["changes"]!.AsArray();
            Assert.IsNotEmpty(changes);
            foreach (var item in changes)
            {
                var change = item!.AsObject();
                CollectionAssert.AreEquivalent(new[] { "filePath", "unifiedDiff" }, change.Select(pair => pair.Key).ToArray());
                Assert.IsFalse(string.IsNullOrWhiteSpace(change["filePath"]!.GetValue<string>()));
                Assert.IsFalse(string.IsNullOrWhiteSpace(change["unifiedDiff"]!.GetValue<string>()));
            }
            Assert.IsNull(preview["warnings"]);
            Assert.IsNull(preview["callsiteUpdates"]);
            Assert.IsNull(preview["guidanceMessage"]);
            AssertGateMetadata(preview["_meta"]!.AsObject(), read: true);

            var applied = CheckCall("rename_apply", applyArguments);
            CollectionAssert.AreEquivalent(new[] { "success", "appliedFiles", "error", "mutatedSymbol", "_meta" },
                applied.Select(pair => pair.Key).ToArray());
            Assert.IsTrue(applied["success"]!.GetValue<bool>());
            Assert.IsNull(applied["error"]);
            Assert.IsNull(applied["mutatedSymbol"]);
            AssertGateMetadata(applied["_meta"]!.AsObject(), read: false);
            CollectionAssert.AreEquivalent(new[] { sourcePath, consumerPath },
                applied["appliedFiles"]!.AsArray().Select(file => file!.GetValue<string>()).ToArray(),
                "Stable apply must persist exactly the moved declaration and the repaired cross-project consumer.");

            StringAssert.Contains(await File.ReadAllTextAsync(consumerPath), "New.WireSelected");
            await workspace.LoadAsync(CancellationToken.None);
            var solution = WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId);
            var app = solution.Projects.Single(project => project.Name == "SampleApp");
            var lib = solution.Projects.Single(project => project.Name == "SampleLib");
            var compilation = await app.GetCompilationAsync();
            var consumer = compilation!.GetTypeByMetadataName("WireConsumer");
            var field = (Microsoft.CodeAnalysis.IFieldSymbol)consumer!.GetMembers("Value").Single();
            var projectedType = compilation.GetTypeByMetadataName("New.WireSelected");
            Assert.IsNotNull(projectedType);
            Assert.AreEqual(lib.AssemblyName, projectedType.ContainingAssembly.Name);
            Assert.IsTrue(Microsoft.CodeAnalysis.SymbolEqualityComparer.Default.Equals(projectedType, field.Type));
            Assert.IsFalse(compilation.GetDiagnostics().Any(diagnostic =>
                diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error &&
                diagnostic.Location.SourceTree?.FilePath == consumerPath));
        }
        finally
        {
            foreach (var request in requests)
                Console.WriteLine($"OBSERVED-REQUEST era={version} frame={request}");
            foreach (var response in harness.RawServerMessages)
                Console.WriteLine($"OBSERVED-RESPONSE era={version} frame={response}");
        }
    }

    private static void AssertGateMetadata(JsonObject metadata, bool read)
    {
        var keys = new[] { "gateMode", "queuedMs", "heldMs", "elapsedMs" };
        CollectionAssert.AreEquivalent(read ? keys.Append("autoResolution").ToArray() : keys, metadata.Select(pair => pair.Key).ToArray());
        Assert.IsFalse(string.IsNullOrWhiteSpace(metadata["gateMode"]!.GetValue<string>()));
        foreach (var duration in keys.Skip(1))
            Assert.IsGreaterThanOrEqualTo(0L, metadata[duration]!.GetValue<long>());
        if (read)
            Assert.IsFalse(string.IsNullOrWhiteSpace(metadata["autoResolution"]!.GetValue<string>()));
    }

    private static JsonObject SuccessPayload(JsonObject frame, string version)
    {
        Assert.IsNull(frame["error"], frame.ToJsonString());
        var result = frame["result"]!.AsObject();
        Assert.AreNotEqual(true, result["isError"]?.GetValue<bool>(), frame.ToJsonString());
        if (version == "2026-07-28")
            Assert.AreEqual("complete", result["resultType"]!.GetValue<string>());
        else
            Assert.IsFalse(result.ContainsKey("resultType"));
        var payload = JsonNode.Parse(result["content"]!.AsArray().Single()!["text"]!.GetValue<string>())!.AsObject();
        // A refusal carries a non-null "error"; the apply DTO carries an explicit null on success.
        Assert.IsNull(payload["error"], frame.ToJsonString());
        return payload;
    }
}
