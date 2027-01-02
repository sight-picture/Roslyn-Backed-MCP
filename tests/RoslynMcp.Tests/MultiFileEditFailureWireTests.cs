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

[TestClass]
public sealed class MultiFileEditFailureWireTests : IsolatedWorkspaceTestBase
{
    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    [TestMethod]
    [DataRow("2025-11-25", false)]
    [DataRow("2026-07-28", false)]
    [DataRow("2025-11-25", true)]
    [DataRow("2026-07-28", true)]
    public async Task ApplyMultiFileEdit_OrdinaryResultPreservesWireShapeAndBatchRecovery(string version, bool allGood)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var paths = new[] { workspace.GetPath("SampleLib", "WireA.cs"), workspace.GetPath("SampleLib", "WireB.cs") };
        var originals = new[] { "public class WireA {}\n", "public class WireB {}\n" };
        for (var i = 0; i < paths.Length; i++) await File.WriteAllTextAsync(paths[i], originals[i]);
        var requests = new ConcurrentQueue<string>();
        await using var harness = await ProductionParityMcpHarness.CreateAsync("multi-file-failure", version, services =>
        {
            services.AddSingleton(new SecurityOptions { SanctionedRoots = [workspace.RootPath] });
            services.AddMcpServer().WithMessageFilters(filters => filters.AddIncomingFilter(next => async (context, ct) =>
            {
                // Full frames as received by the server, rather than an arguments-only pseudo-request.
                var frame = JsonSerializer.Serialize(context.JsonRpcMessage, McpJsonUtilities.DefaultOptions);
                requests.Enqueue(frame);
                Console.WriteLine($"OBSERVED-REQUEST era={version} frame={frame}");
                await next(context, ct);
            }));
        });
        var loaded = await harness.Client.CallToolAsync("workspace_load", new Dictionary<string, object?>
        {
            ["path"] = workspace.SolutionPath,
            ["autoRestore"] = false,
        }, cancellationToken: CancellationToken.None);
        Assert.AreNotEqual(true, loaded.IsError);
        var id = JsonNode.Parse(loaded.Content.OfType<TextContentBlock>().Single().Text)!["workspaceId"]!.GetValue<string>();
        var insertions = new[] { "// valid\n", allGood ? "// valid\n" : "}\n" };
        var prior = harness.RawServerMessages.Count;
        await harness.Client.CallToolAsync("apply_multi_file_edit", new Dictionary<string, object?>
        {
            ["workspaceId"] = id,
            ["fileEdits"] = paths.Select((path, i) => new
            {
                filePath = path,
                edits = new[] { new { startLine = 1, startColumn = 1, endLine = 1, endColumn = 1, newText = insertions[i] } },
            }).ToArray(),
        }, cancellationToken: CancellationToken.None);
        var frame = harness.RawServerMessages.Skip(prior).Select(s => JsonNode.Parse(s)!.AsObject())
            .Single(n => n.ContainsKey("id") && (n.ContainsKey("result") || n.ContainsKey("error")));
        var raw = frame.ToJsonString();
        Console.WriteLine($"OBSERVED-RESPONSE era={version} allGood={allGood} frame={raw}");
        Assert.IsNull(frame["error"], raw);
        var result = frame["result"]!.AsObject();
        Assert.AreNotEqual(true, result["isError"]?.GetValue<bool>(), raw);
        var payload = JsonNode.Parse(result["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
        try
        {
            CollectionAssert.AreEquivalent(new[] { "success", "filesModified", "files", "verification", "_meta" }, payload.Select(p => p.Key).ToArray(), raw);
            Assert.IsNull(payload["verification"], raw);
            Assert.AreEqual("rw-lock", payload["_meta"]!["gateMode"]!.GetValue<string>(), raw);
            Assert.IsFalse(payload.ContainsKey("category") || payload.ContainsKey("message"), raw);
            var files = payload["files"]!.AsArray();
            Assert.HasCount(2, files);
            for (var i = 0; i < paths.Length; i++)
            {
                CollectionAssert.AreEquivalent(new[] { "filePath", "editsApplied", "diff" }, files[i]!.AsObject().Select(p => p.Key).ToArray(), raw);
                Assert.AreEqual(paths[i], files[i]!["filePath"]!.GetValue<string>());
                Assert.AreEqual(i == 0 || allGood ? 1 : 0, files[i]!["editsApplied"]!.GetValue<int>());
                if (i == 0 || allGood) Assert.IsNotNull(files[i]!["diff"]?.GetValue<string>());
                else Assert.IsNull(files[i]!["diff"]);
                Assert.AreEqual((i == 0 || allGood ? insertions[i] : "") + originals[i], await File.ReadAllTextAsync(paths[i]));
            }
            var observed = requests.Select(s => JsonNode.Parse(s)!.AsObject()).ToArray();
            if (version == "2026-07-28")
            {
                Assert.IsTrue(observed.Any(r => r["method"]?.GetValue<string>() == "server/discover"));
                Assert.IsFalse(observed.Any(r => r["method"]?.GetValue<string>() == "initialize"));
                foreach (var request in observed.Where(r => r["method"]?.GetValue<string>() == "tools/call"))
                {
                    var meta = request["params"]!["_meta"]!.AsObject();
                    Assert.AreEqual(version, meta["io.modelcontextprotocol/protocolVersion"]!.GetValue<string>());
                    Assert.IsNotNull(meta["io.modelcontextprotocol/clientInfo"]);
                    Assert.IsNotNull(meta["io.modelcontextprotocol/clientCapabilities"]);
                }
                Assert.AreEqual("complete", result["resultType"]!.GetValue<string>(), raw);
                Assert.IsNotNull(result["_meta"]!["io.modelcontextprotocol/serverInfo"], raw);
            }
            else
            {
                Assert.IsTrue(observed.Any(r => r["method"]?.GetValue<string>() == "initialize" && r["params"]!["protocolVersion"]!.GetValue<string>() == version));
                Assert.IsTrue(observed.Any(r => r["method"]?.GetValue<string>() == "notifications/initialized"));
                Assert.IsFalse(result.ContainsKey("resultType"), raw);
            }
        }
        finally
        {
            var reverted = await harness.Client.CallToolAsync("revert_last_apply", new Dictionary<string, object?> { ["workspaceId"] = id }, cancellationToken: CancellationToken.None);
            Assert.AreNotEqual(true, reverted.IsError);
            Assert.IsTrue(JsonNode.Parse(reverted.Content.OfType<TextContentBlock>().Single().Text)!["reverted"]!.GetValue<bool>());
            for (var i = 0; i < paths.Length; i++) Assert.AreEqual(originals[i], await File.ReadAllTextAsync(paths[i]));
            foreach (var response in harness.RawServerMessages) Console.WriteLine($"OBSERVED-SERVER era={version} frame={response}");
        }
        Assert.AreEqual(allGood, payload["success"]!.GetValue<bool>(), raw);
        Assert.AreEqual(allGood ? 2 : 1, payload["filesModified"]!.GetValue<int>(), raw);
    }

    [TestMethod]
    [DataRow("2025-11-25", "empty")]
    [DataRow("2026-07-28", "empty")]
    [DataRow("2025-11-25", "prior")]
    [DataRow("2026-07-28", "prior")]
    [DataRow("2025-11-25", "mixed")]
    [DataRow("2026-07-28", "mixed")]
    public async Task FailedBatchUndoRetainsOnlyRealEffectsOnTheWire(string version, string scenario)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var priorPath = workspace.GetPath("SampleLib", "Dog.cs");
        var editedPath = workspace.GetPath("SampleLib", "Cat.cs");
        var rejectedPath = workspace.GetPath("SampleLib", "IAnimal.cs");
        var priorBytes = await File.ReadAllBytesAsync(priorPath);
        var editedBytes = await File.ReadAllBytesAsync(editedPath);
        var rejectedBytes = await File.ReadAllBytesAsync(rejectedPath);
        await using var harness = await ProductionParityMcpHarness.CreateAsync("failed-apply-undo", version,
            services => services.AddSingleton(new SecurityOptions { SanctionedRoots = [workspace.RootPath] }));

        async Task<JsonObject> CallAsync(string name, Dictionary<string, object?> args)
        {
            var before = harness.RawServerMessages.Count;
            await harness.Client.CallToolAsync(name, args, cancellationToken: CancellationToken.None);
            var frame = harness.RawServerMessages.Skip(before).Select(s => JsonNode.Parse(s)!.AsObject())
                .Single(n => n.ContainsKey("id") && (n.ContainsKey("result") || n.ContainsKey("error")));
            var raw = frame.ToJsonString();
            Console.WriteLine($"OBSERVED-RESPONSE era={version} scenario={scenario} name={name} frame={raw}");
            Assert.IsNull(frame["error"], raw);
            var result = frame["result"]!.AsObject();
            Assert.AreNotEqual(true, result["isError"]?.GetValue<bool>(), raw);
            return JsonNode.Parse(result["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
        }

        var load = await CallAsync("workspace_load", new() { ["path"] = workspace.SolutionPath, ["autoRestore"] = false });
        var id = load["workspaceId"]!.GetValue<string>();
        var workspaceArgs = new Dictionary<string, object?> { ["workspaceId"] = id };
        var emptyUndo = await CallAsync("revert_last_apply", workspaceArgs);
        Assert.IsFalse(emptyUndo["reverted"]!.GetValue<bool>());
        if (scenario == "prior")
        {
            var a = await CallAsync("apply_text_edit", new(workspaceArgs)
            {
                ["filePath"] = priorPath,
                ["edits"] = new[] { Insert("// prior A\n") },
            });
            Assert.IsTrue(a["success"]!.GetValue<bool>());
            CollectionAssert.AreNotEqual(priorBytes, await File.ReadAllBytesAsync(priorPath));
        }

        var mixed = scenario == "mixed";
        var b = await CallAsync("apply_multi_file_edit", new(workspaceArgs)
        {
            ["fileEdits"] = new[]
            {
                new { filePath = editedPath, edits = new[] { Insert(mixed ? "// mixed B\n" : "}\n") } },
                new { filePath = rejectedPath, edits = new[] { Insert("}\n") } },
            },
        });
        Assert.IsFalse(b["success"]!.GetValue<bool>());
        Assert.AreEqual(mixed ? 1 : 0, b["filesModified"]!.GetValue<int>());
        CollectionAssert.AreEqual(rejectedBytes, await File.ReadAllBytesAsync(rejectedPath));
        if (mixed)
            CollectionAssert.AreNotEqual(editedBytes, await File.ReadAllBytesAsync(editedPath));
        else
            CollectionAssert.AreEqual(editedBytes, await File.ReadAllBytesAsync(editedPath));

        var changes = (await CallAsync("workspace_changes", workspaceArgs))["changes"]!.AsArray();
        Assert.HasCount(scenario == "empty" ? 0 : 1, changes);
        if (mixed)
        {
            CollectionAssert.AreEqual(new[] { editedPath },
                changes[0]!["affectedFiles"]!.AsArray().Select(path => path!.GetValue<string>()).ToArray());
            var result = await CallAsync("revert_apply_by_sequence", new(workspaceArgs)
            {
                ["sequenceNumber"] = changes[0]!["sequenceNumber"]!.GetValue<int>(),
            });
            Assert.IsTrue(result["reverted"]!.GetValue<bool>());
            CollectionAssert.AreEqual(editedBytes, await File.ReadAllBytesAsync(editedPath));
            CollectionAssert.AreEqual(rejectedBytes, await File.ReadAllBytesAsync(rejectedPath));
            return;
        }

        var last = await CallAsync("revert_last_apply", workspaceArgs);
        last.Remove("_meta");
        emptyUndo.Remove("_meta");
        if (scenario == "empty")
        {
            Assert.IsTrue(JsonNode.DeepEquals(emptyUndo, last), last.ToJsonString());
        }
        else
        {
            CollectionAssert.AreEquivalent(new[] { "reverted", "revertedOperation", "appliedAtUtc" },
                last.Select(field => field.Key).ToArray());
            Assert.IsTrue(last["reverted"]!.GetValue<bool>());
            Assert.AreEqual("Apply text edit to Dog.cs", last["revertedOperation"]!.GetValue<string>());
            CollectionAssert.AreEqual(priorBytes, await File.ReadAllBytesAsync(priorPath));
        }

        var phantom = await CallAsync("revert_apply_by_sequence", new(workspaceArgs)
        {
            ["sequenceNumber"] = scenario == "empty" ? 1 : changes[0]!["sequenceNumber"]!.GetValue<int>() + 1,
        });
        Assert.IsFalse(phantom["reverted"]!.GetValue<bool>());
        Assert.AreEqual("unknown-sequence", phantom["reason"]!.GetValue<string>());
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [DataRow("2025-11-25", true)]
    [DataRow("2026-07-28", true)]
    [DataRow("2025-11-25", false)]
    [DataRow("2026-07-28", false)]
    public async Task LockedTarget_ReportsTheOutcomeDiskHolds(string version, bool inPlaceWriteLands)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var priorPath = workspace.GetPath("SampleLib", "IAnimal.cs");
        var otherPath = workspace.GetPath("SampleLib", "Dog.cs");
        var lockedPath = workspace.GetPath("SampleLib", "Cat.cs");
        var pragmaPath = workspace.GetPath("SampleLib", "WireLocked.cs");
        await File.WriteAllTextAsync(pragmaPath,
            "#pragma warning disable CS0168\npublic class WireLocked\n{\n#pragma warning restore CS0168\n    public void M() { int x; }\n}\n");
        var priorBytes = await File.ReadAllBytesAsync(priorPath);
        var otherBytes = await File.ReadAllBytesAsync(otherPath);
        var lockedBytes = await File.ReadAllBytesAsync(lockedPath);
        var pragmaBytes = await File.ReadAllBytesAsync(pragmaPath);
        // Without Delete sharing the atomic rename always fails; Write sharing lets MSBuildWorkspace's in-place write land.
        var share = inPlaceWriteLands ? FileShare.ReadWrite : FileShare.Read;
        await using var harness = await ProductionParityMcpHarness.CreateAsync("locked-apply-outcome", version, services =>
        {
            services.AddSingleton(new SecurityOptions { SanctionedRoots = [workspace.RootPath] });
            services.AddMcpServer().WithMessageFilters(filters => filters.AddIncomingFilter(next => async (context, ct) =>
            {
                var frame = JsonSerializer.Serialize(context.JsonRpcMessage, McpJsonUtilities.DefaultOptions);
                Console.WriteLine($"OBSERVED-REQUEST era={version} inPlaceWriteLands={inPlaceWriteLands} frame={frame}");
                await next(context, ct);
            }));
        });

        async Task<JsonObject> CallAsync(string name, Dictionary<string, object?> args)
        {
            var before = harness.RawServerMessages.Count;
            await harness.Client.CallToolAsync(name, args, cancellationToken: CancellationToken.None);
            var frame = harness.RawServerMessages.Skip(before).Select(s => JsonNode.Parse(s)!.AsObject())
                .Single(n => n.ContainsKey("id") && (n.ContainsKey("result") || n.ContainsKey("error")));
            var raw = frame.ToJsonString();
            Console.WriteLine($"OBSERVED-RESPONSE era={version} inPlaceWriteLands={inPlaceWriteLands} name={name} frame={raw}");
            Assert.IsNull(frame["error"], raw);
            var result = frame["result"]!.AsObject();
            Assert.AreNotEqual(true, result["isError"]?.GetValue<bool>(), raw);
            return JsonNode.Parse(result["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
        }

        var load = await CallAsync("workspace_load", new() { ["path"] = workspace.SolutionPath, ["autoRestore"] = false });
        var workspaceArgs = new Dictionary<string, object?> { ["workspaceId"] = load["workspaceId"]!.GetValue<string>() };

        async Task<LockedCall> CallLockedAsync(string name, Dictionary<string, object?> args, string target, byte[] original)
        {
            JsonObject payload;
            await using (new FileStream(target, FileMode.Open, FileAccess.Read, share))
            {
                payload = await CallAsync(name, args);
            }

            var changed = !(await File.ReadAllBytesAsync(target)).AsSpan().SequenceEqual(original);
            var ledger = (await CallAsync("workspace_changes", workspaceArgs))["changes"]!.AsArray();
            var lastChange = ledger.Count > 0 ? ledger[^1]!.AsObject() : null;
            var undo = await CallAsync("revert_last_apply", workspaceArgs);
            return new(payload, changed, lastChange, ledger.Count, undo);
        }

        var prior = await CallAsync("apply_text_edit", new(workspaceArgs)
        {
            ["filePath"] = priorPath,
            ["edits"] = new[] { Insert("// prior\n") },
        });
        Assert.IsTrue(prior["success"]!.GetValue<bool>());

        var single = await CallLockedAsync("apply_text_edit", new(workspaceArgs)
        {
            ["filePath"] = lockedPath,
            ["edits"] = new[] { Insert("// single\n") },
        }, lockedPath, lockedBytes);
        var priorRestored = (await File.ReadAllBytesAsync(priorPath)).AsSpan().SequenceEqual(priorBytes);

        var batch = await CallLockedAsync("apply_multi_file_edit", new(workspaceArgs)
        {
            ["fileEdits"] = new[]
            {
                new { filePath = otherPath, edits = new[] { Insert("// batch\n") } },
                new { filePath = lockedPath, edits = new[] { Insert("// batch\n") } },
            },
        }, lockedPath, lockedBytes);

        var pragmaCalls = new List<LockedCall>();
        if (inPlaceWriteLands)
        {
            foreach (var (name, diagnosticId) in new[] { ("add_pragma_suppression", "CS0219"), ("pragma_scope_widen", "CS0168") })
            {
                pragmaCalls.Add(await CallLockedAsync(name, new(workspaceArgs)
                {
                    ["filePath"] = pragmaPath,
                    ["line"] = 5,
                    ["diagnosticId"] = diagnosticId,
                }, pragmaPath, pragmaBytes));
            }
        }

        CollectionAssert.AreEqual(otherBytes, await File.ReadAllBytesAsync(otherPath));
        CollectionAssert.AreEqual(lockedBytes, await File.ReadAllBytesAsync(lockedPath));
        CollectionAssert.AreEqual(pragmaBytes, await File.ReadAllBytesAsync(pragmaPath));

        Assert.AreEqual(inPlaceWriteLands, single.TargetChanged);
        Assert.AreEqual(inPlaceWriteLands, single.Payload["success"]!.GetValue<bool>(), single.Payload.ToJsonString());
        Assert.AreEqual(inPlaceWriteLands ? 1 : 0, single.Payload["editsApplied"]!.GetValue<int>());
        Assert.AreEqual(inPlaceWriteLands ? 2 : 1, single.LedgerCount);
        var singleDescription = inPlaceWriteLands ? "Apply text edit to Cat.cs" : "Apply text edit to IAnimal.cs";
        Assert.AreEqual(singleDescription, single.LastChange!["description"]!.GetValue<string>());
        Assert.AreEqual(singleDescription, single.Undo["revertedOperation"]!.GetValue<string>());
        Assert.AreEqual(!inPlaceWriteLands, priorRestored, "The undo must skip a call that left nothing behind.");

        CollectionAssert.AreEquivalent(
            new[] { "success", "filePath", "editsApplied", "changes", "syntaxErrors", "verification", "_meta" },
            single.Payload.Select(field => field.Key).ToArray());
        CollectionAssert.AreEquivalent(new[] { "success", "filesModified", "files", "verification", "_meta" },
            batch.Payload.Select(field => field.Key).ToArray());
        var files = batch.Payload["files"]!.AsArray();
        Assert.AreEqual(inPlaceWriteLands, batch.TargetChanged);
        Assert.AreEqual(inPlaceWriteLands, batch.Payload["success"]!.GetValue<bool>(), batch.Payload.ToJsonString());
        Assert.AreEqual(inPlaceWriteLands ? 2 : 1, batch.Payload["filesModified"]!.GetValue<int>());
        Assert.AreEqual(1, files[0]!["editsApplied"]!.GetValue<int>());
        Assert.AreEqual(inPlaceWriteLands ? 1 : 0, files[1]!["editsApplied"]!.GetValue<int>());
        Assert.AreEqual(inPlaceWriteLands ? "Apply text edits to 2 file(s)" : "Apply text edits to 1 file(s)",
            batch.LastChange!["description"]!.GetValue<string>());
        CollectionAssert.AreEquivalent(inPlaceWriteLands ? new[] { otherPath, lockedPath } : [otherPath],
            batch.LastChange["affectedFiles"]!.AsArray().Select(path => path!.GetValue<string>()).ToArray());
        Assert.AreEqual(inPlaceWriteLands ? "Apply edits to 2 file(s)" : "Apply edits to 1 file(s)",
            batch.Undo["revertedOperation"]!.GetValue<string>());

        foreach (var call in pragmaCalls)
        {
            Assert.IsTrue(call.TargetChanged);
            Assert.IsTrue(call.Payload["success"]!.GetValue<bool>(), call.Payload.ToJsonString());
            Assert.IsTrue(call.Undo["reverted"]!.GetValue<bool>());
        }
    }

    private sealed record LockedCall(JsonObject Payload, bool TargetChanged, JsonObject? LastChange, int LedgerCount, JsonObject Undo);

    private static object Insert(string text) =>
        new { startLine = 1, startColumn = 1, endLine = 1, endColumn = 1, newText = text };

}
