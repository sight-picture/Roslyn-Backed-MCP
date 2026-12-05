using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RoslynMcp.Host.Stdio;
using RoslynMcp.Host.Stdio.Middleware;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

[TestClass]
public sealed class UnknownToolWireTests
{
    private const int InvalidParamsCode = -32602;
    private const string UnknownToolName = "definitely_not_a_roslyn_tool_xyz";

    private static readonly (string? RequestedVersion, string ExpectedVersion)[] ProtocolEras =
    [
        ("2025-11-25", "2025-11-25"),
        (null, "2026-07-28"),
    ];

    [TestMethod]
    public async Task UnknownToolName_ReturnsInvalidParamsProtocolError()
    {
        foreach (var (requestedVersion, expectedVersion) in ProtocolEras)
        {
            await using var harness = await CreateHarnessAsync(requestedVersion, expectedVersion);
            Assert.AreEqual(expectedVersion, harness.Client.NegotiatedProtocolVersion);

            var priorMessageCount = harness.RawServerMessages.Count;
            await Assert.ThrowsAsync<McpException>(async () => await harness.Client.CallToolAsync(
                UnknownToolName,
                cancellationToken: CancellationToken.None));

            var frame = FindSingleNewResponseFrame(harness.RawServerMessages, priorMessageCount);
            Assert.IsNotNull(frame["error"], frame.ToJsonString());
            Assert.IsNull(frame["result"], frame.ToJsonString());
            Assert.AreEqual(InvalidParamsCode, frame["error"]!["code"]!.GetValue<int>());
            StringAssert.Contains(
                frame["error"]!["message"]!.GetValue<string>(),
                UnknownToolName,
                StringComparison.Ordinal);
        }
    }

    private static JsonObject FindSingleNewResponseFrame(
        IReadOnlyList<string> messages,
        int priorCount)
    {
        var added = messages.Skip(priorCount).ToArray();
        var frames = added
            .Select(line => JsonNode.Parse(line) as JsonObject)
            .Where(node => node is not null && node.ContainsKey("id"))
            .Cast<JsonObject>()
            .ToArray();
        Assert.HasCount(1, frames, $"Expected one JSON-RPC response frame, got {added.Length} new message(s).");
        return frames[0];
    }

    private static Task<InMemoryMcpClientServerHarness> CreateHarnessAsync(
        string? requestedVersion,
        string expectedVersion)
    {
        var hostAssembly = typeof(HostAssemblyMarker).Assembly;
        var services = new ServiceCollection();
        services
            .AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation
                {
                    Name = "unknown-tool-wire-test",
                    Version = "1.0.0",
                };
            })
            .WithToolsFromAssembly(hostAssembly)
            .WithRequestFilters(filters => filters.AddCallToolFilter(StructuredCallToolFilter.Create));
        var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<McpServerOptions>>().Value;

        return InMemoryMcpClientServerHarness.CreateAsync(
            transportName: $"unknown-tool-wire-{expectedVersion}",
            clientCapabilities: new ClientCapabilities(),
            clientHandlers: new McpClientHandlers(),
            disposalFailureContext: $"unknown-tool-wire-{expectedVersion}",
            cancellationToken: CancellationToken.None,
            protocolVersion: requestedVersion,
            serverOptions: options,
            serverServicesFactory: () => provider,
            captureServerMessages: true);
    }
}
