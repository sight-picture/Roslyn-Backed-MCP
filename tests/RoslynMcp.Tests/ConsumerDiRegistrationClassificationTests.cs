using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using RoslynMcp.Core.Models;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// find-consumers-generic-di-classification: a type named in a generic DI registration call is
/// reported by <c>find_consumers</c> as <c>DIRegistration</c>, not <c>GenericArgument</c>. The wire
/// test (release-policy Rule 1) prints both protocol eras as OBSERVED-WIRE before asserting, so a run
/// on the base commit still emits the frames.
/// </summary>
[TestClass]
public sealed class ConsumerDiRegistrationClassificationTests : IsolatedWorkspaceTestBase
{
    private const string _fixture = """
        using System.Collections.Generic;
        using Microsoft.Extensions.DependencyInjection;
        using Microsoft.Extensions.DependencyInjection.Extensions;
        using static Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions;

        namespace SampleLib;

        public interface IDiTarget { }

        public sealed class DiTarget : IDiTarget, Microsoft.Extensions.Hosting.IHostedService
        {
            public System.Threading.Tasks.Task StartAsync(System.Threading.CancellationToken ct) => System.Threading.Tasks.Task.CompletedTask;
            public System.Threading.Tasks.Task StopAsync(System.Threading.CancellationToken ct) => System.Threading.Tasks.Task.CompletedTask;
        }

        public static class MemberAccessShape
        {
            public static void Configure(IServiceCollection services) => services.AddScoped<IDiTarget, DiTarget>();
        }

        public static class ConditionalAccessShape
        {
            public static void Configure(IServiceCollection? services) => services?.AddScoped<IDiTarget, DiTarget>();
        }

        public static class UsingStaticShape
        {
            public static void Configure(IServiceCollection services) => AddTransient<IDiTarget, DiTarget>(services);
        }

        public static class TryAddShape
        {
            public static void Configure(IServiceCollection services) => services.TryAddScoped<IDiTarget, DiTarget>();
        }

        public static class TryAddKeyedShape
        {
            public static void Configure(IServiceCollection services) => services.TryAddKeyedScoped<IDiTarget, DiTarget>("k");
        }

        public static class HostedServiceShape
        {
            public static void Configure(IServiceCollection services) => services.AddHostedService<DiTarget>();
        }

        public static class NonRegistrationShape
        {
            public static object Create() => new List<DiTarget>();
        }
        """;

    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    [TestMethod]
    public async Task FindConsumers_GenericRegistrationCallShapes_ClassifyAsDIRegistration()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        await WriteFixtureAsync(workspace);
        await workspace.LoadAsync(CancellationToken.None);

        var result = await ConsumerAnalysisService.FindConsumersAsync(
            workspace.WorkspaceId, SymbolLocator.ByMetadataName("SampleLib.DiTarget"), CancellationToken.None);

        Assert.IsNotNull(result);
        var actual = result.Consumers
            .ToDictionary(c => c.TypeName, c => string.Join(",", c.DependencyKinds));
        foreach (var shape in new[]
        {
            "MemberAccessShape", "ConditionalAccessShape", "UsingStaticShape",
            "TryAddShape", "TryAddKeyedShape", "HostedServiceShape",
        })
        {
            Assert.AreEqual("DIRegistration", actual[shape], shape);
        }

        Assert.AreEqual("GenericArgument", actual["NonRegistrationShape"], "A non-registration generic must not be reclassified.");
    }

    [TestMethod]
    [DataRow("2025-11-25")]
    [DataRow("2026-07-28")]
    public async Task FindConsumers_Wire_ReportsDIRegistration(string version)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        await WriteFixtureAsync(workspace);

        await using var harness = await ProductionParityMcpHarness.CreateAsync(
            "find-consumers-di", version,
            services => services.AddSingleton(new SecurityOptions { SanctionedRoots = [workspace.RootPath] }));
        var loaded = await harness.Client.CallToolAsync("workspace_load",
            new Dictionary<string, object?> { ["path"] = workspace.SolutionPath, ["autoRestore"] = false },
            cancellationToken: CancellationToken.None);
        var id = JsonNode.Parse(loaded.Content.OfType<TextContentBlock>().Single().Text)!["workspaceId"]!.GetValue<string>();

        var arguments = new Dictionary<string, object?> { ["workspaceId"] = id, ["metadataName"] = "SampleLib.DiTarget" };
        var prior = harness.RawServerMessages.Count;
        await harness.Client.CallToolAsync("find_consumers", arguments, cancellationToken: CancellationToken.None);
        var rawFrame = harness.RawServerMessages.Skip(prior)
            .Single(message => JsonNode.Parse(message)!.AsObject().ContainsKey("result"));
        Console.WriteLine($"OBSERVED-WIRE era={version} tool=find_consumers request={JsonSerializer.Serialize(arguments)} response={rawFrame}");

        var frame = JsonNode.Parse(rawFrame)!["result"]!.AsObject();
        Assert.AreNotEqual(true, frame["isError"]?.GetValue<bool>(), rawFrame);
        var payload = JsonNode.Parse(frame["content"]!.AsArray().Single()!["text"]!.GetValue<string>())!;
        var consumer = payload["consumers"]!.AsArray()
            .Single(c => c!["typeName"]!.GetValue<string>() == "MemberAccessShape")!;
        Assert.AreEqual("DIRegistration", consumer["dependencyKinds"]!.AsArray().Single()!.GetValue<string>());
    }

    private static async Task WriteFixtureAsync(IsolatedWorkspaceScope workspace)
    {
        AddDependencyInjectionReferences(workspace, "SampleLib");
        await File.WriteAllTextAsync(workspace.GetPath("SampleLib", "DiConsumers.cs"), _fixture, CancellationToken.None);
    }
}
