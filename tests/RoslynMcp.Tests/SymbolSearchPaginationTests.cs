using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcp.Core.Services;
using RoslynMcp.Host.Stdio.Tools;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// Regression coverage for <c>symbol-search-pagination</c>: <c>symbol_search</c> now supports
/// <c>offset</c> / <c>limit</c> pagination (max 50, lowered from 200 in
/// <c>symbol-search-broad-query-response-cap-overflow</c>) with <c>totalCount</c> and
/// <c>hasMore</c> in the response envelope. Also covers the <c>summary=true</c> projection
/// that drops expensive per-symbol fields (documentation, parameters, baseTypes, interfaces,
/// modifiers, returnType) to keep broad-query payloads under the MCP inline transport cap.
/// </summary>
// donotparallelize-audit-wave-29: [DoNotParallelize] removed. The class reads the assembly-shared
// SampleSolution only through the synchronized WorkspaceIdCache (LoadSharedSampleWorkspaceAsync)
// and only calls SymbolTools.SearchSymbols, which runs under WorkspaceExecutionGate.RunReadAsync —
// no *_apply, no reload, no disk writes, no UndoService/ChangeTracker/PreviewStore writes.
// ToolExecutionTestHarness scopes its metrics through AsyncLocal (AmbientGateMetrics), so there is
// no cross-class static or environment mutation. Validated by a bounded repeated (3x) concurrent
// run alongside its wave-29 sibling and parallel-enabled workspace-loading classes, green every time.
[TestClass]
public sealed class SymbolSearchPaginationTests : SharedWorkspaceTestBase
{
    private static string WorkspaceId { get; set; } = null!;

    [ClassInitialize]
    public static async Task ClassInit(TestContext _)
    {
        InitializeServices();
        WorkspaceId = await LoadSharedSampleWorkspaceAsync(CancellationToken.None);
    }

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    // ── pagination envelope fields ──────────────────────────────────────────

    [TestMethod]
    [DataRow(int.MaxValue, 1)]
    [DataRow(int.MaxValue - 25, 50)]
    public async Task SymbolSearch_OverflowingPageEnd_ReturnsPublicArgumentCorrection(int offset, int limit)
    {
        var exception = await Assert.ThrowsExactlyAsync<PublicArgumentException>(() =>
            SymbolTools.SearchSymbols(null, WorkspaceExecutionGate, SymbolSearchService,
                WorkspaceId, "Animal", offset: offset, limit: limit));
        Assert.AreEqual("offset", exception.ParamName);
        using var envelope = JsonDocument.Parse(ToolErrorHandler.ClassifyAndFormat(exception, "symbol_search"));
        Assert.AreEqual("InvalidArgument", envelope.RootElement.GetProperty("category").GetString());
        StringAssert.Contains(envelope.RootElement.GetProperty("message").GetString()!, "offset + limit");
    }

    [TestMethod]
    public async Task SymbolSearch_RepresentablePageEnd_ReturnsEmptyTerminalPage()
    {
        var json = await SymbolTools.SearchSymbols(null, WorkspaceExecutionGate, SymbolSearchService,
            WorkspaceId, "Animal", offset: int.MaxValue - 50, limit: 50);
        using var envelope = JsonDocument.Parse(json);
        Assert.AreEqual(0, envelope.RootElement.GetProperty("count").GetInt32());
        Assert.IsFalse(envelope.RootElement.GetProperty("hasMore").GetBoolean());
    }

    [TestMethod]
    public async Task SymbolSearch_ResponseContainsPaginationFields()
    {
        // Any non-empty query into SampleSolution should return the pagination envelope.
        var json = await ToolExecutionTestHarness.RunAsync(
            "symbol_search",
            () => SymbolTools.SearchSymbols(
                requestContext: null!, WorkspaceExecutionGate, SymbolSearchService, WorkspaceId,
                query: "Animal",
                projectName: null, kind: null, @namespace: null,
                limit: 5, offset: 0,
                ct: CancellationToken.None));

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.IsTrue(root.TryGetProperty("count", out var count), "count field must be present");
        Assert.IsTrue(root.TryGetProperty("totalCount", out var totalCount), "totalCount field must be present");
        Assert.IsTrue(root.TryGetProperty("hasMore", out _), "hasMore field must be present");
        Assert.IsTrue(root.TryGetProperty("offset", out var offsetProp), "offset field must be present");
        Assert.IsTrue(root.TryGetProperty("limit", out var limitProp), "limit field must be present");
        Assert.IsTrue(root.TryGetProperty("symbols", out var symbols), "symbols field must be present");
        Assert.AreEqual(JsonValueKind.Array, symbols.ValueKind);

        Assert.AreEqual(0, offsetProp.GetInt32(), "offset must echo the requested value");
        Assert.AreEqual(5, limitProp.GetInt32(), "limit must echo the requested value");
        Assert.IsTrue(totalCount.GetInt32() >= count.GetInt32(),
            "totalCount must be >= count (paged slice size)");
        Assert.IsTrue(count.GetInt32() <= 5, "count must not exceed the requested limit");
    }

    // ── offset slicing ──────────────────────────────────────────────────────

    [TestMethod]
    public async Task SymbolSearch_OffsetSlicesResults()
    {
        // Fetch first two pages and verify they are disjoint and together cover page 0.
        var page0Json = await ToolExecutionTestHarness.RunAsync(
            "symbol_search",
            () => SymbolTools.SearchSymbols(
                requestContext: null!, WorkspaceExecutionGate, SymbolSearchService, WorkspaceId,
                query: "Animal",
                projectName: null, kind: null, @namespace: null,
                limit: 3, offset: 0,
                ct: CancellationToken.None));

        var page1Json = await ToolExecutionTestHarness.RunAsync(
            "symbol_search",
            () => SymbolTools.SearchSymbols(
                requestContext: null!, WorkspaceExecutionGate, SymbolSearchService, WorkspaceId,
                query: "Animal",
                projectName: null, kind: null, @namespace: null,
                limit: 3, offset: 3,
                ct: CancellationToken.None));

        using var doc0 = JsonDocument.Parse(page0Json);
        using var doc1 = JsonDocument.Parse(page1Json);

        var symbols0 = doc0.RootElement.GetProperty("symbols").EnumerateArray()
            .Select(s => s.GetProperty("fullyQualifiedName").GetString())
            .ToHashSet(StringComparer.Ordinal);

        var symbols1 = doc1.RootElement.GetProperty("symbols").EnumerateArray()
            .Select(s => s.GetProperty("fullyQualifiedName").GetString())
            .ToHashSet(StringComparer.Ordinal);

        // Consecutive pages must be disjoint (no repeated FQNs across offset=0 and offset=3).
        var overlap = symbols0.Intersect(symbols1).ToList();
        Assert.AreEqual(0, overlap.Count,
            $"Pages must be disjoint. Overlapping FQNs: {string.Join(", ", overlap)}");

        // totalCount must be the same on both pages (same query, same underlying result set).
        var total0 = doc0.RootElement.GetProperty("totalCount").GetInt32();
        var total1 = doc1.RootElement.GetProperty("totalCount").GetInt32();
        Assert.AreEqual(total0, total1,
            "totalCount must be identical across pages of the same query");
    }

    // ── hasMore flag ────────────────────────────────────────────────────────

    [TestMethod]
    public async Task SymbolSearch_HasMore_FalseOnLastPage()
    {
        // First page: find out how many Animal symbols are present. The hard cap is 50
        // (lowered from 200 in symbol-search-broad-query-response-cap-overflow); SampleSolution
        // currently surfaces well under 50 'Animal' matches so a single page covers the full set.
        var probeJson = await ToolExecutionTestHarness.RunAsync(
            "symbol_search",
            () => SymbolTools.SearchSymbols(
                requestContext: null!, WorkspaceExecutionGate, SymbolSearchService, WorkspaceId,
                query: "Animal",
                projectName: null, kind: null, @namespace: null,
                limit: 50, offset: 0,
                ct: CancellationToken.None));

        using var probeDoc = JsonDocument.Parse(probeJson);
        var total = probeDoc.RootElement.GetProperty("totalCount").GetInt32();
        var hasMoreProbe = probeDoc.RootElement.GetProperty("hasMore").GetBoolean();
        Assert.IsFalse(hasMoreProbe,
            "When limit=50 covers all results, hasMore must be false");
        Assert.IsTrue(total >= 1, "SampleSolution must contain at least one 'Animal' symbol");
    }

    [TestMethod]
    public async Task SymbolSearch_HasMore_TrueWhenResultsExceedLimit()
    {
        // Use a very small limit to force hasMore=true when the solution has multiple Animal symbols.
        var json = await ToolExecutionTestHarness.RunAsync(
            "symbol_search",
            () => SymbolTools.SearchSymbols(
                requestContext: null!, WorkspaceExecutionGate, SymbolSearchService, WorkspaceId,
                query: "Animal",
                projectName: null, kind: null, @namespace: null,
                limit: 1, offset: 0,
                ct: CancellationToken.None));

        using var doc = JsonDocument.Parse(json);
        var total = doc.RootElement.GetProperty("totalCount").GetInt32();
        var hasMore = doc.RootElement.GetProperty("hasMore").GetBoolean();

        if (total > 1)
        {
            // SampleSolution has multiple Animal symbols — hasMore must be true.
            Assert.IsTrue(hasMore,
                $"With limit=1 and totalCount={total}, hasMore must be true");
        }
        else
        {
            // Edge case: only 1 match — hasMore must be false.
            Assert.IsFalse(hasMore,
                "When exactly 1 result and limit=1 there is nothing more, hasMore must be false");
        }
    }

    // ── limit = 50 max (lowered from 200 in symbol-search-broad-query-response-cap-overflow) ─

    [TestMethod]
    public async Task SymbolSearch_LimitExceeds50_ThrowsArgumentException()
    {
        await Assert.ThrowsExactlyAsync<PublicArgumentException>(async () =>
        {
            await SymbolTools.SearchSymbols(
                requestContext: null!, WorkspaceExecutionGate, SymbolSearchService, WorkspaceId,
                query: "Animal",
                projectName: null, kind: null, @namespace: null,
                limit: 51, offset: 0,
                ct: CancellationToken.None);
        });
    }

    // ── negative offset ─────────────────────────────────────────────────────

    [TestMethod]
    public async Task SymbolSearch_NegativeOffset_ThrowsArgumentException()
    {
        await Assert.ThrowsExactlyAsync<PublicArgumentException>(async () =>
        {
            await SymbolTools.SearchSymbols(
                requestContext: null!, WorkspaceExecutionGate, SymbolSearchService, WorkspaceId,
                query: "Animal",
                projectName: null, kind: null, @namespace: null,
                limit: 10, offset: -1,
                ct: CancellationToken.None);
        });
    }

    // ── empty-query envelope carries pagination fields ───────────────────────

    [TestMethod]
    public async Task SymbolSearch_EmptyQuery_EnvelopeHasPaginationFields()
    {
        var json = await ToolExecutionTestHarness.RunAsync(
            "symbol_search",
            () => SymbolTools.SearchSymbols(
                requestContext: null!, WorkspaceExecutionGate, SymbolSearchService, WorkspaceId,
                query: "",
                projectName: null, kind: null, @namespace: null,
                limit: 50, offset: 0,
                ct: CancellationToken.None));

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.AreEqual(0, root.GetProperty("count").GetInt32());
        Assert.AreEqual(0, root.GetProperty("totalCount").GetInt32());
        Assert.IsFalse(root.GetProperty("hasMore").GetBoolean());
        Assert.AreEqual(0, root.GetProperty("offset").GetInt32());
        Assert.AreEqual(50, root.GetProperty("limit").GetInt32());
    }

    // ── summary=true projection (symbol-search-broad-query-response-cap-overflow) ───────────

    [TestMethod]
    public async Task SymbolSearch_Summary_DropsExpensiveFields()
    {
        // summary=true must strip Documentation, Parameters, BaseTypes, Interfaces, Modifiers,
        // and ReturnType while retaining the locator-essential fields (Name, FullyQualifiedName,
        // SymbolHandle, Kind, FilePath, StartLine, StartColumn).
        var json = await ToolExecutionTestHarness.RunAsync(
            "symbol_search",
            () => SymbolTools.SearchSymbols(
                requestContext: null!, WorkspaceExecutionGate, SymbolSearchService, WorkspaceId,
                query: "Animal",
                projectName: null, kind: null, @namespace: null,
                limit: 10, offset: 0,
                summary: true,
                ct: CancellationToken.None));

        using var doc = JsonDocument.Parse(json);
        var symbols = doc.RootElement.GetProperty("symbols");
        Assert.AreEqual(JsonValueKind.Array, symbols.ValueKind);
        Assert.IsTrue(symbols.GetArrayLength() > 0,
            "SampleSolution must surface at least one 'Animal' symbol for the projection to be observable");

        var first = symbols[0];

        // Locator-essential fields must remain.
        Assert.IsTrue(first.TryGetProperty("name", out _), "name must remain in summary mode");
        Assert.IsTrue(first.TryGetProperty("fullyQualifiedName", out _), "fullyQualifiedName must remain in summary mode");
        Assert.IsTrue(first.TryGetProperty("symbolHandle", out _), "symbolHandle must remain in summary mode");
        Assert.IsTrue(first.TryGetProperty("kind", out _), "kind must remain in summary mode");
        Assert.IsTrue(first.TryGetProperty("filePath", out _), "filePath must remain in summary mode");
        Assert.IsTrue(first.TryGetProperty("startLine", out _), "startLine must remain in summary mode");
        Assert.IsTrue(first.TryGetProperty("startColumn", out _), "startColumn must remain in summary mode");

        // Expensive fields must be dropped.
        Assert.IsFalse(first.TryGetProperty("documentation", out _), "documentation must be dropped in summary mode");
        Assert.IsFalse(first.TryGetProperty("parameters", out _), "parameters must be dropped in summary mode");
        Assert.IsFalse(first.TryGetProperty("baseTypes", out _), "baseTypes must be dropped in summary mode");
        Assert.IsFalse(first.TryGetProperty("interfaces", out _), "interfaces must be dropped in summary mode");
        Assert.IsFalse(first.TryGetProperty("modifiers", out _), "modifiers must be dropped in summary mode");
        Assert.IsFalse(first.TryGetProperty("returnType", out _), "returnType must be dropped in summary mode");
    }

    [TestMethod]
    public async Task SymbolSearch_Summary_EchoedInEnvelope()
    {
        // The summary flag must surface in the envelope so callers can confirm whether
        // their request resulted in a stripped projection.
        var jsonTrue = await ToolExecutionTestHarness.RunAsync(
            "symbol_search",
            () => SymbolTools.SearchSymbols(
                requestContext: null!, WorkspaceExecutionGate, SymbolSearchService, WorkspaceId,
                query: "Animal",
                projectName: null, kind: null, @namespace: null,
                limit: 5, offset: 0,
                summary: true,
                ct: CancellationToken.None));

        using (var doc = JsonDocument.Parse(jsonTrue))
        {
            Assert.IsTrue(doc.RootElement.TryGetProperty("summary", out var s),
                "envelope must echo the summary flag");
            Assert.IsTrue(s.GetBoolean(), "summary=true must echo as true");
        }

        var jsonFalse = await ToolExecutionTestHarness.RunAsync(
            "symbol_search",
            () => SymbolTools.SearchSymbols(
                requestContext: null!, WorkspaceExecutionGate, SymbolSearchService, WorkspaceId,
                query: "Animal",
                projectName: null, kind: null, @namespace: null,
                limit: 5, offset: 0,
                summary: false,
                ct: CancellationToken.None));

        using (var doc = JsonDocument.Parse(jsonFalse))
        {
            Assert.IsTrue(doc.RootElement.TryGetProperty("summary", out var s),
                "envelope must echo the summary flag even when false");
            Assert.IsFalse(s.GetBoolean(), "summary=false must echo as false");
        }
    }

    [TestMethod]
    public async Task SymbolSearch_Summary_BroadQuery_PayloadBounded()
    {
        // Broad-query regression guard: at limit=50 with summary=true the projected payload
        // must stay well under the MCP inline transport cap (~64 KB). Asserting < 50 KB gives
        // headroom and remains robust as SampleSolution grows.
        var json = await ToolExecutionTestHarness.RunAsync(
            "symbol_search",
            () => SymbolTools.SearchSymbols(
                requestContext: null!, WorkspaceExecutionGate, SymbolSearchService, WorkspaceId,
                query: "Service",
                projectName: null, kind: null, @namespace: null,
                limit: 50, offset: 0,
                summary: true,
                ct: CancellationToken.None));

        Assert.IsTrue(json.Length < 50_000,
            $"summary=true broad-query payload must stay under 50 KB; got {json.Length} bytes");

        // Still a well-formed envelope.
        using var doc = JsonDocument.Parse(json);
        Assert.IsTrue(doc.RootElement.TryGetProperty("symbols", out var symbols));
        Assert.AreEqual(JsonValueKind.Array, symbols.ValueKind);
    }

    [TestMethod]
    [DataRow(-3, "greater than 0")]
    [DataRow(0, "greater than 0")]
    [DataRow(51, "must not exceed 50")]
    public async Task SymbolSearch_InvalidLimit_PublishesRange(int limit, string bound)
    {
        var exception = await Assert.ThrowsExactlyAsync<PublicArgumentException>(() =>
            SymbolTools.SearchSymbols(null, WorkspaceExecutionGate, SymbolSearchService, WorkspaceId, "Animal", limit: limit));
        ParameterValidationTests.AssertPublicEnvelope(exception, "limit", bound);
    }

    [TestMethod]
    public async Task DocumentSymbols_MissingLocator_PublishesAlternatives()
    {
        var exception = await Assert.ThrowsExactlyAsync<PublicArgumentException>(() =>
            SymbolTools.GetDocumentSymbols(null!, WorkspaceExecutionGate, SymbolSearchService, WorkspaceId,
                null, null, null));
        ParameterValidationTests.AssertPublicEnvelope(exception, "filePath", "filePath, a symbolHandle, or a metadataName");
    }
    [TestMethod]
    [DataRow("Foo.class", false)]
    [DataRow("Foo.@class", false)]
    [DataRow("global::Foo.@class", false)]
    [DataRow("Foo.class", true)]
    [DataRow("Foo.@class", true)]
    [DataRow("global::Foo.@class", true)]
    public async Task SymbolSearch_NamespaceFilterUsesIdentifierIdentity(string filter, bool qualifiedQuery)
    {
        var solutionPath = CreateSampleSolutionCopy();
        await using var workspace = new IsolatedWorkspaceTestBase.IsolatedWorkspaceScope(
            Path.GetDirectoryName(solutionPath)!, solutionPath, WorkspaceManager);
        await File.WriteAllTextAsync(workspace.GetPath("SampleLib", "KeywordNamespaces.cs"),
            "namespace Foo.@class { public class KeywordTarget { } } namespace Ordinary { public class OrdinaryTarget { } }");
        var id = await workspace.LoadAsync(CancellationToken.None);
        var query = qualifiedQuery ? "Foo.class.KeywordTarget" : "KeywordTarget";
        var results = await SymbolSearchService.SearchSymbolsAsync(id, query, null, "Class", filter, 50, CancellationToken.None);
        Assert.AreEqual(1, results.Count);
        Assert.AreEqual("KeywordTarget", results.Single().Name);
        var ordinary = await SymbolSearchService.SearchSymbolsAsync(id, "OrdinaryTarget", null, "Class", "Ordinary", 50, CancellationToken.None);
        Assert.AreEqual(1, ordinary.Count);
        var absent = await SymbolSearchService.SearchSymbolsAsync(id, query, null, "Class", "Other", 50, CancellationToken.None);
        Assert.AreEqual(0, absent.Count);
        var wrongCase = await SymbolSearchService.SearchSymbolsAsync(id, query, null, "Class", "foo.class", 50, CancellationToken.None);
        Assert.AreEqual(0, wrongCase.Count);
        var unfiltered = await SymbolSearchService.SearchSymbolsAsync(id, query, null, "Class", null, 50, CancellationToken.None);
        Assert.AreEqual(1, unfiltered.Count);
    }

    // ── linked-file project filter (symbol-search-linked-project-filter) ─────────────────────
    // One shared file is compiled into projects A (#if A) and B (#if B). The project filter must
    // select declarations by declaring project, not by file path, so a sibling-only declaration
    // on the shared path never appears under the other project's filter.

    private const string LinkedSharedSource = """
        namespace Linked
        {
        #if A
            public class AOnly { }
        #endif
        #if B
            public class BOnly { }
        #endif
            public class Shared
            {
        #if A
                public void AMemberOnly() { }
        #endif
        #if B
                public void BMemberOnly() { }
        #endif
            }
        }
        """;

    [TestMethod]
    [DataRow("A", "BOnly")]
    [DataRow("B", "AOnly")]
    public async Task SymbolSearch_LinkedFile_SimpleNameExcludesSiblingOnlyType(string filter, string sibling)
    {
        using var workspace = new AdhocWorkspace();
        var manager = BuildLinkedManager(BuildLinkedSolution(workspace));
        using var cache = new CompilationCache(manager);
        var service = BuildLinkedService(manager, cache);

        var results = await service.SearchSymbolsAsync("linked", sibling, filter, null, null, 50, CancellationToken.None);
        Assert.IsFalse(results.Any(s => s.Name == sibling),
            $"Sibling-only type '{sibling}' must not appear under filter '{filter}' (primary pass).");
    }

    [TestMethod]
    [DataRow("A", "BOnly")]
    [DataRow("B", "AOnly")]
    public async Task SymbolSearch_LinkedFile_QualifiedNameExcludesSiblingOnlyType(string filter, string sibling)
    {
        using var workspace = new AdhocWorkspace();
        var manager = BuildLinkedManager(BuildLinkedSolution(workspace));
        using var cache = new CompilationCache(manager);
        var service = BuildLinkedService(manager, cache);

        var results = await service.SearchSymbolsAsync("linked", $"Linked.{sibling}", filter, null, null, 50, CancellationToken.None);
        Assert.IsFalse(results.Any(s => s.Name == sibling),
            $"Sibling-only type '{sibling}' must not appear under filter '{filter}' (fallback pass).");
    }

    [TestMethod]
    [DataRow("A", "BMemberOnly", "AMemberOnly")]
    [DataRow("B", "AMemberOnly", "BMemberOnly")]
    public async Task SymbolSearch_LinkedFile_QualifiedMemberExcludesSiblingOnlyMember(
        string filter, string siblingMember, string ownedMember)
    {
        using var workspace = new AdhocWorkspace();
        var manager = BuildLinkedManager(BuildLinkedSolution(workspace));
        using var cache = new CompilationCache(manager);
        var service = BuildLinkedService(manager, cache);
        const string wsId = "linked";

        var siblingHits = await service.SearchSymbolsAsync(wsId, $"Linked.Shared.{siblingMember}", filter, null, null, 50, CancellationToken.None);
        Assert.IsFalse(siblingHits.Any(s => s.Name == siblingMember),
            $"Sibling-only member '{siblingMember}' must not appear under filter '{filter}'.");

        var ownedHits = await service.SearchSymbolsAsync(wsId, $"Linked.Shared.{ownedMember}", filter, null, null, 50, CancellationToken.None);
        Assert.IsTrue(ownedHits.Any(s => s.Name == ownedMember && s.Project == filter),
            $"Owned member '{ownedMember}' must be returned with Project '{filter}'.");
    }

    [TestMethod]
    [DataRow("A")]
    [DataRow("B")]
    public async Task SymbolSearch_LinkedFile_BothCopiesSurfaceOnceAsRequestedProject(string filter)
    {
        using var workspace = new AdhocWorkspace();
        var manager = BuildLinkedManager(BuildLinkedSolution(workspace));
        using var cache = new CompilationCache(manager);
        var service = BuildLinkedService(manager, cache);

        var results = (await service.SearchSymbolsAsync("linked", "Shared", filter, null, null, 50, CancellationToken.None))
            .Where(s => s.Name == "Shared").ToList();
        Assert.AreEqual(1, results.Count, "A declaration present in both copies must surface exactly once.");
        Assert.AreEqual(filter, results[0].Project, "The surfaced copy must be the requested project's, not the sibling's.");
    }

    [TestMethod]
    [DataRow("A", "AOnly", "AMemberOnly")]
    [DataRow("B", "BOnly", "BMemberOnly")]
    public async Task SymbolSearch_LinkedFile_MaxResultsOneReturnsOwnedDeclaration(string filter, string owned, string ownedMember)
    {
        using var workspace = new AdhocWorkspace();
        var manager = BuildLinkedManager(BuildLinkedSolution(workspace));
        using var cache = new CompilationCache(manager);
        var service = BuildLinkedService(manager, cache);

        var results = await service.SearchSymbolsAsync("linked", "Only", filter, null, null, 1, CancellationToken.None);
        Assert.AreEqual(1, results.Count, "maxResults=1 must return one result under the filter.");
        Assert.AreEqual(filter, results[0].Project, "The single result must be owned by the filtered project.");
        Assert.IsTrue(results[0].Name == owned || results[0].Name == ownedMember,
            $"The single result must be an owned declaration under '{filter}'; got '{results[0].Name}'.");
    }

    [TestMethod]
    public async Task SymbolSearch_LinkedFile_UnfilteredAndUnknownFilterGuards()
    {
        using var workspace = new AdhocWorkspace();
        var manager = BuildLinkedManager(BuildLinkedSolution(workspace));
        using var cache = new CompilationCache(manager);
        var service = BuildLinkedService(manager, cache);
        const string wsId = "linked";
        var ct = CancellationToken.None;

        var unfilteredA = await service.SearchSymbolsAsync(wsId, "AOnly", null, null, null, 50, ct);
        Assert.IsTrue(unfilteredA.Any(s => s.Name == "AOnly"), "Unfiltered search must keep A-only declarations.");
        var unfilteredB = await service.SearchSymbolsAsync(wsId, "BOnly", null, null, null, 50, ct);
        Assert.IsTrue(unfilteredB.Any(s => s.Name == "BOnly"), "Unfiltered search must keep B-only declarations.");

        var lowerCase = await service.SearchSymbolsAsync(wsId, "AOnly", "a", null, null, 50, ct);
        Assert.IsTrue(lowerCase.Any(s => s.Name == "AOnly" && s.Project == "A"),
            "Project filter must match case-insensitively.");

        var unknown = await service.SearchSymbolsAsync(wsId, "AOnly", "Nope", null, null, 50, ct);
        Assert.AreEqual(0, unknown.Count, "An unknown project filter must return an empty result.");
    }

    [TestMethod]
    [DataRow("Twin")]
    [DataRow("Dup.Twin")]
    public async Task SymbolSearch_SameDisplayInTwoAssemblies_ReturnsBoth(string query)
    {
        using var workspace = new AdhocWorkspace();
        var manager = BuildLinkedManager(BuildTwinSolution(workspace));
        using var cache = new CompilationCache(manager);
        var service = BuildLinkedService(manager, cache);

        var results = await service.SearchSymbolsAsync("linked", query, null, null, null, 50, CancellationToken.None);

        CollectionAssert.AreEquivalent(new[] { "A", "B" },
            results.Where(s => s.Name == "Twin").Select(s => s.Project).ToArray());
    }

    [TestMethod]
    [DataRow("Twin", "Twin")]
    [DataRow("Dup", "Dup")]
    public async Task SymbolSearch_SameSymbolOrSharedNamespace_SurfacesOnce(string query, string name)
    {
        using var workspace = new AdhocWorkspace();
        var solution = BuildTwinSolution(workspace);
        var manager = BuildLinkedManager(solution);
        using var cache = new CompilationCache(manager);
        var service = BuildLinkedService(manager, cache);

        // A type is seen by both passes of one project; a namespace is declared by both projects.
        var results = await service.SearchSymbolsAsync(
            "linked", query, name == "Twin" ? "A" : null, null, null, 50, CancellationToken.None);

        Assert.AreEqual(1, results.Count(s => s.Name == name));
    }

    [TestMethod]
    public async Task SymbolSearch_LinkedFile_UnfilteredReturnsOneEntryPerDeclaringAssembly()
    {
        using var workspace = new AdhocWorkspace();
        var manager = BuildLinkedManager(BuildLinkedSolution(workspace));
        using var cache = new CompilationCache(manager);
        var service = BuildLinkedService(manager, cache);

        var results = await service.SearchSymbolsAsync("linked", "Shared", null, null, null, 50, CancellationToken.None);

        CollectionAssert.AreEquivalent(new[] { "A", "B" },
            results.Where(s => s.Name == "Shared").Select(s => s.Project).ToArray());
    }

    [TestMethod]
    public async Task SymbolSearch_SameMetadataDisplayInDifferentReferenceAssemblies_SurfacesOnce()
    {
        // Mixed target frameworks: each project sees the "same" library type through a reference
        // assembly with a different name (netstandard vs System.Runtime).
        using var workspace = new AdhocWorkspace();
        var solution = BuildTwinSolution(workspace);
        foreach (var (projectName, assemblyName) in new[] { ("A", "Facade.One"), ("B", "Facade.Two") })
        {
            var projectId = solution.Projects.Single(p => p.Name == projectName).Id;
            solution = solution.AddMetadataReference(projectId, EmitReference(assemblyName));
        }
        var manager = BuildLinkedManager(solution);
        using var cache = new CompilationCache(manager);
        var service = BuildLinkedService(manager, cache);

        var results = await service.SearchSymbolsAsync("linked", "Facade.Widget", null, null, null, 50, CancellationToken.None);

        Assert.AreEqual(1, results.Count(s => s.Name == "Widget"));
    }

    private static MetadataReference EmitReference(string assemblyName)
    {
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText("namespace Facade { public class Widget { } }")],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        Assert.IsTrue(compilation.Emit(stream).Success);
        return MetadataReference.CreateFromImage(stream.ToArray());
    }

    private static Solution BuildTwinSolution(AdhocWorkspace workspace)
    {
        var references = new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) };
        var solution = workspace.CurrentSolution;
        foreach (var name in new[] { "A", "B" })
        {
            var id = ProjectId.CreateNewId(name);
            solution = solution
                .AddProject(ProjectInfo.Create(
                    id, VersionStamp.Create(), name, name, LanguageNames.CSharp,
                    metadataReferences: references,
                    compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)))
                .AddDocument(DocumentId.CreateNewId(id), "Twin.cs",
                    SourceText.From("namespace Dup { public class Twin { } }"),
                    filePath: Path.Combine(Path.GetTempPath(), "symbol-search-twin", name, "Twin.cs"));
        }

        return solution;
    }

    private static Solution BuildLinkedSolution(AdhocWorkspace workspace)
    {
        var sharedPath = Path.Combine(Path.GetTempPath(), "symbol-search-linked", "Shared.cs");
        var references = new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) };
        var compilationOptions = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);
        var bId = ProjectId.CreateNewId("B");
        var aId = ProjectId.CreateNewId("A");

        var solution = workspace.CurrentSolution
            .AddProject(ProjectInfo.Create(
                aId, VersionStamp.Create(), "A", "A", LanguageNames.CSharp,
                metadataReferences: references,
                projectReferences: [new ProjectReference(bId)],
                compilationOptions: compilationOptions,
                parseOptions: new CSharpParseOptions(preprocessorSymbols: ["A"])))
            .AddProject(ProjectInfo.Create(
                bId, VersionStamp.Create(), "B", "B", LanguageNames.CSharp,
                metadataReferences: references,
                compilationOptions: compilationOptions,
                parseOptions: new CSharpParseOptions(preprocessorSymbols: ["B"])));

        var text = SourceText.From(LinkedSharedSource);
        solution = solution.AddDocument(DocumentId.CreateNewId(aId), "Shared.cs", text, filePath: sharedPath);
        return solution.AddDocument(DocumentId.CreateNewId(bId), "Shared.cs", text, filePath: sharedPath);
    }

    [TestMethod]
    public async Task SymbolSearch_SourceGeneratedDeclaration_FilteredProjectReturnsItWithProject()
    {
        // The project has no documents, so a document-path allow-list is empty. The generated
        // declaration must still be found under its declaring project and report that project.
        using var workspace = new AdhocWorkspace();
        var references = new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) };
        var generated = ProjectInfo.Create(
            ProjectId.CreateNewId("G"), VersionStamp.Create(), "G", "G", LanguageNames.CSharp,
            metadataReferences: references,
            compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
            analyzerReferences: [new EmitTypeGeneratorReference()]);
        var manager = BuildLinkedManager(workspace.CurrentSolution.AddProject(generated));
        using var cache = new CompilationCache(manager);
        var service = BuildLinkedService(manager, cache);

        var results = await service.SearchSymbolsAsync("linked", "GenOnly", "G", null, null, 50, CancellationToken.None);
        Assert.AreEqual(1, results.Count, "A source-generated declaration of the filtered project must be returned.");
        Assert.AreEqual("G", results[0].Project, "The generated declaration must report its declaring project.");
    }

    private sealed class EmitTypeGeneratorReference : AnalyzerReference
    {
        public override string FullPath => string.Empty;
        public override object Id => typeof(EmitTypeGeneratorReference);
        public override ImmutableArray<DiagnosticAnalyzer> GetAnalyzers(string language) => [];
        public override ImmutableArray<DiagnosticAnalyzer> GetAnalyzersForAllLanguages() => [];
        public override ImmutableArray<ISourceGenerator> GetGenerators(string language) =>
            language == LanguageNames.CSharp ? [new EmitTypeGenerator().AsSourceGenerator()] : [];
    }

    private sealed class EmitTypeGenerator : IIncrementalGenerator
    {
        public void Initialize(IncrementalGeneratorInitializationContext context) =>
            context.RegisterPostInitializationOutput(ctx =>
                ctx.AddSource("GenOnly.g.cs", "namespace Linked { public class GenOnly { } }"));
    }

    private static FailClosedWorkspaceManagerStub BuildLinkedManager(Solution solution) =>
        new()
        {
            GetCurrentSolutionHandler = _ => solution,
            GetCurrentVersionHandler = _ => 1,
            ContainsWorkspaceHandler = _ => true,
        };

    private static RoslynMcp.Roslyn.Services.SymbolSearchService BuildLinkedService(
        FailClosedWorkspaceManagerStub manager, CompilationCache cache) =>
        new(manager, cache, NullLogger<RoslynMcp.Roslyn.Services.SymbolSearchService>.Instance);
}
