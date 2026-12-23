using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CodeRefactorings;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Helpers;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// Destination-collision wire evidence (release-policy ADR 0041), both protocol eras. Base: the two
/// stable previews return a token and <c>apply_code_action</c> overwrites the occupying file. Change:
/// the previews return an empty <c>previewToken</c> with <c>guidanceMessage</c>; the apply returns
/// <c>success:false</c>. Raw frames are printed as OBSERVED-WIRE before the assertions, so a run on
/// the base commit still emits them.
/// </summary>
[TestClass]
public sealed class DestinationCollisionWireTests : IsolatedWorkspaceTestBase
{
    private const string Occupant = "// occupant\n";

    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    [TestMethod]
    [DataRow("2025-11-25")]
    [DataRow("2026-07-28")]
    public async Task OccupiedDestination_IsRefusedInExistingResponseFields(string version)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var hostPath = workspace.GetPath("SampleLib", "WireHost.cs");
        await File.WriteAllTextAsync(hostPath,
            "namespace SampleLib;\n\npublic class WireHost\n{\n    public int Keep() => 1;\n\n    public int Move() => 2;\n}\n");
        var sourcePath = workspace.GetPath("SampleLib", "WireSource.cs");
        await File.WriteAllTextAsync(sourcePath,
            "namespace SampleLib;\n\npublic class WireStays { }\n\npublic class WireMoves { }\n");
        var providedPath = workspace.GetPath("SampleLib", "WireProvided.cs");

        await using var harness = await ProductionParityMcpHarness.CreateAsync(
            "destination-collision", version,
            services =>
            {
                services.AddSingleton(new SecurityOptions { SanctionedRoots = [workspace.RootPath] });
                services.AddSingleton(new ExecutionGateOptions { OnStale = StalenessPolicy.Off });
                services.AddSingleton<ICodeActionService>(provider => new CodeActionService(
                    provider.GetRequiredService<IWorkspaceManager>(),
                    provider.GetRequiredService<IPreviewStore>(),
                    provider.GetRequiredService<ILogger<CodeActionService>>(),
                    () => new FeatureProviderLoadResult<CodeFixProvider>([], []),
                    () => new FeatureProviderLoadResult<CodeRefactoringProvider>(
                        ImmutableArray.Create<CodeRefactoringProvider>(new AddFileProvider(providedPath)), []),
                    provider.GetRequiredService<IUnexpectedExceptionReporter>()));
            });
        var loaded = await harness.Client.CallToolAsync("workspace_load",
            new Dictionary<string, object?> { ["path"] = workspace.SolutionPath, ["autoRestore"] = false },
            cancellationToken: CancellationToken.None);
        var id = JsonNode.Parse(loaded.Content.OfType<TextContentBlock>().Single().Text)!["workspaceId"]!.GetValue<string>();

        string[] occupied =
        [
            workspace.GetPath("SampleLib", "WireHelper.cs"),
            workspace.GetPath("SampleLib", "WireMoves.cs"),
            providedPath,
        ];
        foreach (var path in occupied)
            await File.WriteAllTextAsync(path, Occupant);

        var extract = await CallPayloadAsync(harness, "extract_type_preview", new()
        {
            ["workspaceId"] = id,
            ["filePath"] = hostPath,
            ["typeName"] = "WireHost",
            ["memberNames"] = new[] { "Move" },
            ["newTypeName"] = "WireHelper",
        }, version);
        var move = await CallPayloadAsync(harness, "move_type_to_file_preview",
            new() { ["workspaceId"] = id, ["sourceFilePath"] = sourcePath, ["typeName"] = "WireMoves" }, version);
        var action = await CallPayloadAsync(harness, "preview_code_action", new()
        {
            ["workspaceId"] = id,
            ["filePath"] = sourcePath,
            ["startLine"] = 1,
            ["startColumn"] = 1,
            ["actionIndex"] = 0,
        }, version);
        var applied = await CallPayloadAsync(harness, "apply_code_action",
            new() { ["previewToken"] = action["previewToken"]!.GetValue<string>() }, version);
        var verifiedAction = await CallPayloadAsync(harness, "preview_code_action", new()
        {
            ["workspaceId"] = id,
            ["filePath"] = sourcePath,
            ["startLine"] = 1,
            ["startColumn"] = 1,
            ["actionIndex"] = 0,
        }, version);
        var verified = await CallPayloadAsync(harness, "apply_with_verify",
            new() { ["previewToken"] = verifiedAction["previewToken"]!.GetValue<string>() }, version);

        foreach (var preview in new[] { extract, move })
        {
            Assert.AreEqual(string.Empty, preview["previewToken"]?.GetValue<string>(), preview.ToJsonString());
            Assert.IsEmpty(preview["changes"]!.AsArray());
            StringAssert.Contains(preview["guidanceMessage"]!.GetValue<string>(), "already exists");
        }

        Assert.AreEqual(false, applied["success"]?.GetValue<bool>(), applied.ToJsonString());
        Assert.IsEmpty(applied["appliedFiles"]!.AsArray());
        StringAssert.Contains(applied["error"]!.GetValue<string>(), "already occupied");
        Assert.AreEqual("apply_failed", verified["status"]?.GetValue<string>(), verified.ToJsonString());
        Assert.IsEmpty(verified["appliedFiles"]!.AsArray());
        StringAssert.Contains(verified["error"]!.GetValue<string>(), "already occupied");
        foreach (var path in occupied)
            Assert.AreEqual(Occupant, await File.ReadAllTextAsync(path), path);
    }

    /// <summary>A preview never tells whether a file exists outside the sanctioned roots.</summary>
    [TestMethod]
    public async Task OutOfRootDestination_ResponseDoesNotRevealWhetherTheFileExists()
    {
        const string Version = "2026-07-28";
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var hostPath = workspace.GetPath("SampleLib", "WireHost.cs");
        await File.WriteAllTextAsync(hostPath,
            "namespace SampleLib;\n\npublic class WireHost\n{\n    public int Keep() => 1;\n\n    public int Move() => 2;\n}\n");
        var sourcePath = workspace.GetPath("SampleLib", "WireSource.cs");
        await File.WriteAllTextAsync(sourcePath,
            "namespace SampleLib;\n\npublic class WireStays { }\n\npublic class WireMoves { }\n");
        var outside = Directory.CreateDirectory(
            Path.Combine(TestTempRoot.Current, "collision-outside-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            await using var harness = await ProductionParityMcpHarness.CreateAsync(
                "destination-collision-outside", Version,
                services =>
                {
                    services.AddSingleton(new SecurityOptions { SanctionedRoots = [workspace.RootPath] });
                    services.AddSingleton(new ExecutionGateOptions { OnStale = StalenessPolicy.Off });
                });
            var loaded = await harness.Client.CallToolAsync("workspace_load",
                new Dictionary<string, object?> { ["path"] = workspace.SolutionPath, ["autoRestore"] = false },
                cancellationToken: CancellationToken.None);
            var id = JsonNode.Parse(loaded.Content.OfType<TextContentBlock>().Single().Text)!["workspaceId"]!.GetValue<string>();
            var extractTarget = Path.Combine(outside, "Extracted.cs");
            var moveTarget = Path.Combine(outside, "Moved.cs");

            async Task<string[]> PreviewBothAsync()
            {
                var extract = await CallPayloadAsync(harness, "extract_type_preview", new()
                {
                    ["workspaceId"] = id,
                    ["filePath"] = hostPath,
                    ["typeName"] = "WireHost",
                    ["memberNames"] = new[] { "Move" },
                    ["newTypeName"] = "WireHelper",
                    ["newFilePath"] = extractTarget,
                }, Version);
                var move = await CallPayloadAsync(harness, "move_type_to_file_preview", new()
                {
                    ["workspaceId"] = id,
                    ["sourceFilePath"] = sourcePath,
                    ["typeName"] = "WireMoves",
                    ["targetFilePath"] = moveTarget,
                }, Version);
                return [WithoutTokenValue(extract), WithoutTokenValue(move)];
            }

            var absent = await PreviewBothAsync();
            await File.WriteAllTextAsync(extractTarget, Occupant);
            await File.WriteAllTextAsync(moveTarget, Occupant);
            var present = await PreviewBothAsync();

            CollectionAssert.AreEqual(absent, present);
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    // The token is random; only whether one was issued is part of the comparison.
    private static string WithoutTokenValue(JsonObject preview)
    {
        preview.Remove("_meta"); // per-call timings
        preview["previewToken"] = preview["previewToken"]!.GetValue<string>().Length == 0 ? "" : "<token>";
        return preview.ToJsonString();
    }

    private static async Task<JsonObject> CallPayloadAsync(
        InMemoryMcpClientServerHarness harness, string tool, Dictionary<string, object?> args, string version)
    {
        var prior = harness.RawServerMessages.Count;
        await harness.Client.CallToolAsync(tool, args, cancellationToken: CancellationToken.None);
        var frame = harness.RawServerMessages.Skip(prior).Select(s => JsonNode.Parse(s)!.AsObject())
            .Single(node => node.ContainsKey("id") && (node.ContainsKey("result") || node.ContainsKey("error")));
        Console.WriteLine("OBSERVED-WIRE:" + version + ":" + tool + ":" + frame.ToJsonString());

        Assert.IsNull(frame["error"], frame.ToJsonString());
        var result = frame["result"]!.AsObject();
        Assert.AreNotEqual(true, result["isError"]?.GetValue<bool>(), frame.ToJsonString());
        return JsonNode.Parse(result["content"]!.AsArray().Single()!["text"]!.GetValue<string>())!.AsObject();
    }

    private sealed class AddFileProvider(string target) : CodeRefactoringProvider
    {
        public override Task ComputeRefactoringsAsync(CodeRefactoringContext context)
        {
            context.RegisterRefactoring(CodeAction.Create("Add file", _ => Task.FromResult(context.Document.Project
                .AddDocument(Path.GetFileName(target), SourceText.From("// generated\n"), filePath: target)
                .Project.Solution), equivalenceKey: "add-file"));
            return Task.CompletedTask;
        }
    }
}
