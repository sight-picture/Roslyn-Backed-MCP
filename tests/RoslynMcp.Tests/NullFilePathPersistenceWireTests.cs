using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using RoslynMcp.Core.Models;
using RoslynMcp.Roslyn.Contracts;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// Raw JSON-RPC wire evidence for null-FilePath document persistence refusal on both supported
/// protocol eras. Frames are printed as OBSERVED-WIRE before assertions so a base-commit run
/// captures the pre-fix wire shape as well.
/// </summary>
[TestClass]
public sealed class NullFilePathPersistenceWireTests : IsolatedWorkspaceTestBase
{
    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    [TestMethod]
    [DataRow("2025-11-25", "added")]
    [DataRow("2025-11-25", "changed")]
    [DataRow("2026-07-28", "added")]
    [DataRow("2026-07-28", "changed")]
    public async Task ApplyCodeAction_ReviewedDocumentWithNullFilePath_RefusesInExistingDtoFieldsAcrossProtocolEras(
        string version,
        string changeKind)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        await using var harness = await ProductionParityMcpHarness.CreateAsync(
            "null-filepath-persistence",
            version,
            services =>
            {
                services.AddSingleton(new SecurityOptions { SanctionedRoots = [workspace.RootPath] });
            });

        var loaded = await harness.Client.CallToolAsync(
            "workspace_load",
            new Dictionary<string, object?> { ["path"] = workspace.SolutionPath, ["autoRestore"] = false },
            cancellationToken: CancellationToken.None);
        var workspaceId = JsonNode.Parse(loaded.Content.OfType<TextContentBlock>().Single().Text)!["workspaceId"]!.GetValue<string>();

        var serverServices = harness.Server.Services!;
        var workspaceManager = serverServices.GetRequiredService<IWorkspaceManager>();
        var previewStore = serverServices.GetRequiredService<IPreviewStore>();

        var current = workspaceManager.GetCurrentSolution(workspaceId);
        var sampleLib = current.Projects.Single(project => project.Name == "SampleLib");
        var cat = sampleLib.Documents.Single(document => document.Name == "Cat.cs");
        var dog = sampleLib.Documents.Single(document => document.Name == "Dog.cs");
        var siblingEditText = SourceText.From((await cat.GetTextAsync(CancellationToken.None)).ToString() + "\n// sibling wire edit\n");

        Solution modified;
        switch (changeKind)
        {
            case "added":
                modified = current
                    .WithDocumentText(cat.Id, siblingEditText)
                    .AddDocument(
                        DocumentId.CreateNewId(sampleLib.Id, "WirePathlessAdded.cs"),
                        "WirePathlessAdded.cs",
                        SourceText.From("namespace SampleLib; public class WirePathlessAdded { }\n"),
                        filePath: null);
                break;
            case "changed":
                modified = current
                    .WithDocumentText(cat.Id, siblingEditText)
                    .WithDocumentFilePath(dog.Id, null)
                    .WithDocumentText(dog.Id, SourceText.From("namespace SampleLib; public class Dog { public int Wire => 1; }\n"));
                break;
            default:
                throw new AssertFailedException($"Unknown changeKind: {changeKind}");
        }

        var token = previewStore.Store(
            workspaceId,
            modified,
            workspaceManager.GetCurrentVersion(workspaceId),
            $"Null filepath {changeKind} wire test",
            diffTruncated: false,
            PreviewKind.CodeAction);

        var refusal = await CallPayloadAsync(
            harness,
            "apply_code_action",
            new Dictionary<string, object?> { ["previewToken"] = token },
            version,
            emit: true,
            label: $"null-filepath-{changeKind}");

        var controlSolution = workspaceManager.GetCurrentSolution(workspaceId);
        var controlCat = controlSolution.Projects.Single(p => p.Name == "SampleLib").Documents.Single(d => d.Name == "Cat.cs");
        var controlModified = controlSolution.WithDocumentText(
            controlCat.Id,
            SourceText.From((await controlCat.GetTextAsync(CancellationToken.None)).ToString() + "\n// control wire edit\n"));
        var controlToken = previewStore.Store(
            workspaceId,
            controlModified,
            workspaceManager.GetCurrentVersion(workspaceId),
            "Control apply_code_action wire shape",
            diffTruncated: false,
            PreviewKind.CodeAction);
        var control = await CallPayloadAsync(
            harness,
            "apply_code_action",
            new Dictionary<string, object?> { ["previewToken"] = controlToken },
            version,
            emit: true,
            label: $"control-success-{changeKind}");

        Assert.AreEqual(true, control["success"]?.GetValue<bool>(), control.ToJsonString());
        Assert.AreEqual(false, refusal["success"]?.GetValue<bool>(),
            $"Base returned success:true for null-filepath {changeKind}: " + refusal.ToJsonString());
        Assert.AreEqual(0, refusal["appliedFiles"]!.AsArray().Count);
        Assert.AreEqual("Failed to apply changes to the workspace.", refusal["error"]!.GetValue<string>());
        var extraKeys = refusal.Select(pair => pair.Key).Except(control.Select(pair => pair.Key)).ToArray();
        Assert.IsTrue(
            extraKeys.All(key => key == "error"),
            "Refusal may add only the existing error field to the successful apply shape: " + string.Join(",", extraKeys));
    }

    private static async Task<JsonObject> CallPayloadAsync(
        InMemoryMcpClientServerHarness harness,
        string tool,
        Dictionary<string, object?> args,
        string version,
        bool emit,
        string label)
    {
        var prior = harness.RawServerMessages.Count;
        await harness.Client.CallToolAsync(tool, args, cancellationToken: CancellationToken.None);
        var frame = harness.RawServerMessages
            .Skip(prior)
            .Select(s => JsonNode.Parse(s)!.AsObject())
            .Single(node => node.ContainsKey("id") && (node.ContainsKey("result") || node.ContainsKey("error")));
        if (emit)
        {
            Console.WriteLine($"OBSERVED-WIRE:{version}:{label}:{frame.ToJsonString()}");
        }

        Assert.IsNull(frame["error"], frame.ToJsonString());
        var result = frame["result"]!.AsObject();
        Assert.AreNotEqual(true, result["isError"]?.GetValue<bool>(), frame.ToJsonString());
        if (version == "2026-07-28")
        {
            Assert.AreEqual("complete", result["resultType"]!.GetValue<string>());
        }
        else
        {
            Assert.IsFalse(result.ContainsKey("resultType"));
        }

        return JsonNode.Parse(result["content"]!.AsArray().Single()!["text"]!.GetValue<string>())!.AsObject();
    }
}
