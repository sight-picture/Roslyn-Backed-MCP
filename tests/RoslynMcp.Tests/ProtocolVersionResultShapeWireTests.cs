using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RoslynMcp.Host.Stdio.Middleware;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// Pins the per-era <c>tools/call</c> result shape a producer-owned <see cref="CallToolResult"/>
/// takes through <see cref="StructuredCallToolFilter"/> (ADR 0003, ADR 0051).
/// </summary>
[TestClass]
public sealed class ProtocolVersionResultShapeWireTests
{
    private const string ObjectToolName = "synthetic_object_result";
    private const string ArrayToolName = "synthetic_array_result";
    private const string LegacyProtocol = "2025-11-25";
    private const string ModernProtocol = "2026-07-28";

    [TestMethod]
    public async Task ObjectSchema_ResultShapeAndMetadataMatchNegotiatedProtocol()
    {
        var protocols = new (string? Requested, string Expected, bool Modern)[]
        {
            (LegacyProtocol, LegacyProtocol, false),
            (null, ModernProtocol, true),
        };

        foreach (var protocol in protocols)
        {
            await using var harness = await CreateHarnessAsync(protocol.Requested);
            Assert.AreEqual(protocol.Expected, harness.Client.NegotiatedProtocolVersion);

            var (schema, structured) = await CallAndAssertEnvelopeMetadataAsync(
                harness,
                ObjectToolName,
                protocol.Modern);

            // Every era advertises the tool's natural object schema: the SDK passes an
            // object-rooted schema and an explicit result through unchanged.
            Assert.AreEqual("object", schema["type"]?.GetValue<string>(), schema.ToJsonString());
            Assert.AreEqual(JsonValueKind.Object, structured.ValueKind);
            Assert.IsFalse(
                structured.TryGetProperty("result", out _),
                $"An object result must never be enveloped: {structured.GetRawText()}");
            Assert.IsTrue(
                GeneratedJsonSchemaMatcher.Matches(structured, schema),
                $"Structured result does not match the {protocol.Expected} advertised schema: {structured.GetRawText()}");
            CollectionAssert.AreEqual(
                new[] { "alpha", "beta" },
                structured.GetProperty("items").EnumerateArray().Select(static item => item.GetString()).ToArray());
        }
    }

    [TestMethod]
    public async Task ArraySchema_ModernProtocolKeepsNaturalArrayShape()
    {
        await using var harness = await CreateHarnessAsync(protocolVersion: null);
        Assert.AreEqual(ModernProtocol, harness.Client.NegotiatedProtocolVersion);

        var (schema, structured) = await CallAndAssertEnvelopeMetadataAsync(
            harness,
            ArrayToolName,
            modern: true);

        Assert.AreEqual("array", schema["type"]?.GetValue<string>(), schema.ToJsonString());
        Assert.AreEqual(JsonValueKind.Array, structured.ValueKind);
        Assert.IsTrue(
            GeneratedJsonSchemaMatcher.Matches(structured, schema),
            $"Structured result does not match the {ModernProtocol} advertised schema: {structured.GetRawText()}");
        CollectionAssert.AreEqual(
            new[] { "alpha", "beta" },
            structured.EnumerateArray().Select(static item => item.GetString()).ToArray());
    }

    [TestMethod]
    public async Task ArraySchema_LegacyProtocolReceivesProducerArrayWithoutEnvelope()
    {
        // ADR 0051 known limit: the server no longer wraps a non-object result as { result: ... }
        // for pre-2026-07-28 clients. The SDK passes the explicit CallToolResult through, and since
        // SDK 2.4 it advertises an object-rooted legacy schema whose result branch admits only null,
        // so a server-side envelope would contradict it. The raw array satisfies neither the
        // structuredContent object rule nor that schema. Shipped tools never reach this path; the
        // catalog guard Batch1OutputSchemaTests.EveryStructuredToolPublishesAnObjectRootedSchemaThroughCatalog
        // fails if one ever declares a non-object output schema.
        await using var harness = await CreateHarnessAsync(LegacyProtocol);
        Assert.AreEqual(LegacyProtocol, harness.Client.NegotiatedProtocolVersion);

        var (schema, structured) = await CallAndAssertEnvelopeMetadataAsync(
            harness,
            ArrayToolName,
            modern: false);

        Assert.AreEqual("object", schema["type"]?.GetValue<string>(), schema.ToJsonString());
        Assert.AreEqual(JsonValueKind.Array, structured.ValueKind, structured.GetRawText());
        Assert.IsFalse(
            GeneratedJsonSchemaMatcher.Matches(structured, schema),
            $"The raw legacy array unexpectedly satisfies the advertised schema {schema.ToJsonString()}");
        CollectionAssert.AreEqual(
            new[] { "alpha", "beta" },
            structured.EnumerateArray().Select(static item => item.GetString()).ToArray());
    }

    private static async Task<(JsonNode Schema, JsonElement Structured)> CallAndAssertEnvelopeMetadataAsync(
        InMemoryMcpClientServerHarness harness,
        string toolName,
        bool modern)
    {
        var tools = await harness.Client.ListToolsAsync(
            new ListToolsRequestParams(),
            CancellationToken.None);
        var advertised = tools.Tools.Single(tool => tool.Name == toolName).OutputSchema;
        Assert.IsNotNull(advertised);
        var schema = JsonNode.Parse(advertised.Value.GetRawText());
        Assert.IsNotNull(schema);

        var priorMessageCount = harness.RawServerMessages.Count;
        _ = await harness.Client.CallToolAsync(
            toolName,
            cancellationToken: CancellationToken.None);
        var result = FindSingleNewResult(harness.RawServerMessages, priorMessageCount);

        Assert.AreEqual("result-meta", result.GetProperty("_meta").GetProperty("sentinel").GetString());
        if (modern)
        {
            Assert.AreEqual("complete", result.GetProperty("resultType").GetString());
        }
        else
        {
            Assert.IsFalse(result.TryGetProperty("resultType", out _));
        }

        var text = result.GetProperty("content")[0];
        Assert.AreEqual("text-meta", text.GetProperty("_meta").GetProperty("sentinel").GetString());
        var annotations = text.GetProperty("annotations");
        CollectionAssert.AreEqual(
            new[] { "assistant" },
            annotations.GetProperty("audience").EnumerateArray().Select(static item => item.GetString()).ToArray());
        Assert.AreEqual(0.75, annotations.GetProperty("priority").GetDouble(), 0.001);

        return (schema, result.GetProperty("structuredContent"));
    }

    private static async Task<InMemoryMcpClientServerHarness> CreateHarnessAsync(string? protocolVersion)
    {
        var services = new ServiceCollection();
        services
            .AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation
                {
                    Name = "result-shape-test",
                    Version = "1.0.0",
                };
            })
            .WithTools<SyntheticResultTools>()
            .WithRequestFilters(static filters =>
                filters.AddCallToolFilter(StructuredCallToolFilter.Create));
        var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<McpServerOptions>>().Value;

        return await InMemoryMcpClientServerHarness.CreateAsync(
            transportName: $"result-shape-{protocolVersion ?? "modern"}",
            clientCapabilities: new ClientCapabilities(),
            clientHandlers: new McpClientHandlers(),
            disposalFailureContext: "protocol-result-shape",
            cancellationToken: CancellationToken.None,
            protocolVersion: protocolVersion,
            serverOptions: options,
            serverServicesFactory: () => provider,
            captureServerMessages: true);
    }

    private static JsonElement FindSingleNewResult(
        IReadOnlyList<string> rawMessages,
        int priorMessageCount)
    {
        var results = rawMessages
            .Skip(priorMessageCount)
            .Select(static rawMessage => JsonNode.Parse(rawMessage))
            .OfType<JsonObject>()
            .Where(static message => message["result"] is not null)
            .Select(static message => JsonSerializer.SerializeToElement(message["result"]))
            .ToArray();

        Assert.HasCount(1, results);
        return results[0];
    }

    private static CallToolResult CreateResult(string structuredJson)
    {
        using var structuredDocument = JsonDocument.Parse(structuredJson);
        return new CallToolResult
        {
            Meta = new JsonObject { ["sentinel"] = "result-meta" },
            ResultType = "complete",
            StructuredContent = structuredDocument.RootElement.Clone(),
            Content =
            [
                new TextContentBlock
                {
                    Text = structuredJson,
                    Meta = new JsonObject { ["sentinel"] = "text-meta" },
                    Annotations = new Annotations
                    {
                        Audience = [Role.Assistant],
                        Priority = 0.75F,
                    },
                },
            ],
        };
    }

    public sealed record SyntheticItems(IReadOnlyList<string> Items);

    [McpServerToolType]
    private sealed class SyntheticResultTools
    {
        [McpServerTool(Name = ObjectToolName, OutputSchemaType = typeof(SyntheticItems), UseStructuredContent = true)]
        public static CallToolResult GetObjectResult() =>
            CreateResult("{\"items\":[\"alpha\",\"beta\"]}");

        [McpServerTool(Name = ArrayToolName, OutputSchemaType = typeof(string[]), UseStructuredContent = true)]
        public static CallToolResult GetArrayResult() =>
            CreateResult("[\"alpha\",\"beta\"]");
    }
}
