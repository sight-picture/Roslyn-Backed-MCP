using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using RoslynMcp.Core.Services;
using RoslynMcp.Host.Stdio.Diagnostics;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;
using RoslynMcp.Tests.TestInfrastructure;

namespace RoslynMcp.Tests;

/// <summary>
/// workspace-load-unresolved-sdk-diagnostic: when the workspace's global.json pins an SDK the
/// server machine cannot resolve, the BuildHost fails inside MSBuildWorkspace and the tool returns
/// the released InternalError envelope (category, message and correlationId unchanged) plus the
/// optional <c>unresolvedSdk</c> field: the requested version, the pinning global.json relative to
/// the loaded file's directory, and the remediation. The original BuildHost exception still reaches
/// the server-only event 1001 unwrapped. Raw frames are asserted on both supported protocol eras for
/// load (.slnx, .csproj, project-level pin below a .slnx), explicit reload, and gated stale auto-reload.
/// </summary>
[TestClass]
public sealed class WorkspaceUnresolvedSdkWireTests
{
    private const string LegacyProtocol = "2025-11-25";
    private const string ModernProtocol = "2026-07-28";

    // A version the muxer parses but no SDK will ever carry (feature band 9, patch 99), with
    // roll-forward disabled so no installed SDK can satisfy it on any CI image.
    private const string UnresolvableSdk = "10.0.999";

    private const string BuildHostExceptionType = "Microsoft.CodeAnalysis.MSBuild.RemoteInvocationException";

    private const string ReleasedInternalErrorMessage =
        "An unexpected internal error occurred. Retry once; if the failure repeats, report the correlation ID to the server operator.";

    [TestMethod]
    [DataRow(LegacyProtocol, "load-slnx")]
    [DataRow(LegacyProtocol, "load-csproj")]
    [DataRow(LegacyProtocol, "load-slnx-project-pin")]
    [DataRow(LegacyProtocol, "reload")]
    [DataRow(LegacyProtocol, "gated-auto-reload")]
    [DataRow(null, "load-slnx")]
    [DataRow(null, "load-csproj")]
    [DataRow(null, "load-slnx-project-pin")]
    [DataRow(null, "reload")]
    [DataRow(null, "gated-auto-reload")]
    public async Task UnresolvableGlobalJsonSdk_KeepsInternalErrorEnvelope_AndAddsUnresolvedSdk(string? protocol, string scenario)
    {
        var expectedProtocol = protocol ?? ModernProtocol;
        // The BuildHost resolves the SDK from each project directory, so a pin beside the project
        // (below a root .slnx) is reported by hostfxr and must be accepted too.
        var fixture = SdkPinnedFixture.Create(pinned: scenario.StartsWith("load", StringComparison.Ordinal),
            pinProjectDirectory: scenario == "load-slnx-project-pin");
        var events = new CapturingServerObservabilitySink();
        try
        {
            await using var harness = await ProductionParityMcpHarness.CreateAsync(
                $"unresolved-sdk-{expectedProtocol}-{scenario}",
                protocol,
                services =>
                {
                    services.AddSingleton(new SecurityOptions { SanctionedRoots = [TestTempRoot.Current] });
                    services.AddSingleton<IServerObservabilitySink>(events);
                });
            Assert.AreEqual(expectedProtocol, harness.Client.NegotiatedProtocolVersion);

            var (tool, envelope) = scenario switch
            {
                "load-slnx" or "load-slnx-project-pin" => ("workspace_load", await CallErrorAsync(harness, "workspace_load", LoadArgs(fixture.Solution))),
                "load-csproj" => ("workspace_load", await CallErrorAsync(harness, "workspace_load", LoadArgs(fixture.Project))),
                "reload" => ("workspace_reload", await ReloadAfterPinAsync(harness, fixture, gated: false)),
                "gated-auto-reload" => ("compile_check", await ReloadAfterPinAsync(harness, fixture, gated: true)),
                _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
            };

            var label = $"[{expectedProtocol}] {scenario}";
            var json = envelope.ToJsonString();

            // Released surface: unchanged.
            Assert.AreEqual(true, envelope["error"]?.GetValue<bool>(), $"{label}: {json}");
            Assert.AreEqual("InternalError", envelope["category"]?.GetValue<string>(), $"{label}: {json}");
            Assert.AreEqual(tool, envelope["tool"]?.GetValue<string>(), $"{label}: {json}");
            Assert.AreEqual(ReleasedInternalErrorMessage, envelope["message"]?.GetValue<string>(), $"{label}: {json}");
            var correlationId = envelope["correlationId"]?.GetValue<string>();
            Assert.IsFalse(string.IsNullOrWhiteSpace(correlationId), $"{label}: {json}");
            Assert.AreNotEqual("unavailable", correlationId, $"{label}: {json}");
            Assert.IsNull(envelope["exceptionType"], $"{label}: InternalError never carries exceptionType. {json}");
            Assert.IsNull(envelope["schemaHint"], $"{label}: {json}");

            // Internal evidence: the original BuildHost exception reaches event 1001 unwrapped.
            var unexpected = events.Events
                .Where(e => e.EventId == LogEvents.UnexpectedFailure && e.Exception.CorrelationId == correlationId)
                .ToList();
            Assert.HasCount(1, unexpected, $"{label}: exactly one event 1001 for {correlationId}.");
            CollectionAssert.AreEqual(new[] { BuildHostExceptionType }, unexpected[0].Exception.ExceptionTypes.ToArray(),
                $"{label}: the underlying exception must be preserved, not wrapped or replaced.");

            // The one additive optional field.
            var sdk = envelope["unresolvedSdk"] as JsonObject;
            Assert.IsNotNull(sdk, $"{label}: the envelope must carry unresolvedSdk. {json}");
            Assert.AreEqual(UnresolvableSdk, sdk["requestedVersion"]?.GetValue<string>(), $"{label}: {json}");
            // Relative to the loaded file's directory (operator ruling 2026-12-09), never absolute.
            var expectedGlobalJson = scenario switch
            {
                "load-csproj" => "../global.json",
                "load-slnx-project-pin" => "App/global.json",
                _ => "global.json",
            };
            Assert.AreEqual(expectedGlobalJson, sdk["globalJson"]?.GetValue<string>(), $"{label}: {json}");
            var remediation = sdk["remediation"]?.GetValue<string>();
            StringAssert.Contains(remediation, UnresolvableSdk, $"{label}: {json}");
            StringAssert.Contains(remediation, expectedGlobalJson, $"{label}: {json}");
            Assert.IsFalse(json.Contains("hostfxr", StringComparison.OrdinalIgnoreCase),
                $"{label}: raw resolver text must never reach the client. {json}");
            Assert.IsFalse(json.Contains(fixture.Root, StringComparison.OrdinalIgnoreCase) ||
                           json.Contains(fixture.Root.Replace("\\", "\\\\", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase),
                $"{label}: no absolute fixture path in the error envelope. {json}");
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(fixture.Root);
        }
    }

    private static async Task<JsonObject> ReloadAfterPinAsync(
        InMemoryMcpClientServerHarness harness, SdkPinnedFixture fixture, bool gated)
    {
        var loaded = await harness.Client.CallToolAsync("workspace_load", LoadArgs(fixture.Solution),
            cancellationToken: CancellationToken.None);
        Assert.IsFalse(loaded.IsError is true, $"initial unpinned load failed: {loaded.TextPayload()}");
        var workspaceId = JsonNode.Parse(loaded.TextPayload())!["workspaceId"]!.GetValue<string>();
        fixture.Pin();
        if (!gated)
            return await CallErrorAsync(harness, "workspace_reload", Args(("workspaceId", workspaceId)));

        harness.Server.Services!.GetRequiredService<IFileWatcherService>().MarkStale(workspaceId, StaleReasons.ExternalEdit);
        return await CallErrorAsync(harness, "compile_check", Args(("workspaceId", workspaceId)));
    }

    private static async Task<JsonObject> CallErrorAsync(
        InMemoryMcpClientServerHarness harness, string tool, IReadOnlyDictionary<string, object?> arguments)
    {
        var before = harness.RawServerMessages.Count;
        var result = await harness.Client.CallToolAsync(tool, arguments, cancellationToken: CancellationToken.None);
        Assert.IsTrue(result.IsError, $"{tool}: expected isError=true, got {result.TextPayload()}");
        var frames = harness.RawServerMessages.Skip(before)
            .Select(static raw => JsonNode.Parse(raw))
            .OfType<JsonObject>()
            .Where(static message => message.ContainsKey("id") && (message["result"] is not null || message["error"] is not null))
            .ToList();
        Assert.HasCount(1, frames, $"{tool}: expected exactly one response frame.");
        Assert.IsNull(frames[0]["error"], $"{tool}: tool failures answer in result, not the JSON-RPC error channel.");
        var wire = Assert.IsInstanceOfType<JsonObject>(frames[0]["result"]);
        Assert.AreEqual(true, wire["isError"]?.GetValue<bool>());
        return Assert.IsInstanceOfType<JsonObject>(JsonNode.Parse(wire["content"]![0]!["text"]!.GetValue<string>()));
    }

    private static Dictionary<string, object?> LoadArgs(string path) =>
        Args(("path", path), ("prewarm", false), ("autoRestore", false));

    private static Dictionary<string, object?> Args(params (string Name, object? Value)[] values) =>
        values.ToDictionary(static value => value.Name, static value => value.Value, StringComparer.Ordinal);

    private sealed record SdkPinnedFixture(string Root, string Solution, string Project)
    {
        public static SdkPinnedFixture Create(bool pinned, bool pinProjectDirectory = false)
        {
            var root = Path.Combine(TestTempRoot.Current, "unresolved-sdk-" + Guid.NewGuid().ToString("N"));
            var projectDirectory = Path.Combine(root, "App");
            Directory.CreateDirectory(projectDirectory);
            var project = Path.Combine(projectDirectory, "App.csproj");
            File.WriteAllText(project,
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
            File.WriteAllText(Path.Combine(projectDirectory, "Class1.cs"), "namespace App; public sealed class Class1 { }");
            var solution = Path.Combine(root, "App.slnx");
            File.WriteAllText(solution, "<Solution><Project Path=\"App/App.csproj\" /></Solution>");
            var fixture = new SdkPinnedFixture(root, Path.GetFullPath(solution), Path.GetFullPath(project));
            if (pinned) fixture.Pin(pinProjectDirectory ? projectDirectory : root);
            return fixture;
        }

        public void Pin() => Pin(Root);

        public void Pin(string directory) => File.WriteAllText(Path.Combine(directory, "global.json"),
            "{\"sdk\":{\"version\":\"" + UnresolvableSdk + "\",\"rollForward\":\"disable\"}}");
    }
}
