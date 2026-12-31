using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// parameter-object-implicit-use-rebinding wire evidence (release-policy Rule 1), both protocol eras:
/// <c>suggest_refactorings</c> keeps its response shape and stops recommending
/// <c>parameter_object_preview</c> for a method the compiler calls without an explicit call. Raw frames
/// are printed as OBSERVED-WIRE before the assertions, so a run on the base commit still emits them.
/// </summary>
[TestClass]
public sealed class SuggestRefactoringsImplicitUseWireTests : IsolatedWorkspaceTestBase
{
    private const string _source = """
        using System;
        namespace SampleLib;
        public class ImplicitGroupingSource
        {
            public ImplicitGroupingSource GroupBy(Func<int, int> key, Func<int, int> element,
                int a = 0, int b = 0, int c = 0, int d = 0, int e = 0) => this;
        }
        public static class ImplicitGroupingUse
        {
            public static ImplicitGroupingSource Run() => from x in new ImplicitGroupingSource() group x + 1 by x;
        }
        """;

    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    [TestMethod]
    [DataRow("2025-11-25")]
    [DataRow("2026-07-28")]
    public async Task SuggestRefactorings_CompilerChosenUse_GivesManualParameterObjectGuidance(string version)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        await File.WriteAllTextAsync(
            workspace.GetPath("SampleLib", "ImplicitGrouping.cs"), _source, CancellationToken.None);

        await using var harness = await ProductionParityMcpHarness.CreateAsync(
            "suggest-refactorings-implicit-use", version,
            services => services.AddSingleton(new SecurityOptions { SanctionedRoots = [workspace.RootPath] }));
        var loaded = await harness.Client.CallToolAsync("workspace_load",
            new Dictionary<string, object?> { ["path"] = workspace.SolutionPath, ["autoRestore"] = false },
            cancellationToken: CancellationToken.None);
        var id = JsonNode.Parse(loaded.Content.OfType<TextContentBlock>().Single().Text)!["workspaceId"]!.GetValue<string>();

        var arguments = new Dictionary<string, object?>
        {
            ["workspaceId"] = id,
            ["projectName"] = "SampleLib",
            ["limit"] = 1000,
        };
        Console.WriteLine("OBSERVED-WIRE:" + version + ":request:suggest_refactorings:" + JsonSerializer.Serialize(arguments));
        var prior = harness.RawServerMessages.Count;
        var elapsed = Stopwatch.StartNew();
        await harness.Client.CallToolAsync("suggest_refactorings", arguments, cancellationToken: CancellationToken.None);
        var frame = harness.RawServerMessages.Skip(prior).Select(s => JsonNode.Parse(s)!.AsObject())
            .Single(node => node.ContainsKey("id") && (node.ContainsKey("result") || node.ContainsKey("error")));
        Console.WriteLine($"OBSERVED-WIRE:{version}:elapsedMs={elapsed.ElapsedMilliseconds}");
        Console.WriteLine("OBSERVED-WIRE:" + version + ":response:" + frame.ToJsonString());

        var result = frame["result"]!.AsObject();
        Assert.AreNotEqual(true, result["isError"]?.GetValue<bool>(), frame.ToJsonString());
        var payload = JsonNode.Parse(result["content"]!.AsArray().Single()!["text"]!.GetValue<string>())!;
        var suggestion = payload["suggestions"]!.AsArray().Single(row =>
            row!["category"]!.GetValue<string>() == "parameter-count"
            && row["targetSymbol"]!.GetValue<string>() == "GroupBy")!;

        StringAssert.EndsWith(suggestion["description"]!.GetValue<string>(),
            "Review the declaration and dispatch contract, then introduce a parameter object manually.");
        CollectionAssert.AreEqual(new[] { "compile_check" },
            suggestion["recommendedTools"]!.AsArray().Select(tool => tool!.GetValue<string>()).ToArray());
    }
}
