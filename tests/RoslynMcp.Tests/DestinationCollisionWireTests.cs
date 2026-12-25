using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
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
/// New-file destination wire evidence (release-policy ADR 0041), both protocol eras. Occupied destinations: base,
/// the two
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

        await using var harness = await CreateHarnessAsync(
            "destination-collision", workspace, version, new AddFileProvider(providedPath));
        var id = await LoadAsync(harness, workspace);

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

    /// <summary>
    /// MSBuildWorkspace writes an added document as projectDir/Folders/Name with the .cs extension, whatever
    /// its FilePath says. A destination with another extension therefore overwrote the sibling .cs file.
    /// One route per caller-supplied destination parameter: create, move file, move type, extract type and
    /// namespace relocation each refuse in their own preview.
    /// </summary>
    [TestMethod]
    [DataRow("2025-11-25")]
    [DataRow("2026-07-28")]
    public async Task NonSourceDestination_PreviewsAreRefusedAndSiblingSourceSurvives(string version)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        string Lib(string name) => workspace.GetPath("SampleLib", name);
        await File.WriteAllTextAsync(Lib("NsrMoveSource.cs"), "namespace SampleLib;\n\npublic class NsrMoveSource { }\n");
        await File.WriteAllTextAsync(Lib("NsrPair.cs"),
            "namespace SampleLib;\n\npublic class NsrPairStays { }\n\npublic class NsrPairMoves { }\n");
        await File.WriteAllTextAsync(Lib("NsrHolder.cs"),
            "namespace SampleLib;\n\npublic class NsrHolder\n{\n    public static int Keep() => 1;\n\n    public static int Move() => 2;\n}\n");
        await File.WriteAllTextAsync(Lib("NsrNs.cs"),
            "namespace SampleLib.NsrOld;\n\npublic class NsrNsStays { }\n\npublic class NsrNsMoves { }\n");
        string[] names = ["NsrCreate", "NsrMoveFile", "NsrMoveType", "NsrExtract", "NsrNamespace"];
        foreach (var name in names)
            await File.WriteAllTextAsync(Lib(name + ".cs"), Occupant);

        await using var harness = await CreateHarnessAsync("non-source-destination", workspace, version);
        var id = await LoadAsync(harness, workspace);

        (string Preview, string Apply, Dictionary<string, object?> Args)[] routes =
        [
            ("create_file_preview", "create_file_apply", new()
            {
                ["projectName"] = "SampleLib", ["filePath"] = Lib("NsrCreate.txt"), ["content"] = "not csharp\n",
            }),
            ("move_file_preview", "move_file_apply", new()
            {
                ["sourceFilePath"] = Lib("NsrMoveSource.cs"), ["targetFilePath"] = Lib("NsrMoveFile.txt"),
            }),
            ("move_type_to_file_preview", "move_type_to_file_apply", new()
            {
                ["sourceFilePath"] = Lib("NsrPair.cs"), ["typeName"] = "NsrPairMoves",
                ["targetFilePath"] = Lib("NsrMoveType.txt"),
            }),
            ("extract_type_preview", "extract_type_apply", new()
            {
                ["filePath"] = Lib("NsrHolder.cs"), ["typeName"] = "NsrHolder", ["memberNames"] = new[] { "Move" },
                ["newTypeName"] = "NsrExtracted", ["newFilePath"] = Lib("NsrExtract.txt"),
            }),
            ("change_type_namespace_preview", "apply_with_verify", new()
            {
                ["typeName"] = "NsrNsMoves", ["fromNamespace"] = "SampleLib.NsrOld", ["toNamespace"] = "SampleLib.NsrNew",
                ["newFilePath"] = Lib("NsrNamespace.txt"),
            }),
        ];

        var previews = new List<JsonObject>();
        foreach (var route in routes)
        {
            route.Args["workspaceId"] = id;
            var preview = await CallPayloadAsync(harness, route.Preview, route.Args, version);
            previews.Add(preview);
            // A refused preview stores nothing. When one is issued, redeem it so the frames show the effect.
            if (preview["previewToken"]!.GetValue<string>() is { Length: > 0 } token)
                await CallPayloadAsync(harness, route.Apply, new() { ["previewToken"] = token }, version);
        }

        foreach (var name in names)
        {
            Assert.AreEqual(Occupant, await File.ReadAllTextAsync(Lib(name + ".cs")), name);
            Assert.IsFalse(File.Exists(Lib(name + ".txt")), name);
        }

        foreach (var preview in previews)
        {
            Assert.AreEqual(string.Empty, preview["previewToken"]?.GetValue<string>(), preview.ToJsonString());
            Assert.IsEmpty(preview["changes"]!.AsArray());
            StringAssert.Contains(preview["guidanceMessage"]!.GetValue<string>(), "different path");
        }
    }

    /// <summary>
    /// Code actions and code fixes reach no preview check, so apply itself refuses an added document that
    /// MSBuildWorkspace would write elsewhere: another extension, or a subfolder path without folders. A caller
    /// destination that only spells a source path differently (forward slashes, "..") still applies.
    /// </summary>
    [TestMethod]
    [DataRow("2025-11-25")]
    [DataRow("2026-07-28")]
    public async Task DivergentAddedDocument_ApplyIsRefusedOnEveryRoute(string version)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        string Lib(string name) => workspace.GetPath("SampleLib", name);
        var fixPath = Lib("NsrFix.cs");
        await File.WriteAllTextAsync(fixPath,
            "namespace SampleLib;\n\npublic class NsrFix\n{\n    public void Run()\n    {\n        int unused;\n    }\n}\n");
        string[] occupants = ["NsrAction.cs", "NsrNested.cs", "NsrCodeFix.cs"];
        foreach (var name in occupants)
            await File.WriteAllTextAsync(Lib(name), Occupant);
        var otherExtension = Lib("NsrAction.txt");
        var folderless = workspace.GetPath("SampleLib", "NsrSub", "NsrNested.cs");
        var respelled = Lib("NsrNone").Replace('\\', '/') + "/../NsrRespelled.cs";
        var fixTarget = Lib("NsrCodeFix.txt");

        await using var harness = await CreateHarnessAsync(
            "divergent-added-document", workspace, version, new AddFileProvider(otherExtension, folderless),
            new AddFileCodeFixRegistry(fixTarget));
        var id = await LoadAsync(harness, workspace);

        async Task<JsonObject> ApplyActionAsync(int actionIndex, string applyTool)
        {
            var preview = await CallPayloadAsync(harness, "preview_code_action", new()
            {
                ["workspaceId"] = id,
                ["filePath"] = fixPath,
                ["startLine"] = 1,
                ["startColumn"] = 1,
                ["actionIndex"] = actionIndex,
            }, version);
            return await CallPayloadAsync(harness, applyTool,
                new() { ["previewToken"] = preview["previewToken"]!.GetValue<string>() }, version);
        }

        var otherExtensionApply = await ApplyActionAsync(0, "apply_code_action");
        var folderlessApply = await ApplyActionAsync(1, "apply_code_action");
        var verified = await ApplyActionAsync(0, "apply_with_verify");
        var fixPreview = await CallPayloadAsync(harness, "code_fix_preview", new()
        {
            ["workspaceId"] = id,
            ["diagnosticId"] = "CS0168",
            ["filePath"] = fixPath,
            ["line"] = 7,
            ["column"] = 13,
        }, version);
        var fixApply = await CallPayloadAsync(harness, "code_fix_apply",
            new() { ["previewToken"] = fixPreview["previewToken"]!.GetValue<string>() }, version);
        var respelledPreview = await CallPayloadAsync(harness, "create_file_preview", new()
        {
            ["workspaceId"] = id,
            ["projectName"] = "SampleLib",
            ["filePath"] = respelled,
            ["content"] = "// respelled\n",
        }, version);
        var respelledApply = await CallPayloadAsync(harness, "create_file_apply",
            new() { ["previewToken"] = respelledPreview["previewToken"]!.GetValue<string>() }, version);

        foreach (var name in occupants)
            Assert.AreEqual(Occupant, await File.ReadAllTextAsync(Lib(name)), name);
        foreach (var path in new[] { otherExtension, folderless, fixTarget })
            Assert.IsFalse(File.Exists(path), path);
        foreach (var refused in new[] { otherExtensionApply, folderlessApply, fixApply })
        {
            Assert.AreEqual(false, refused["success"]?.GetValue<bool>(), refused.ToJsonString());
            Assert.IsEmpty(refused["appliedFiles"]!.AsArray());
            StringAssert.Contains(refused["error"]!.GetValue<string>(), "different path");
        }

        Assert.AreEqual("apply_failed", verified["status"]?.GetValue<string>(), verified.ToJsonString());
        StringAssert.Contains(verified["error"]!.GetValue<string>(), "different path");
        Assert.AreEqual(true, respelledApply["success"]?.GetValue<bool>(), respelledApply.ToJsonString());
        Assert.AreEqual("// respelled\n", (await File.ReadAllTextAsync(Lib("NsrRespelled.cs"))).ReplaceLineEndings("\n"));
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
            await using var harness = await CreateHarnessAsync("destination-collision-outside", workspace, Version);
            var id = await LoadAsync(harness, workspace);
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

    private static Task<InMemoryMcpClientServerHarness> CreateHarnessAsync(
        string name, IsolatedWorkspaceScope workspace, string version,
        CodeRefactoringProvider? refactoring = null, ICodeFixProviderRegistry? codeFixes = null) =>
        ProductionParityMcpHarness.CreateAsync(
            name, version,
            services =>
            {
                services.AddSingleton(new SecurityOptions { SanctionedRoots = [workspace.RootPath] });
                services.AddSingleton(new ExecutionGateOptions { OnStale = StalenessPolicy.Off });
                if (codeFixes is not null)
                    services.AddSingleton(codeFixes);
                if (refactoring is null)
                    return;
                services.AddSingleton<ICodeActionService>(provider => new CodeActionService(
                    provider.GetRequiredService<IWorkspaceManager>(),
                    provider.GetRequiredService<IPreviewStore>(),
                    provider.GetRequiredService<ILogger<CodeActionService>>(),
                    () => new FeatureProviderLoadResult<CodeFixProvider>([], []),
                    () => new FeatureProviderLoadResult<CodeRefactoringProvider>(
                        ImmutableArray.Create(refactoring), []),
                    provider.GetRequiredService<IUnexpectedExceptionReporter>()));
            });

    private static async Task<string> LoadAsync(
        InMemoryMcpClientServerHarness harness, IsolatedWorkspaceScope workspace)
    {
        var loaded = await harness.Client.CallToolAsync("workspace_load",
            new Dictionary<string, object?> { ["path"] = workspace.SolutionPath, ["autoRestore"] = false },
            cancellationToken: CancellationToken.None);
        return JsonNode.Parse(loaded.Content.OfType<TextContentBlock>().Single().Text)!["workspaceId"]!.GetValue<string>();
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

    private static CodeAction AddFile(Document document, string target) => CodeAction.Create(
        "Add file " + Path.GetFileName(target),
        _ => Task.FromResult(document.Project
            .AddDocument(Path.GetFileName(target), SourceText.From("// generated\n"), filePath: target)
            .Project.Solution),
        equivalenceKey: target);

    /// <summary>One action per target, in order, each adding a document at that path without folders.</summary>
    private sealed class AddFileProvider(params string[] targets) : CodeRefactoringProvider
    {
        public override Task ComputeRefactoringsAsync(CodeRefactoringContext context)
        {
            foreach (var target in targets)
                context.RegisterRefactoring(AddFile(context.Document, target));
            return Task.CompletedTask;
        }
    }

    private sealed class AddFileCodeFixRegistry(string target) : CodeFixProvider, ICodeFixProviderRegistry
    {
        public override ImmutableArray<string> FixableDiagnosticIds => ["CS0168"];

        public override Task RegisterCodeFixesAsync(CodeFixContext context)
        {
            context.RegisterCodeFix(AddFile(context.Document, target), context.Diagnostics);
            return Task.CompletedTask;
        }

        public IReadOnlyList<CodeFixProvider> GetProvidersFor(string diagnosticId, Solution? solution = null) => [this];

        public CodeFixProvider? FirstProviderFor(string diagnosticId, Solution? solution = null) => this;
    }
}
