using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// di-registrations-typeof-single-factory-keyed wire evidence (release-policy Rule 1), both
/// protocol eras: <c>get_di_registrations</c> keeps its response shape and replaces
/// <c>unknown</c>/key-as-implementation rows and cross-key override chains with correct ones.
/// Raw frames are printed as OBSERVED-WIRE before the assertions, so a run on the base commit
/// still emits them.
/// </summary>
[TestClass]
public sealed class DiRegistrationFormsWireTests : IsolatedWorkspaceTestBase
{
    private const string _source = """
        using Microsoft.Extensions.DependencyInjection;
        using Microsoft.Extensions.DependencyInjection.Extensions;
        namespace SampleLib;
        public interface IThing { }
        public sealed class Impl : IThing { }
        public static class Forms
        {
            public static void Register(IServiceCollection services)
            {
                services.AddScoped(typeof(Impl));
                services.AddSingleton<IThing, Impl>();
                services.AddKeyedScoped<IThing>("a");
                services.AddKeyedSingleton(typeof(IThing), "b", typeof(Impl));
                services.TryAddKeyedScoped(typeof(IThing), "b", typeof(Impl));
            }
        }
        """;

    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    [TestMethod]
    [DataRow("2025-11-25")]
    [DataRow("2026-07-28")]
    public async Task GetDiRegistrations_ReportsTypeofAndKeyedForms_InTheExistingShape(string version)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        AddDependencyInjectionReferences(workspace, "SampleLib");
        await File.WriteAllTextAsync(workspace.GetPath("SampleLib", "Forms.cs"), _source, CancellationToken.None);

        await using var harness = await ProductionParityMcpHarness.CreateAsync(
            "di-registration-forms", version,
            services => services.AddSingleton(new SecurityOptions { SanctionedRoots = [workspace.RootPath] }));
        var loaded = await harness.Client.CallToolAsync("workspace_load",
            new Dictionary<string, object?> { ["path"] = workspace.SolutionPath, ["autoRestore"] = false },
            cancellationToken: CancellationToken.None);
        var id = JsonNode.Parse(loaded.Content.OfType<TextContentBlock>().Single().Text)!["workspaceId"]!.GetValue<string>();

        var arguments = new Dictionary<string, object?>
        {
            ["workspaceId"] = id,
            ["projectName"] = "SampleLib",
            ["showLifetimeOverrides"] = true,
        };
        Console.WriteLine("OBSERVED-WIRE:" + version + ":request:get_di_registrations:" + System.Text.Json.JsonSerializer.Serialize(arguments));
        var prior = harness.RawServerMessages.Count;
        await harness.Client.CallToolAsync("get_di_registrations", arguments, cancellationToken: CancellationToken.None);
        var frame = harness.RawServerMessages.Skip(prior).Select(s => JsonNode.Parse(s)!.AsObject())
            .Single(node => node.ContainsKey("id") && (node.ContainsKey("result") || node.ContainsKey("error")));
        Console.WriteLine("OBSERVED-WIRE:" + version + ":response:" + frame.ToJsonString());

        var result = frame["result"]!.AsObject();
        Assert.AreNotEqual(true, result["isError"]?.GetValue<bool>(), frame.ToJsonString());
        var payload = JsonNode.Parse(result["content"]!.AsArray().Single()!["text"]!.GetValue<string>())!;

        CollectionAssert.AreEqual(
            new[]
            {
                "AddScoped SampleLib.Impl SampleLib.Impl",
                "AddSingleton SampleLib.IThing SampleLib.Impl",
                "AddKeyedScoped SampleLib.IThing SampleLib.IThing",
                "AddKeyedSingleton SampleLib.IThing SampleLib.Impl",
            },
            payload["registrations"]!.AsArray()
                .Select(row => $"{row!["registrationMethod"]} {row["serviceType"]} {row["implementationType"]}")
                .ToArray());
        var chain = payload["overrideChains"]!.AsArray().Single()!;
        CollectionAssert.AreEqual(
            new[] { "AddKeyedSingleton winning", "TryAddKeyedScoped shadowed" },
            chain["registrations"]!.AsArray()
                .Select(row => $"{row!["registrationMethod"]} {row["effectiveStatus"]}")
                .ToArray());
    }
}
