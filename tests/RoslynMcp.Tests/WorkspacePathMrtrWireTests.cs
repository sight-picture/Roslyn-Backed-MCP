using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RoslynMcp.Core.Models;
using RoslynMcp.Host.Stdio.Elicitation;
using RoslynMcp.Host.Stdio.Middleware;
using RoslynMcp.Host.Stdio.ProtocolCompatibility;
using RoslynMcp.Host.Stdio.Tools;
using RoslynMcp.Roslyn.Contracts;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// Raw-wire contract for the <c>mcp-mrtr-dispatch-contract</c> initiative: server-driven input
/// through <see cref="RequestScopedInputAdapter"/> must be portable across both supported SDK session
/// eras. Mirrors the dual-protocol harness pattern of
/// <see cref="ProtocolVersionResultShapeWireTests"/> (negotiated <c>2025-11-25</c> vs
/// <c>2026-07-28</c>, asserting against <c>harness.RawServerMessages</c>). Pins:
/// <list type="bullet">
///   <item><b>MRTR round trip</b> — under <c>2026-07-28</c>, a tool call missing an allowlisted
///   parameter yields an <c>input_required</c> result on the wire (NOT an <c>isError</c>
///   envelope, which was defect (1): the filter's <c>catch (Exception)</c> used to swallow
///   <see cref="InputRequiredException"/>); the SDK client resolves the embedded elicitation and
///   the retry carrying <c>params.inputResponses</c> completes with a success envelope.</item>
///   <item><b>Stateful compatibility</b> — under <c>2025-11-25</c>, the direct nested
///   <c>elicitation/create</c> leg still round-trips and the final result keeps the legacy shape
///   (no <c>resultType</c> discriminator).</item>
///   <item><b>Sanitized non-accept outcomes</b> — declined and malformed input responses each
///   fall through to the existing schema-hint <c>InvalidArgument</c> envelope with no raw
///   exception text or payload echo.</item>
///   <item><b>Cancellation</b> — cancelling while the adapter's legacy elicitation leg is in
///   flight surfaces as protocol cancellation, never as a tool-error envelope.</item>
/// </list>
/// </summary>
// donotparallelize-audit-wave-38: [DoNotParallelize] removed. Every test builds its own in-memory MCP client/server
// harness over a private ServiceCollection (per-test SecurityOptions and FailClosedWorkspaceManagerStub, no TestBase
// services). The only mutable statics are on the private nested SyntheticWorkspaceLoadTools, which no other class
// can reach, and MSTest's class-level scope keeps this class's own methods sequential. Discovery fixtures live in
// per-test GUID directories, so the static SolutionDiscoveryHelper root-scan cache never shares a key with another
// class. Verified with repeated (3x) runs of this class alongside its donotparallelize-audit-wave-38 siblings.
[TestClass]
public sealed class WorkspacePathMrtrWireTests
{
    // The fake tool deliberately reuses the workspace_load name so the recovery pipeline's
    // strict allowlist (workspace_load.path) permits elicitation for the missing parameter.
    private const string _toolName = "workspace_load";
    private const string _workspaceStatusToolName = "workspace_status";
    private const string _elicitedPath = "C:/synthetic/solution.slnx";
    private const string _syntheticWorkspaceId = "11111111111111111111111111111111";

    // ── (1) MRTR round trip under 2026-07-28 ─────────────────────────────────

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task MrtrSession_MissingPath_EmitsInputRequiredResult_ThenRetryCompletes()
    {
        var elicitationsHandled = 0;
        await using var harness = await CreateHarnessAsync(
            protocolVersion: null,
            elicitationHandler: (_, _) =>
            {
                Interlocked.Increment(ref elicitationsHandled);
                return new ValueTask<ElicitResult>(AcceptedPathResult());
            });
        Assert.AreEqual("2026-07-28", harness.Client.NegotiatedProtocolVersion);

        var prior = harness.RawServerMessages.Count;
        var clientResult = await harness.Client.CallToolAsync(
            _toolName,
            new Dictionary<string, object?> { ["verbose"] = true },
            cancellationToken: CancellationToken.None);

        Assert.AreEqual(1, elicitationsHandled,
            "The client must resolve exactly one embedded elicitation input request.");
        Assert.IsFalse(clientResult.IsError is true,
            "The retry carrying inputResponses must complete with a success envelope.");

        var results = FindNewResults(harness.RawServerMessages, prior);
        Assert.HasCount(2, results);

        // Initial call: an input-required protocol result, not a failed tool call.
        var inputRequired = results[0];
        Assert.AreEqual("input_required", inputRequired.GetProperty("resultType").GetString(),
            "The initial tools/call must terminate in an InputRequiredResult on the wire — an " +
            "isError CallToolResult here means the filter swallowed InputRequiredException.");
        Assert.IsFalse(inputRequired.TryGetProperty("isError", out _));
        var inputRequest = inputRequired
            .GetProperty("inputRequests")
            .GetProperty(RequestScopedInputAdapter.WorkspacePathInputRequestKey);
        Assert.AreEqual("elicitation/create", inputRequest.GetProperty("method").GetString());
        Assert.IsFalse(inputRequired.TryGetProperty("requestState", out _),
            "Missing-path recovery has no resolved workspace identity to preserve on its first " +
            "round trip; later MRTR stages publish request state after a workspace is selected.");

        // Retry: success envelope carrying the elicited value.
        var final = results[1];
        Assert.IsFalse(final.TryGetProperty("isError", out var finalIsError) && finalIsError.GetBoolean());
        StringAssert.Contains(final.GetProperty("content")[0].GetProperty("text").GetString(), _elicitedPath);

        // The MRTR leg must not also send the legacy nested server-to-client request.
        Assert.IsFalse(
            AnyServerRequest(harness.RawServerMessages, prior, RequestMethods.ElicitationCreate),
            "Under MRTR the elicitation rides inside the InputRequiredResult; the server must " +
            "not additionally send a nested elicitation/create request.");
    }

    // ── (2) stateful compatibility under 2025-11-25 ──────────────────────────

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task LegacySession_MissingPath_UsesDirectElicitation_AndLegacyResultShape()
    {
        await using var harness = await CreateHarnessAsync(
            protocolVersion: "2025-11-25",
            elicitationHandler: (_, _) => new ValueTask<ElicitResult>(AcceptedPathResult()));
        Assert.AreEqual("2025-11-25", harness.Client.NegotiatedProtocolVersion);

        var prior = harness.RawServerMessages.Count;
        var clientResult = await harness.Client.CallToolAsync(
            _toolName,
            new Dictionary<string, object?> { ["verbose"] = true },
            cancellationToken: CancellationToken.None);

        Assert.IsFalse(clientResult.IsError is true);
        Assert.IsTrue(
            AnyServerRequest(harness.RawServerMessages, prior, RequestMethods.ElicitationCreate),
            "A 2025-11-25 session must keep the direct nested elicitation/create recovery leg.");

        var results = FindNewResults(harness.RawServerMessages, prior);
        Assert.HasCount(1, results,
            "The stateful leg answers the original request in a single wire result — " +
            "input_required never appears on a legacy session.");
        var final = results[0];
        Assert.IsFalse(final.TryGetProperty("resultType", out _),
            "ApplyProtocolResultShape strips the July 2026 discriminator for legacy sessions.");
        Assert.IsFalse(final.TryGetProperty("isError", out var isError) && isError.GetBoolean());
        StringAssert.Contains(final.GetProperty("content")[0].GetProperty("text").GetString(), _elicitedPath);
    }

    [TestMethod]
    [DataRow("2025-11-25")]
    [DataRow(null)]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task MisnamedPath_ReturnsSchemaHintWithoutElicitation_ThenCorrectedCallSucceeds(
        string? protocolVersion)
    {
        var (root, solution, _) = CreateDiscoverableSolution();
        var elicitationsHandled = 0;
        SyntheticWorkspaceLoadTools.ResetWorkspaceStatusProbe(
            failureDetail: null,
            expectedLoadPath: solution);
        try
        {
            await using var harness = await CreateHarnessAsync(
                protocolVersion,
                elicitationHandler: (_, _) =>
                {
                    Interlocked.Increment(ref elicitationsHandled);
                    return ValueTask.FromResult(AcceptedPathResult(solution));
                });
            var prior = harness.RawServerMessages.Count;
            var result = await harness.Client.CallToolAsync(
                _toolName,
                new Dictionary<string, object?>
                {
                    ["solutionPath"] = solution,
                    ["verbose"] = true,
                },
                cancellationToken: CancellationToken.None);

            Assert.AreEqual(0, elicitationsHandled,
                "A misnamed argument must return correction guidance to the caller without asking the operator.");
            Assert.AreEqual(0, SyntheticWorkspaceLoadTools.WorkspaceLoadDispatchCount,
                "An invalid request must not dispatch workspace_load with an elicited replacement path.");
            Assert.IsTrue(result.IsError is true);

            var results = FindNewResults(harness.RawServerMessages, prior);
            Assert.HasCount(1, results,
                "The invalid call must finish in one result without an input_required round trip.");
            var errorResult = results[0];
            AssertSanitizedInvalidArgumentEnvelope(errorResult);
            var text = errorResult.GetProperty("content")[0].GetProperty("text").GetString()!;
            using var envelope = JsonDocument.Parse(text);
            StringAssert.Contains(envelope.RootElement.GetProperty("schemaHint").GetString(), "path");
            StringAssert.Contains(envelope.RootElement.GetProperty("message").GetString(),
                "exact name in the workspace_load schema");
            Assert.AreEqual("ArgumentException", envelope.RootElement.GetProperty("exceptionType").GetString());
            Assert.IsFalse(text.Contains(Path.GetFileName(root), StringComparison.Ordinal),
                "Argument correction guidance must not echo the unique private directory, even with JSON-escaped separators.");
            Assert.IsFalse(AnyServerRequest(harness.RawServerMessages, prior, RequestMethods.ElicitationCreate));

            var corrected = await harness.Client.CallToolAsync(
                _toolName,
                new Dictionary<string, object?>
                {
                    ["path"] = solution,
                    ["verbose"] = true,
                },
                cancellationToken: CancellationToken.None);

            Assert.IsFalse(corrected.IsError is true,
                "Correcting only the parameter name must allow the supplied existing solution to load.");
            Assert.AreEqual(0, elicitationsHandled);
            Assert.AreEqual(1, SyntheticWorkspaceLoadTools.WorkspaceLoadDispatchCount);
            using var loaded = JsonDocument.Parse(((TextContentBlock)corrected.Content![0]).Text);
            Assert.AreEqual(solution, loaded.RootElement.GetProperty("loadedPath").GetString());
        }
        finally
        {
            SyntheticWorkspaceLoadTools.ResetWorkspaceStatusProbe(failureDetail: null);
            TestFixtureFileSystem.DeleteDirectoryIfExists(root);
        }
    }

    // ── (3) sanitized non-accept outcomes ────────────────────────────────────

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task MrtrSession_DeclinedInputResponse_FallsThroughToSanitizedSchemaHintEnvelope()
    {
        await using var harness = await CreateHarnessAsync(
            protocolVersion: null,
            elicitationHandler: (_, _) =>
                new ValueTask<ElicitResult>(new ElicitResult { Action = "decline" }));

        var prior = harness.RawServerMessages.Count;
        var clientResult = await harness.Client.CallToolAsync(
            _toolName,
            cancellationToken: CancellationToken.None);

        Assert.IsTrue(clientResult.IsError is true,
            "A declined input response cannot recover the call; the existing InvalidArgument " +
            "envelope is the contract.");

        var results = FindNewResults(harness.RawServerMessages, prior);
        Assert.HasCount(2, results,
            "Initial input_required round trip, then the retry's terminal error envelope.");
        var final = results[1];
        Assert.IsTrue(final.GetProperty("isError").GetBoolean());
        AssertSanitizedInvalidArgumentEnvelope(final);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task MrtrSession_MalformedInputResponse_FallsThroughToSanitizedSchemaHintEnvelope()
    {
        var elicitationsHandled = 0;
        await using var harness = await CreateHarnessAsync(
            protocolVersion: null,
            elicitationHandler: (_, _) =>
            {
                Interlocked.Increment(ref elicitationsHandled);
                return new ValueTask<ElicitResult>(AcceptedPathResult());
            });

        // Hand-craft the retry leg: a tools/call already carrying an inputResponses entry whose
        // raw value cannot deserialize into an ElicitResult. The SDK client always sends
        // well-formed responses, so this is the only way to drive the malformed classification
        // over the real wire.
        var prior = harness.RawServerMessages.Count;
        var response = await harness.Client.SendRequestAsync(
            new JsonRpcRequest
            {
                Method = RequestMethods.ToolsCall,
                Params = new JsonObject
                {
                    ["name"] = _toolName,
                    ["arguments"] = new JsonObject(),
                    ["inputResponses"] = new JsonObject
                    {
                        [RequestScopedInputAdapter.WorkspacePathInputRequestKey] = JsonValue.Create(42),
                    },
                },
            },
            CancellationToken.None);

        Assert.AreEqual(0, elicitationsHandled,
            "A malformed retry response is terminal — the adapter must not restart the flow " +
            "with another input request.");

        var result = JsonSerializer.SerializeToElement(response.Result);
        Assert.IsFalse(result.TryGetProperty("resultType", out var resultType)
                       && resultType.GetString() == "input_required",
            "A malformed response classifies as a sanitized failure, not a fresh input_required.");
        Assert.IsTrue(result.GetProperty("isError").GetBoolean());
        AssertSanitizedInvalidArgumentEnvelope(result);
        var text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.IsFalse(text.Contains("JsonException", StringComparison.OrdinalIgnoreCase),
            "Deserialization failure detail must never leak into the envelope.");

        Assert.HasCount(1, FindNewResults(harness.RawServerMessages, prior));
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task MrtrSession_UnexpectedFormField_IsRefusedWithoutDispatch()
    {
        await using var harness = await CreateHarnessAsync(
            protocolVersion: null,
            elicitationHandler: (_, _) => ValueTask.FromResult(new ElicitResult
            {
                Action = "accept",
                Content = new Dictionary<string, JsonElement>
                {
                    ["path"] = JsonSerializer.SerializeToElement(_elicitedPath),
                    ["token"] = JsonSerializer.SerializeToElement("must-not-be-consumed"),
                },
            }));

        var result = await harness.Client.CallToolAsync(
            _toolName,
            cancellationToken: CancellationToken.None);

        Assert.IsTrue(result.IsError is true);
        var text = ((TextContentBlock)result.Content![0]).Text;
        Assert.IsFalse(text.Contains("must-not-be-consumed", StringComparison.Ordinal));
        Assert.IsFalse(text.Contains("token", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task SyntheticTool_UnauthorizedAccess_MapsToSanitizedPermissionDenied()
    {
        const string outsidePath = "C:/outside/private.slnx";
        await using var harness = await CreateHarnessAsync(
            protocolVersion: null,
            elicitationHandler: (_, _) => ValueTask.FromResult(AcceptedPathResult(outsidePath)));

        var result = await harness.Client.CallToolAsync(
            _toolName,
            cancellationToken: CancellationToken.None);

        Assert.IsTrue(result.IsError is true);
        var text = ((TextContentBlock)result.Content![0]).Text;
        Assert.IsFalse(text.Contains(outsidePath, StringComparison.OrdinalIgnoreCase));
        StringAssert.Contains(text, "PermissionDenied");
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task ProductionRootValidator_UnsanctionedWorkspacePath_MapsToSanitizedInvalidArgument()
    {
        var sanctionedRoot = Path.Combine(TestTempRoot.Current, "workspace-mrtr-sanctioned");
        Directory.CreateDirectory(sanctionedRoot);
        var outsidePath = Path.Combine(TestTempRoot.Current, "outside-private.slnx");
        await using var session = await McpRootsTestServerFactory.CreateWithSanctionedRootAsync(
            sanctionedRoot,
            CancellationToken.None,
            useLatestProtocol: true);

        ArgumentException? validationError = null;
        try
        {
            await ClientRootPathValidator.ValidatePathAgainstRootsAsync(
                session.Server,
                outsidePath,
                CancellationToken.None);
            Assert.Fail("The production root validator must reject a workspace path outside its sanctioned root.");
        }
        catch (ArgumentException ex)
        {
            validationError = ex;
        }

        Assert.IsNotNull(validationError);
        var envelope = ToolErrorHandler.ClassifyAndFormat(validationError, _toolName);
        using var document = JsonDocument.Parse(envelope);
        Assert.AreEqual(
            ToolErrorHandler.ErrorCategories.InvalidArgument.ToString(),
            document.RootElement.GetProperty("category").GetString());
        Assert.IsFalse(envelope.Contains(outsidePath, StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(envelope.Contains(
            ToolErrorHandler.ErrorCategories.PermissionDenied.ToString(),
            StringComparison.Ordinal));
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task WorkspaceIdRecovery_RetriedToolThrows_DispatchesOnceAndReturnsFailureEnvelope()
    {
        const string privateFailureDetail = "retry-private-path:C:/tenant/private.slnx";
        SyntheticWorkspaceLoadTools.ResetWorkspaceStatusProbe(privateFailureDetail);
        try
        {
            await using var harness = await CreateHarnessAsync(
                protocolVersion: null,
                elicitationHandler: (_, _) => ValueTask.FromResult(AcceptedPathResult()));

            var prior = harness.RawServerMessages.Count;
            var result = await harness.Client.CallToolAsync(
                _workspaceStatusToolName,
                cancellationToken: CancellationToken.None);

            Assert.IsTrue(result.IsError is true,
                "The owning filter must classify the retried tool failure into one terminal envelope.");
            Assert.AreEqual(1, SyntheticWorkspaceLoadTools.WorkspaceStatusDispatchCount,
                "A failed recovered retry must not fall through and dispatch the original missing arguments again. " +
                $"workspace_load dispatches={SyntheticWorkspaceLoadTools.WorkspaceLoadDispatchCount}; " +
                $"result={((TextContentBlock)result.Content![0]).Text}; wire=" +
                string.Join(" | ", harness.RawServerMessages));
            var text = ((TextContentBlock)result.Content![0]).Text;
            using var payloadDocument = JsonDocument.Parse(text);
            var payload = payloadDocument.RootElement;
            Assert.AreEqual(ToolErrorHandler.ErrorCategories.InvalidOperation.ToString(),
                payload.GetProperty("category").GetString());
            Assert.AreEqual(_workspaceStatusToolName, payload.GetProperty("tool").GetString());
            Assert.IsFalse(text.Contains(privateFailureDetail, StringComparison.Ordinal),
                "The classified envelope must not echo raw retry exception detail.");
            var results = FindNewResults(harness.RawServerMessages, prior);
            Assert.HasCount(2, results);
            Assert.AreEqual("input_required", results[0].GetProperty("resultType").GetString());
            Assert.IsTrue(results[1].GetProperty("isError").GetBoolean());
        }
        finally
        {
            SyntheticWorkspaceLoadTools.ResetWorkspaceStatusProbe(failureDetail: null);
        }
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task WorkspaceIdRecovery_NonStringValue_PreservesBinderInvalidArgumentWithoutRecovery()
    {
        var elicitationCount = 0;
        SyntheticWorkspaceLoadTools.ResetWorkspaceStatusProbe("must-not-run");
        try
        {
            await using var harness = await CreateHarnessAsync(
                protocolVersion: null,
                elicitationHandler: (_, _) =>
                {
                    Interlocked.Increment(ref elicitationCount);
                    return ValueTask.FromResult(AcceptedPathResult());
                });

            var prior = harness.RawServerMessages.Count;
            var result = await harness.Client.CallToolAsync(
                _workspaceStatusToolName,
                new Dictionary<string, object?> { ["workspaceId"] = 42 },
                cancellationToken: CancellationToken.None);

            Assert.IsTrue(result.IsError is true);
            Assert.AreEqual(0, elicitationCount,
                "A present but invalid workspaceId is not omission and must never start recovery.");
            Assert.AreEqual(0, SyntheticWorkspaceLoadTools.WorkspaceStatusDispatchCount,
                "The binder must reject the value before the synthetic tool body runs.");
            var results = FindNewResults(harness.RawServerMessages, prior);
            Assert.HasCount(1, results,
                "Malformed explicit input must produce one terminal envelope, not an MRTR exchange.");
            Assert.IsFalse(results[0].TryGetProperty("resultType", out var resultType) &&
                           resultType.GetString() == "input_required");
            using var payloadDocument = JsonDocument.Parse(((TextContentBlock)result.Content![0]).Text);
            var payload = payloadDocument.RootElement;
            Assert.AreEqual(ToolErrorHandler.ErrorCategories.InvalidArgument.ToString(),
                payload.GetProperty("category").GetString());
        }
        finally
        {
            SyntheticWorkspaceLoadTools.ResetWorkspaceStatusProbe(failureDetail: null);
        }
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task WorkspacePathRetry_WithConcurrentWorkspaceAndState_UsesAcceptedPathNotAmbientWorkspace()
    {
        var unrelatedWorkspaceId = Guid.NewGuid().ToString("N");
        var manager = new FailClosedWorkspaceManagerStub(WorkspaceStatus(unrelatedWorkspaceId));
        var elicitationCount = 0;
        SyntheticWorkspaceLoadTools.ResetWorkspaceStatusProbe(
            failureDetail: null,
            expectedWorkspaceId: _syntheticWorkspaceId);
        try
        {
            await using var harness = await CreateHarnessAsync(
                protocolVersion: null,
                elicitationHandler: (_, _) =>
                {
                    Interlocked.Increment(ref elicitationCount);
                    return ValueTask.FromResult(AcceptedPathResult());
                },
                manager);
            var responseValue = InputResponse.FromElicitResult(AcceptedPathResult()).RawValue;
            var unrelatedState = RequestStateCodec.CaptureWorkspaceId(
                new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                {
                    [ElicitationAllowlistPolicy.WorkspaceIdParameterName] =
                        JsonSerializer.SerializeToElement(unrelatedWorkspaceId),
                },
                ElicitationAllowlistPolicy.WorkspaceIdParameterName);

            var response = await harness.Client.SendRequestAsync(
                new JsonRpcRequest
                {
                    Method = RequestMethods.ToolsCall,
                    Params = new JsonObject
                    {
                        ["name"] = _workspaceStatusToolName,
                        ["arguments"] = new JsonObject(),
                        ["requestState"] = unrelatedState,
                        ["inputResponses"] = new JsonObject
                        {
                            [RequestScopedInputAdapter.WorkspacePathInputRequestKey] =
                                JsonNode.Parse(responseValue.GetRawText()),
                        },
                    },
                },
                CancellationToken.None);

            var result = JsonSerializer.SerializeToElement(response.Result);
            Assert.IsFalse(result.TryGetProperty("isError", out var isError) && isError.GetBoolean());
            Assert.AreEqual(0, elicitationCount,
                "The supplied request-scoped response must be consumed without a second prompt.");
            Assert.AreEqual(1, SyntheticWorkspaceLoadTools.WorkspaceLoadDispatchCount,
                "The accepted path must be loaded even when another workspace appeared before retry.");
            Assert.AreEqual(1, SyntheticWorkspaceLoadTools.WorkspaceStatusDispatchCount);
            StringAssert.Contains(result.GetProperty("content")[0].GetProperty("text").GetString(),
                _syntheticWorkspaceId);
        }
        finally
        {
            SyntheticWorkspaceLoadTools.ResetWorkspaceStatusProbe(failureDetail: null);
        }
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task ExplicitWorkspaceId_WinsOverCraftedWorkspacePathResponse()
    {
        var explicitWorkspaceId = Guid.NewGuid().ToString("N");
        var elicitationCount = 0;
        SyntheticWorkspaceLoadTools.ResetWorkspaceStatusProbe(
            failureDetail: null,
            expectedWorkspaceId: explicitWorkspaceId);
        try
        {
            await using var harness = await CreateHarnessAsync(
                protocolVersion: null,
                elicitationHandler: (_, _) =>
                {
                    Interlocked.Increment(ref elicitationCount);
                    return ValueTask.FromResult(AcceptedPathResult());
                });
            var responseValue = InputResponse.FromElicitResult(AcceptedPathResult()).RawValue;

            var response = await harness.Client.SendRequestAsync(
                new JsonRpcRequest
                {
                    Method = RequestMethods.ToolsCall,
                    Params = new JsonObject
                    {
                        ["name"] = _workspaceStatusToolName,
                        ["arguments"] = new JsonObject
                        {
                            [ElicitationAllowlistPolicy.WorkspaceIdParameterName] = explicitWorkspaceId,
                        },
                        ["inputResponses"] = new JsonObject
                        {
                            [RequestScopedInputAdapter.WorkspacePathInputRequestKey] =
                                JsonNode.Parse(responseValue.GetRawText()),
                        },
                    },
                },
                CancellationToken.None);

            var result = JsonSerializer.SerializeToElement(response.Result);
            Assert.IsFalse(result.TryGetProperty("isError", out var isError) && isError.GetBoolean());
            Assert.AreEqual(0, elicitationCount);
            Assert.AreEqual(0, SyntheticWorkspaceLoadTools.WorkspaceLoadDispatchCount,
                "A stale/crafted path response must never overwrite an explicit workspaceId.");
            Assert.AreEqual(1, SyntheticWorkspaceLoadTools.WorkspaceStatusDispatchCount);
            StringAssert.Contains(result.GetProperty("content")[0].GetProperty("text").GetString(),
                explicitWorkspaceId);
        }
        finally
        {
            SyntheticWorkspaceLoadTools.ResetWorkspaceStatusProbe(failureDetail: null);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task NonAcceptedWorkspacePathResponse_WithValidState_FailsClosed(
        bool malformedResponse)
    {
        var encodedWorkspaceId = Guid.NewGuid().ToString("N");
        var ambientWorkspaceId = Guid.NewGuid().ToString("N");
        var manager = new FailClosedWorkspaceManagerStub(WorkspaceStatus(ambientWorkspaceId));
        var elicitationCount = 0;
        SyntheticWorkspaceLoadTools.ResetWorkspaceStatusProbe(failureDetail: null);
        try
        {
            await using var harness = await CreateHarnessAsync(
                protocolVersion: null,
                elicitationHandler: (_, _) =>
                {
                    Interlocked.Increment(ref elicitationCount);
                    return ValueTask.FromResult(AcceptedPathResult());
                },
                manager);
            var state = RequestStateCodec.CaptureWorkspaceId(
                new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                {
                    [ElicitationAllowlistPolicy.WorkspaceIdParameterName] =
                        JsonSerializer.SerializeToElement(encodedWorkspaceId),
                },
                ElicitationAllowlistPolicy.WorkspaceIdParameterName);
            JsonNode? responseValue = malformedResponse
                ? JsonValue.Create(42)
                : JsonNode.Parse(InputResponse.FromElicitResult(
                    new ElicitResult { Action = "decline" }).RawValue.GetRawText());

            var response = await harness.Client.SendRequestAsync(
                new JsonRpcRequest
                {
                    Method = RequestMethods.ToolsCall,
                    Params = new JsonObject
                    {
                        ["name"] = _workspaceStatusToolName,
                        ["arguments"] = new JsonObject(),
                        ["requestState"] = state,
                        ["inputResponses"] = new JsonObject
                        {
                            [RequestScopedInputAdapter.WorkspacePathInputRequestKey] = responseValue,
                        },
                    },
                },
                CancellationToken.None);

            var result = JsonSerializer.SerializeToElement(response.Result);
            Assert.IsTrue(result.GetProperty("isError").GetBoolean());
            Assert.AreEqual(0, elicitationCount);
            Assert.AreEqual(0, SyntheticWorkspaceLoadTools.WorkspaceLoadDispatchCount);
            Assert.AreEqual(0, SyntheticWorkspaceLoadTools.WorkspaceStatusDispatchCount,
                "A non-accepted path response must not fall back to request state or ambient state.");
            using var payloadDocument = JsonDocument.Parse(
                result.GetProperty("content")[0].GetProperty("text").GetString()!);
            var payload = payloadDocument.RootElement;
            Assert.AreEqual(ToolErrorHandler.ErrorCategories.InvalidArgument.ToString(),
                payload.GetProperty("category").GetString());
        }
        finally
        {
            SyntheticWorkspaceLoadTools.ResetWorkspaceStatusProbe(failureDetail: null);
        }
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task RequestState_PreservesAutoResolvedWorkspaceAcrossMrtrAmbientChange()
    {
        var originalWorkspaceId = Guid.NewGuid().ToString("N");
        var concurrentWorkspaceId = Guid.NewGuid().ToString("N");
        var manager = new FailClosedWorkspaceManagerStub(WorkspaceStatus(originalWorkspaceId));
        SyntheticWorkspaceLoadTools.ResetWorkspaceStatusProbe(
            failureDetail: null,
            expectedWorkspaceId: originalWorkspaceId);
        try
        {
            await using var harness = await CreateHarnessAsync(
                protocolVersion: null,
                elicitationHandler: (_, _) =>
                {
                    manager.ReplaceWith(WorkspaceStatus(concurrentWorkspaceId));
                    return ValueTask.FromResult(AcceptedChoice("first"));
                },
                manager);
            var prior = harness.RawServerMessages.Count;

            var result = await harness.Client.CallToolAsync(
                _workspaceStatusToolName,
                new Dictionary<string, object?> { ["requestChoice"] = true },
                cancellationToken: CancellationToken.None);

            Assert.IsFalse(result.IsError is true);
            StringAssert.Contains(((TextContentBlock)result.Content![0]).Text, originalWorkspaceId);
            Assert.IsFalse(((TextContentBlock)result.Content[0]).Text.Contains(
                concurrentWorkspaceId,
                StringComparison.Ordinal),
                "The retry must not rebind to ambient workspace state that changed mid-MRTR.");
            using var payloadDocument = JsonDocument.Parse(((TextContentBlock)result.Content[0]).Text);
            var payload = payloadDocument.RootElement;
            Assert.AreEqual("request-state",
                payload.GetProperty("_meta").GetProperty("autoResolution").GetString());

            var results = FindNewResults(harness.RawServerMessages, prior);
            Assert.HasCount(2, results);
            var requestState = results[0].GetProperty("requestState").GetString();
            Assert.IsTrue(RequestStateCodec.TryRestoreWorkspaceId(requestState, out var restored));
            Assert.AreEqual(originalWorkspaceId, restored);
            Assert.AreEqual(concurrentWorkspaceId, manager.ListWorkspaces().Single().WorkspaceId,
                "The fixture must genuinely change ambient state before the retry.");
            Assert.AreEqual(2, SyntheticWorkspaceLoadTools.WorkspaceStatusDispatchCount,
                "MRTR re-enters the tool once to publish the choice and once to complete it.");
        }
        finally
        {
            SyntheticWorkspaceLoadTools.ResetWorkspaceStatusProbe(failureDetail: null);
        }
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task RequestState_PreservesPathRecoveredWorkspaceAcrossSecondMrtrStage()
    {
        var concurrentWorkspaceId = Guid.NewGuid().ToString("N");
        var manager = new FailClosedWorkspaceManagerStub();
        var promptCount = 0;
        SyntheticWorkspaceLoadTools.ResetWorkspaceStatusProbe(
            failureDetail: null,
            expectedWorkspaceId: _syntheticWorkspaceId);
        try
        {
            await using var harness = await CreateHarnessAsync(
                protocolVersion: null,
                elicitationHandler: (_, _) =>
                {
                    var prompt = Interlocked.Increment(ref promptCount);
                    if (prompt == 1)
                    {
                        return ValueTask.FromResult(AcceptedPathResult());
                    }

                    manager.ReplaceWith(WorkspaceStatus(concurrentWorkspaceId));
                    return ValueTask.FromResult(AcceptedChoice("first"));
                },
                manager);
            var prior = harness.RawServerMessages.Count;

            var result = await harness.Client.CallToolAsync(
                _workspaceStatusToolName,
                new Dictionary<string, object?> { ["requestChoice"] = true },
                cancellationToken: CancellationToken.None);

            Assert.IsFalse(result.IsError is true);
            Assert.AreEqual(2, promptCount,
                "The logical call must request a path first and a choice after loading it.");
            Assert.AreEqual(1, SyntheticWorkspaceLoadTools.WorkspaceLoadDispatchCount);
            Assert.AreEqual(2, SyntheticWorkspaceLoadTools.WorkspaceStatusDispatchCount,
                "MRTR re-enters the original tool once for the second input request and once to complete.");
            var text = ((TextContentBlock)result.Content![0]).Text;
            StringAssert.Contains(text, _syntheticWorkspaceId);
            Assert.IsFalse(text.Contains(concurrentWorkspaceId, StringComparison.Ordinal),
                "The second MRTR retry must remain pinned to the path-recovered workspace.");

            var results = FindNewResults(harness.RawServerMessages, prior);
            Assert.HasCount(3, results);
            Assert.IsFalse(results[0].TryGetProperty("requestState", out _),
                "No workspace exists before the path response is accepted.");
            Assert.AreEqual("input_required", results[1].GetProperty("resultType").GetString());
            Assert.IsTrue(results[1].GetProperty("inputRequests").TryGetProperty(
                RequestScopedInputAdapter.SymbolChoiceInputRequestKey,
                out _));
            var state = results[1].GetProperty("requestState").GetString();
            Assert.IsTrue(RequestStateCodec.TryRestoreWorkspaceId(state, out var restored));
            Assert.AreEqual(_syntheticWorkspaceId, restored,
                "Temporary retry arguments must be captured before the coordinator restores them.");
            Assert.AreEqual(concurrentWorkspaceId, manager.ListWorkspaces().Single().WorkspaceId,
                "The fixture must genuinely change ambient state before the final retry.");
        }
        finally
        {
            SyntheticWorkspaceLoadTools.ResetWorkspaceStatusProbe(failureDetail: null);
        }
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task LegacyRequestState_IsIgnoredAndSingleAmbientWorkspaceRemainsAuthoritative()
    {
        var encodedWorkspaceId = Guid.NewGuid().ToString("N");
        var ambientWorkspaceId = Guid.NewGuid().ToString("N");
        var manager = new FailClosedWorkspaceManagerStub(WorkspaceStatus(ambientWorkspaceId));
        SyntheticWorkspaceLoadTools.ResetWorkspaceStatusProbe(
            failureDetail: null,
            expectedWorkspaceId: ambientWorkspaceId);
        try
        {
            await using var harness = await CreateHarnessAsync(
                protocolVersion: "2025-11-25",
                elicitationHandler: (_, _) => ValueTask.FromResult(AcceptedPathResult()),
                manager);
            var encodedState = RequestStateCodec.CaptureWorkspaceId(
                new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                {
                    [ElicitationAllowlistPolicy.WorkspaceIdParameterName] =
                        JsonSerializer.SerializeToElement(encodedWorkspaceId),
                },
                ElicitationAllowlistPolicy.WorkspaceIdParameterName);

            var response = await harness.Client.SendRequestAsync(
                new JsonRpcRequest
                {
                    Method = RequestMethods.ToolsCall,
                    Params = new JsonObject
                    {
                        ["name"] = _workspaceStatusToolName,
                        ["arguments"] = new JsonObject(),
                        ["requestState"] = encodedState,
                    },
                },
                CancellationToken.None);

            var result = JsonSerializer.SerializeToElement(response.Result);
            var text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
            StringAssert.Contains(text, ambientWorkspaceId);
            Assert.IsFalse(text.Contains(encodedWorkspaceId, StringComparison.Ordinal),
                "Legacy requests must ignore the modern requestState field.");
        }
        finally
        {
            SyntheticWorkspaceLoadTools.ResetWorkspaceStatusProbe(failureDetail: null);
        }
    }

    // ── (4) cancellation through the adapter's legacy leg ────────────────────

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public Task LegacySession_CancelledDuringElicitation_SurfacesProtocolCancellation_NotToolError() =>
        RunLegacyElicitationCancellationAsync();

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task LegacySession_StartupTimeout_SettlesRealCallHandlerAndDispatchBeforeDisposal()
    {
        var witness = new WorkspaceStartupTimeoutWitness();
        var failure = await Assert.ThrowsExactlyAsync<TimeoutException>(
            () => RunLegacyElicitationCancellationAsync(witness));

        Assert.AreSame(witness.StartupFailure, failure);
        Assert.IsTrue(witness.EnteredWithPendingCall,
            "The startup wait must expire with the real SDK call and client reply still pending.");
        Assert.IsTrue(witness.LegacyReplyPendingAtCleanupEntry,
            "The handler reply must still be held when startup timeout reaches cleanup.");
        Assert.IsTrue(witness.OwnerCancelledAtDisposal,
            $"The exact legacy owner reached disposal without cancellation. " +
            $"Call settled: {witness.CallSettledAtDisposal}. Dispatch settled: {witness.DispatchSettledAtDisposal}.");
        Assert.IsTrue(witness.CallSettledAtDisposal && witness.DispatchSettledAtDisposal &&
            witness.LegacyReplySettledAtDisposal,
            "The tool call, client reply and actual first server dispatch must settle before disposal.");
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task LegacySession_ClientCancellationPrecedesFirstServerExit_DelaysAcceptedReply()
    {
        var witness = new CancellationOrderingWitness(holdDispatchCompletion: true);
        await RunLegacyElicitationCancellationAsync(ordering: witness);

        Assert.IsTrue(witness.BoundaryReached);
        Assert.IsTrue(witness.CancellationSettledAtBoundary,
            "The healthy follow-up's accepted answer must stay pending until the actual first dispatch exits canceled. " +
            $"Request id: {witness.Dispatch.RequestWireId}. Cancellation id: {witness.Dispatch.CancellationWireId}. " +
            $"Raw SDK token canceled: {witness.Dispatch.RawToken.IsCancellationRequested}. " +
            $"Filter observed cancellation exception: {witness.Dispatch.ExitedWithRawCancellation}.");
        Assert.IsTrue(witness.Dispatch.ExitedWithRawCancellation);
    }

    private static async Task RunLegacyElicitationCancellationAsync(
        WorkspaceStartupTimeoutWitness? witness = null,
        CancellationOrderingWitness? ordering = null)
    {
        var elicitation = new ControlledElicitation(holdStartup: witness is not null);

        await using var harness = await CreateHarnessAsync(
            protocolVersion: "2025-11-25",
            elicitationHandler: elicitation.HandleAsync,
            dispatchWitness: witness?.Dispatch ?? ordering?.Dispatch);

        CancellationToken ownerToken = default;
        Task<CallToolResult>? call = null;
        try
        {
            var prior = harness.RawServerMessages.Count;
            using var cts = new CancellationTokenSource();
            ownerToken = cts.Token;
            call = harness.Client.CallToolAsync(_toolName, cancellationToken: ownerToken).AsTask();

            // Only cancel once the elicitation genuinely reached the client, so the adapter's
            // legacy ElicitAsync await is the thing observing cancellation.
            if (witness is not null)
            {
                await witness.ObserveActualEntryAsync(elicitation.Entered, call, elicitation.Reply);
            }

            await WaitForStartupAsync(elicitation.Started, witness);
            await cts.CancelAsync();

            OperationCanceledException? caught = null;
            try
            {
                var result = await call;
                Assert.Fail(
                    "Expected protocol cancellation, but the call completed with " +
                    $"isError={result.IsError}. A cancelled elicitation must never be " +
                    "converted into a tool result.");
            }
            catch (OperationCanceledException ex)
            {
                // The SDK surfaces TaskCanceledException; catch the base class manually.
                caught = ex;
            }

            Assert.IsNotNull(caught);

            // Release the (now moot) elicitation and prove the server survived the cancelled
            // round trip; this also gives a deterministic wire boundary for the assertion below.
            ordering?.RecordBoundary();
            elicitation.Release(AcceptedPathResult());
            var followUp = await harness.Client.CallToolAsync(
                _toolName,
                cancellationToken: CancellationToken.None);
            Assert.IsFalse(followUp.IsError is true,
                "The server must stay healthy after a cancelled elicitation round trip.");

            foreach (var result in FindNewResults(harness.RawServerMessages, prior))
            {
                Assert.IsFalse(
                    result.TryGetProperty("isError", out var isError) && isError.GetBoolean(),
                    "Cancellation must reach the SDK as OperationCanceledException — never be " +
                    $"downgraded to a tool-error envelope. Saw: {result.GetRawText()}");
            }
        }
        finally
        {
            // Never leave the client's elicitation handler pending — an unanswered handler
            // wedges McpClient.DisposeAsync forever (see InMemoryMcpClientServerHarness remarks).
            if (witness is not null)
            {
                witness.RecordLegacyCleanupEntry(elicitation);
            }

            elicitation.Release(new ElicitResult { Action = "cancel" });
            if (ordering is not null)
            {
                await ordering.FinishObservationAsync();
            }

            if (witness is not null && call is not null)
            {
                await witness.RecordBeforeDisposalAsync(ownerToken, call, elicitation: elicitation);
            }
        }
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task UniqueDiscovery_AutoLoadsThroughRegisteredTool_ThenDispatchesOriginalOnce()
    {
        var (root, solution, source) = CreateDiscoverableSolution();
        SyntheticWorkspaceLoadTools.ResetWorkspaceStatusProbe(
            failureDetail: null,
            expectedLoadPath: solution);
        try
        {
            await using var harness = await CreateHarnessAsync(
                protocolVersion: null,
                elicitationHandler: (_, _) => ValueTask.FromResult(new ElicitResult { Action = "decline" }),
                sanctionedRoot: root);

            var result = await harness.Client.CallToolAsync(
                _workspaceStatusToolName,
                new Dictionary<string, object?> { ["filePath"] = source },
                cancellationToken: CancellationToken.None);

            Assert.IsFalse(result.IsError is true);
            Assert.AreEqual(1, SyntheticWorkspaceLoadTools.WorkspaceLoadDispatchCount,
                "Unique discovery must invoke the registered workspace_load primitive exactly once.");
            Assert.AreEqual(1, SyntheticWorkspaceLoadTools.WorkspaceStatusDispatchCount,
                "The original tool must dispatch exactly once after its workspaceId is patched.");

            using var payloadDocument = JsonDocument.Parse(((TextContentBlock)result.Content![0]).Text);
            var payload = payloadDocument.RootElement;
            Assert.AreEqual(_syntheticWorkspaceId, payload.GetProperty("workspaceId").GetString());
            var meta = payload.GetProperty("_meta");
            Assert.AreEqual("auto-loaded", meta.GetProperty("autoResolution").GetString());
            var elapsed = meta.GetProperty("autoLoadElapsedMs").GetInt64();
            Assert.IsTrue(elapsed >= 0 && elapsed < 30_000,
                "Auto-load timing must be present and bounded by the wire-test timeout.");
        }
        finally
        {
            SyntheticWorkspaceLoadTools.ResetWorkspaceStatusProbe(failureDetail: null);
            TestFixtureFileSystem.DeleteDirectoryIfExists(root);
        }
    }

    [TestMethod]
    [DataRow("missing-id")]
    [DataRow("cancellation")]
    [Timeout(30_000, CooperativeCancellation = true)]
    public Task AutoLoadFailure_DoesNotDispatchOriginalOrPatchWorkspaceId(string outcome) =>
        RunAutoLoadFailureAsync(outcome);

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task AutoLoad_StartupTimeout_SettlesRealCallProbeAndDispatchBeforeDisposal()
    {
        var witness = new WorkspaceStartupTimeoutWitness();
        var failure = await Assert.ThrowsExactlyAsync<TimeoutException>(
            () => RunAutoLoadFailureAsync("cancellation", witness));

        Assert.AreSame(witness.StartupFailure, failure);
        AssertHeldLoadSettled(witness);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task AutoLoad_StartupTimeoutAndCancelCallbackFailure_PreserveBothAndFinishCleanup()
    {
        var sentinel = new InvalidOperationException("Sentinel from the exact workspace tool call owner");
        var witness = new WorkspaceStartupTimeoutWitness(cleanupFault: sentinel);
        var failure = await Assert.ThrowsAsync<Exception>(() => RunAutoLoadFailureAsync("cancellation", witness));

        Assert.IsNotNull(witness.StartupFailure);
        var failures = failure is AggregateException aggregate
            ? aggregate.Flatten().InnerExceptions
            : (IReadOnlyList<Exception>)[failure];
        Assert.IsTrue(failures.Any(error => ReferenceEquals(error, witness.StartupFailure)),
            "Cleanup must retain the startup timeout by identity.");
        Assert.IsTrue(failures.Any(error => ReferenceEquals(error, sentinel)),
            "Cleanup must retain the separate cancellation callback fault by identity. " +
            witness.ServerCancellationDiagnostic);
        AssertHeldLoadSettled(witness);
        Assert.IsFalse(witness.ProbeAcknowledgedRawCancellationAtDisposal,
            "The fault scenario holds raw cancellation acknowledgment. Cleanup must explicitly abort the probe.");
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task AutoLoad_StartupTimeoutBeforeFirstDispatchPublication_RejectsLateAttempt()
    {
        var witness = new WorkspaceStartupTimeoutWitness(pausePublication: true);
        var failure = await Assert.ThrowsExactlyAsync<TimeoutException>(
            () => RunAutoLoadFailureAsync("cancellation", witness));

        Assert.AreSame(witness.StartupFailure, failure);
        Assert.IsTrue(witness.EnteredWithPendingCall,
            "The real filter must enter its publication gate while the exact SDK call is pending.");
        Assert.IsFalse(witness.DispatchAdmittedAfterDisposalSnapshot,
            $"Cleanup must seal publication before disposal. Registered loads after gate release: " +
            $"{witness.LoadDispatchesAfterPublication}. {witness.ServerCancellationDiagnostic}");
        Assert.AreEqual(0, witness.LoadDispatchesAfterPublication);
        Assert.AreEqual(0, witness.StatusDispatchesAfterSettlement);
        Assert.IsTrue(witness.OwnerCancelledAtDisposal && witness.CallSettledAtDisposal);
        Assert.IsTrue(witness.ProbeReset && witness.RootDeleted);
    }

    private static void AssertHeldLoadSettled(WorkspaceStartupTimeoutWitness witness)
    {
        Assert.IsTrue(witness.EnteredWithPendingCall,
            "The real registered workspace_load must be holding while the startup wait expires.");
        Assert.IsTrue(witness.OwnerCancelledAtDisposal,
            $"The exact auto-load owner reached disposal without cancellation. " +
            $"Call settled: {witness.CallSettledAtDisposal}. Probe settled: {witness.ProbeSettledAtDisposal}. " +
            $"Dispatch settled: {witness.DispatchSettledAtDisposal}. {witness.ServerCancellationDiagnostic}");
        Assert.IsTrue(witness.CallSettledAtDisposal && witness.ProbeSettledAtDisposal &&
            witness.DispatchSettledAtDisposal,
            "The client call, actual registered load wait and server dispatch must settle before disposal.");
        Assert.AreEqual(0, witness.StatusDispatchesAfterSettlement);
        Assert.IsTrue(witness.ProbeReset && witness.RootDeleted);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task AutoLoad_ClientCancellationPrecedesLoadAcknowledgment_DelaysCounterAssertions()
    {
        var witness = new CancellationOrderingWitness(holdDispatchCompletion: false);
        await RunAutoLoadFailureAsync("cancellation", ordering: witness);

        Assert.IsTrue(witness.BoundaryReached);
        Assert.IsTrue(witness.CancellationSettledAtBoundary,
            "The counters must be read after the real load acknowledges cancellation and its server request exits. " +
            witness.ServerCancellationDiagnostic);
        Assert.IsTrue(witness.ProbeObservedCancellation.IsCompletedSuccessfully);
    }

    private static async Task RunAutoLoadFailureAsync(
        string outcome,
        WorkspaceStartupTimeoutWitness? witness = null,
        CancellationOrderingWitness? ordering = null)
    {
        var (root, solution, source) = CreateDiscoverableSolution();
        var behavior = outcome == "missing-id"
            ? SyntheticLoadBehavior.MissingWorkspaceId
            : SyntheticLoadBehavior.WaitForCancellation;
        SyntheticWorkspaceLoadTools.ResetWorkspaceStatusProbe(
            failureDetail: null,
            expectedLoadPath: solution,
            loadBehavior: behavior,
            startupWitness: witness,
            cancellationOrdering: ordering);
        try
        {
            await using var harness = await CreateHarnessAsync(
                protocolVersion: null,
                elicitationHandler: (_, _) => ValueTask.FromResult(new ElicitResult { Action = "decline" }),
                sanctionedRoot: root,
                enableElicitation: false,
                dispatchWitness: witness?.Dispatch ?? ordering?.Dispatch);
            using var cts = new CancellationTokenSource();
            var call = harness.Client.CallToolAsync(
                _workspaceStatusToolName,
                new Dictionary<string, object?> { ["filePath"] = source },
                cancellationToken: cts.Token).AsTask();
            using var cleanupFault = witness?.CleanupFault is { } sentinel
                ? cts.Token.Register(() => throw sentinel)
                : default;

            try
            {
                if (behavior == SyntheticLoadBehavior.WaitForCancellation)
                {
                    if (witness is not null)
                    {
                        await witness.ObserveActualEntryAsync(witness.ActualEntry, call);
                    }

                    await WaitForStartupAsync(SyntheticWorkspaceLoadTools.WaitForLoadStartAsync(), witness);
                    await cts.CancelAsync();
                    await Assert.ThrowsAsync<OperationCanceledException>(async () => await call);
                }
                else
                {
                    var result = await call;
                    Assert.IsTrue(result.IsError is true,
                        "A load response without workspaceId must fall through without inventing identity.");
                    Assert.IsFalse(((TextContentBlock)result.Content![0]).Text.Contains(
                        _syntheticWorkspaceId,
                        StringComparison.Ordinal));
                }

                ordering?.RecordBoundary();
                Assert.AreEqual(1, SyntheticWorkspaceLoadTools.WorkspaceLoadDispatchCount);
                Assert.AreEqual(0, SyntheticWorkspaceLoadTools.WorkspaceStatusDispatchCount,
                    "Cancellation or a missing load id must not dispatch the original tool.");
            }
            finally
            {
                if (ordering is not null)
                {
                    await ordering.FinishObservationAsync();
                }

                if (witness is not null)
                {
                    await witness.RecordBeforeDisposalAsync(cts.Token, call, guardOwner: cts);
                }
            }
        }
        finally
        {
            SyntheticWorkspaceLoadTools.ResetWorkspaceStatusProbe(failureDetail: null);
            witness?.RecordProbeReset();
            TestFixtureFileSystem.DeleteDirectoryIfExists(root);
            witness?.RecordRootDeletion(root);
        }
    }

    // ── plumbing ─────────────────────────────────────────────────────────────

    private static async Task WaitForStartupAsync(Task started, WorkspaceStartupTimeoutWitness? witness)
    {
        try
        {
            await started.WaitAsync(witness is null ? TimeSpan.FromSeconds(10) : TimeSpan.Zero);
        }
        catch (TimeoutException failure)
        {
            witness?.RecordStartupFailure(failure);
            throw;
        }
    }

    private static (string Root, string Solution, string Source) CreateDiscoverableSolution()
    {
        var root = Path.Combine(TestTempRoot.Current, "autoload-wire-" + Guid.NewGuid().ToString("N"));
        var sourceDirectory = Path.Combine(root, "src");
        Directory.CreateDirectory(sourceDirectory);
        var solution = Path.Combine(root, "AutoLoad.slnx");
        var source = Path.Combine(sourceDirectory, "Class1.cs");
        File.WriteAllText(solution, "<Solution />");
        File.WriteAllText(source, "namespace AutoLoad; internal sealed class Class1;");
        return (root, Path.GetFullPath(solution), Path.GetFullPath(source));
    }


    private static ElicitResult AcceptedPathResult(string path = _elicitedPath) => new()
    {
        Action = "accept",
        Content = new Dictionary<string, JsonElement>
        {
            ["path"] = JsonSerializer.SerializeToElement(path),
        },
    };

    private static ElicitResult AcceptedChoice(string choice) => new()
    {
        Action = "accept",
        Content = new Dictionary<string, JsonElement>
        {
            ["choice"] = JsonSerializer.SerializeToElement(choice),
        },
    };

    private static async Task<InMemoryMcpClientServerHarness> CreateHarnessAsync(
        string? protocolVersion,
        Func<ElicitRequestParams?, CancellationToken, ValueTask<ElicitResult>> elicitationHandler,
        IWorkspaceManager? workspaceManager = null,
        string? sanctionedRoot = null,
        bool enableElicitation = true,
        FirstDispatchWitness? dispatchWitness = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(workspaceManager ?? new FailClosedWorkspaceManagerStub());
        services.AddSingleton(new SecurityOptions
        {
            SanctionedRoots = sanctionedRoot is null ? [] : [sanctionedRoot],
        });
        services
            .AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation
                {
                    Name = "mrtr-wire-contract-test",
                    Version = "1.0.0",
                };
            })
            .WithTools<SyntheticWorkspaceLoadTools>()
            .WithRequestFilters(filters => filters.AddCallToolFilter(next =>
            {
                var structured = StructuredCallToolFilter.Create(next);
                return dispatchWitness is null ? structured : dispatchWitness.Wrap(structured);
            }));
        var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<McpServerOptions>>().Value;
        if (dispatchWitness is not null)
        {
            options.Filters.Message.IncomingFilters.Add(dispatchWitness.ObserveIncoming);
        }

        return await InMemoryMcpClientServerHarness.CreateAsync(
            transportName: $"mrtr-wire-{protocolVersion ?? "modern"}",
            clientCapabilities: enableElicitation
                ? new ClientCapabilities { Elicitation = new ElicitationCapability() }
                : new ClientCapabilities(),
            clientHandlers: new McpClientHandlers { ElicitationHandler = elicitationHandler },
            disposalFailureContext: "mrtr-wire-contract",
            cancellationToken: CancellationToken.None,
            protocolVersion: protocolVersion,
            serverOptions: options,
            serverServicesFactory: () => provider,
            captureServerMessages: true);
    }

    private static IReadOnlyList<JsonElement> FindNewResults(
        IReadOnlyList<string> rawMessages,
        int priorMessageCount) =>
        rawMessages
            .Skip(priorMessageCount)
            .Select(static rawMessage => JsonNode.Parse(rawMessage))
            .OfType<JsonObject>()
            .Where(static message => message["result"] is not null)
            .Select(static message => JsonSerializer.SerializeToElement(message["result"]))
            .ToArray();

    private static bool AnyServerRequest(
        IReadOnlyList<string> rawMessages,
        int priorMessageCount,
        string method) =>
        rawMessages
            .Skip(priorMessageCount)
            .Select(static rawMessage => JsonNode.Parse(rawMessage))
            .OfType<JsonObject>()
            .Any(message => (string?)message["method"] == method);

    /// <summary>
    /// The redaction contract shared with <c>tool-error-envelope-sensitive-detail-disclosure</c>:
    /// the terminal envelope stays the classified <c>InvalidArgument</c> schema-hint shape with
    /// no exception type names or stack frames.
    /// </summary>
    private static void AssertSanitizedInvalidArgumentEnvelope(JsonElement result)
    {
        var text = result.GetProperty("content")[0].GetProperty("text").GetString();
        Assert.IsNotNull(text);
        StringAssert.Contains(text, "InvalidArgument");
        Assert.IsFalse(text.Contains("InputRequiredException", StringComparison.Ordinal),
            "The MRTR protocol signal must never leak into a client-facing envelope.");
        Assert.IsFalse(text.Contains("   at ", StringComparison.Ordinal),
            "Stack frames must never leak into a client-facing envelope.");
    }

    [McpServerToolType]
    private sealed class SyntheticWorkspaceLoadTools
    {
        private static int _workspaceStatusDispatchCount;
        private static int _workspaceLoadDispatchCount;
        private static string? _workspaceStatusFailureDetail;
        private static string _expectedWorkspaceId = _syntheticWorkspaceId;
        private static string _expectedLoadPath = _elicitedPath;
        private static SyntheticLoadBehavior _loadBehavior;
        private static WorkspaceStartupTimeoutWitness? _startupWitness;
        private static CancellationOrderingWitness? _cancellationOrdering;
        private static TaskCompletionSource _loadStarted = NewLoadStartedSignal();

        public static int WorkspaceStatusDispatchCount =>
            Volatile.Read(ref _workspaceStatusDispatchCount);
        public static int WorkspaceLoadDispatchCount =>
            Volatile.Read(ref _workspaceLoadDispatchCount);

        public static void ResetWorkspaceStatusProbe(
            string? failureDetail,
            string expectedWorkspaceId = _syntheticWorkspaceId,
            string expectedLoadPath = _elicitedPath,
            SyntheticLoadBehavior loadBehavior = SyntheticLoadBehavior.Success,
            WorkspaceStartupTimeoutWitness? startupWitness = null,
            CancellationOrderingWitness? cancellationOrdering = null)
        {
            Volatile.Write(ref _workspaceStatusFailureDetail, failureDetail);
            Volatile.Write(ref _expectedWorkspaceId, expectedWorkspaceId);
            Volatile.Write(ref _expectedLoadPath, expectedLoadPath);
            _loadBehavior = loadBehavior;
            Volatile.Write(ref _startupWitness, startupWitness);
            Volatile.Write(ref _cancellationOrdering, cancellationOrdering);
            Volatile.Write(ref _loadStarted, NewLoadStartedSignal());
            Interlocked.Exchange(ref _workspaceStatusDispatchCount, 0);
            Interlocked.Exchange(ref _workspaceLoadDispatchCount, 0);
        }

        public static Task WaitForLoadStartAsync() => Volatile.Read(ref _loadStarted).Task;

        [McpServerTool(Name = _toolName)]
        public static async Task<string> Load(string path, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _workspaceLoadDispatchCount);
            var startup = Volatile.Read(ref _startupWitness);
            if (startup is null)
            {
                Volatile.Read(ref _loadStarted).TrySetResult();
            }
            if (!string.Equals(path, Volatile.Read(ref _expectedLoadPath), StringComparison.Ordinal))
            {
                throw new UnauthorizedAccessException("The requested path is outside the sanctioned roots.");
            }

            var behavior = _loadBehavior;
            if (behavior == SyntheticLoadBehavior.WaitForCancellation)
            {
                var ordering = Volatile.Read(ref _cancellationOrdering);
                var dispatchWitness = startup?.Dispatch ?? ordering?.Dispatch;
                using var guardCancellation = dispatchWitness is null
                    ? null
                    : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var wait = Task.Delay(Timeout.InfiniteTimeSpan, guardCancellation?.Token ?? cancellationToken);
                startup?.RecordProbeEntry(wait);
                if (dispatchWitness is not null)
                {
                    dispatchWitness.ProbeToken = cancellationToken;
                }

                try
                {
                    if (guardCancellation is not null && dispatchWitness is not null &&
                        await Task.WhenAny(wait, dispatchWitness.RedGuardRelease) != wait)
                    {
                        await guardCancellation.CancelAsync();
                    }

                    await wait;
                }
                catch (OperationCanceledException)
                {
                    if (ordering is not null && ordering.Dispatch.RawToken.IsCancellationRequested)
                    {
                        await ordering.RecordProbeCancellationAsync();
                    }

                    if (startup is not null && startup.Dispatch.RawToken.IsCancellationRequested)
                    {
                        await startup.RecordProbeCancellationAsync();
                    }

                    throw;
                }
                finally
                {
                    startup?.RecordProbeExit();
                }
            }

            if (behavior == SyntheticLoadBehavior.MissingWorkspaceId)
            {
                return JsonSerializer.Serialize(new { loadedPath = path });
            }

            return JsonSerializer.Serialize(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["workspaceId"] = _syntheticWorkspaceId,
                ["loadedPath"] = path,
            });
        }

        private static TaskCompletionSource NewLoadStartedSignal() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        [McpServerTool(Name = _workspaceStatusToolName)]
        public static async Task<string> Status(
            RequestContext<CallToolRequestParams> requestContext,
            string workspaceId,
            string? filePath = null,
            bool requestChoice = false,
            CancellationToken cancellationToken = default)
        {
            Assert.AreEqual(Volatile.Read(ref _expectedWorkspaceId), workspaceId,
                "The filter must preserve the request's intended workspace identity.");
            Interlocked.Increment(ref _workspaceStatusDispatchCount);
            var failureDetail = Volatile.Read(ref _workspaceStatusFailureDetail);
            if (failureDetail is not null)
            {
                throw new InvalidOperationException(failureDetail);
            }

            string? choice = null;
            if (requestChoice)
            {
                choice = await ElicitationChoicePrompt.TryElicitChoiceAsync(
                    requestContext,
                    "choice",
                    "Pick a probe",
                    "Choose the probe result.",
                    [("first", "First"), ("second", "Second")],
                    cancellationToken);
            }

            return JsonSerializer.Serialize(new { workspaceId, filePath, choice, state = "ready" });
        }
    }

    private sealed class FirstDispatchWitness(bool pausePublication, Task? completionGate = null)
    {
        private readonly TaskCompletionSource _publicationEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _allowPublication = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _admission = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _rawCancellation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseProbeForRedGuard = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _started;

        public string? RequestWireId { get; private set; }
        public string? CancellationWireId { get; private set; }
        public CancellationToken ProbeToken { get; set; }
        public string ServerCancellationDiagnostic { get; private set; } = "";

        public Task PublicationEntered => _publicationEntered.Task;
        public Task<bool> Admission => _admission.Task;
        public Task Completed => _completed.Task;
        public CancellationToken RawToken { get; private set; }
        public bool ExitedWithRawCancellation { get; private set; }
        public Task RedGuardRelease => _releaseProbeForRedGuard.Task;

        public McpMessageHandler ObserveIncoming(McpMessageHandler next) => async (context, token) =>
        {
            if (context.JsonRpcMessage is JsonRpcNotification { Method: "notifications/cancelled" } notification)
            {
                CancellationWireId = notification.Params?["requestId"]?.ToJsonString();
            }

            await next(context, token);
        };

        public async Task ReleaseProbeForRedGuardAsync()
        {
            // Collect transport and binder diagnostics before the test-only escape hatch is released.
            await Task.WhenAny(_rawCancellation.Task, Task.Delay(TimeSpan.FromSeconds(3)));
            ServerCancellationDiagnostic = $"Request id: {RequestWireId}. Cancellation id: {CancellationWireId}. " +
                $"Raw SDK token canceled: {RawToken.IsCancellationRequested}. " +
                $"Probe argument matches raw: {ProbeToken == RawToken}. Probe argument canceled: {ProbeToken.IsCancellationRequested}.";
            _releaseProbeForRedGuard.TrySetResult();
        }

        public void ReleasePublication() => _allowPublication.TrySetResult();

        public McpRequestHandler<CallToolRequestParams, CallToolResult> Wrap(
            McpRequestHandler<CallToolRequestParams, CallToolResult> dispatch) =>
            async (context, cancellationToken) =>
            {
                if (Interlocked.Exchange(ref _started, 1) != 0)
                {
                    return await dispatch(context, cancellationToken);
                }

                RawToken = cancellationToken;
                RequestWireId = ((JsonRpcRequest)context.JsonRpcMessage).Id.ToString();
                using var registration = cancellationToken.Register(() => _rawCancellation.TrySetResult());
                _publicationEntered.TrySetResult();
                try
                {
                    if (pausePublication)
                    {
                        await _allowPublication.Task;
                    }

                    _admission.TrySetResult(true);
                    return await dispatch(context, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    ExitedWithRawCancellation = true;
                    throw;
                }
                finally
                {
                    if (completionGate is not null)
                    {
                        await completionGate;
                    }

                    _completed.TrySetResult();
                }
            };
    }

    private sealed class CancellationOrderingWitness
    {
        private readonly TaskCompletionSource _allowAcknowledgment = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _probeObservedCancellation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly bool _holdDispatchCompletion;

        public CancellationOrderingWitness(bool holdDispatchCompletion)
        {
            _holdDispatchCompletion = holdDispatchCompletion;
            Dispatch = new FirstDispatchWitness(
                pausePublication: false,
                completionGate: holdDispatchCompletion ? _allowAcknowledgment.Task : null);
        }

        public FirstDispatchWitness Dispatch { get; }
        public Task ProbeObservedCancellation => _probeObservedCancellation.Task;
        public string ServerCancellationDiagnostic => Dispatch.ServerCancellationDiagnostic;
        public bool BoundaryReached { get; private set; }
        public bool CancellationSettledAtBoundary { get; private set; }

        public async Task RecordProbeCancellationAsync()
        {
            await _allowAcknowledgment.Task;
            _probeObservedCancellation.TrySetResult();
        }

        public void RecordBoundary()
        {
            BoundaryReached = true;
            CancellationSettledAtBoundary = Dispatch.Completed.IsCompletedSuccessfully &&
                (_holdDispatchCompletion ? Dispatch.ExitedWithRawCancellation : ProbeObservedCancellation.IsCompletedSuccessfully);
            _allowAcknowledgment.TrySetResult();
        }

        public async Task FinishObservationAsync()
        {
            _allowAcknowledgment.TrySetResult();
            if (Dispatch.PublicationEntered.IsCompleted)
            {
                if (!_holdDispatchCompletion)
                {
                    await Dispatch.ReleaseProbeForRedGuardAsync();
                }

                await Dispatch.Completed.WaitAsync(TimeSpan.FromSeconds(3));
            }
        }
    }

    private sealed class WorkspaceStartupTimeoutWitness(bool pausePublication = false, Exception? cleanupFault = null)
    {
        private readonly TaskCompletionSource<Task> _probeStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _probeExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _allowProbeCancellation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _probeObservedCancellation = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FirstDispatchWitness Dispatch { get; } = new(pausePublication);
        public Exception? CleanupFault => cleanupFault;
        public string ServerCancellationDiagnostic => Dispatch.ServerCancellationDiagnostic;
        public Task ActualEntry => pausePublication ? Dispatch.PublicationEntered : _probeStarted.Task;
        public Task? ProbeWait => _probeStarted.Task.IsCompletedSuccessfully ? _probeStarted.Task.Result : null;

        public TimeoutException? StartupFailure { get; private set; }
        public bool EnteredWithPendingCall { get; private set; }
        public bool LegacyReplyPendingAtCleanupEntry { get; private set; }
        public bool LegacyReplySettledAtDisposal { get; private set; }
        public bool OwnerCancelledAtDisposal { get; private set; }
        public bool CallSettledAtDisposal { get; private set; }
        public bool DispatchSettledAtDisposal { get; private set; }
        public bool ProbeSettledAtDisposal { get; private set; }
        public bool ProbeAcknowledgedRawCancellationAtDisposal { get; private set; }
        public bool DispatchAdmittedAfterDisposalSnapshot { get; private set; }
        public int LoadDispatchesAfterPublication { get; private set; }
        public int StatusDispatchesAfterSettlement { get; private set; }
        public bool ProbeReset { get; private set; }
        public bool RootDeleted { get; private set; }

        public void RecordProbeEntry(Task wait) => _probeStarted.TrySetResult(wait);
        public void RecordProbeExit() => _probeExited.TrySetResult();

        public async Task RecordProbeCancellationAsync()
        {
            if (cleanupFault is not null)
            {
                await _allowProbeCancellation.Task;
            }

            _probeObservedCancellation.TrySetResult();
        }

        public void RecordLegacyCleanupEntry(ControlledElicitation elicitation) =>
            LegacyReplyPendingAtCleanupEntry = !elicitation.Reply.IsCompleted;

        public void RecordProbeReset() =>
            ProbeReset = SyntheticWorkspaceLoadTools.WorkspaceLoadDispatchCount == 0 &&
                SyntheticWorkspaceLoadTools.WorkspaceStatusDispatchCount == 0;

        public void RecordRootDeletion(string root) => RootDeleted = !Directory.Exists(root);

        public async Task ObserveActualEntryAsync(Task actualEntry, Task call, Task? controlledWait = null)
        {
            await actualEntry.WaitAsync(TimeSpan.FromSeconds(10));
            var pending = controlledWait ?? ProbeWait;
            EnteredWithPendingCall = !call.IsCompleted &&
                (pausePublication || pending is { IsCompleted: false });
        }

        public void RecordStartupFailure(TimeoutException failure) => StartupFailure = failure;

        public async Task RecordBeforeDisposalAsync(
            CancellationToken ownerToken,
            Task call,
            ControlledElicitation? elicitation = null,
            CancellationTokenSource? guardOwner = null)
        {
            OwnerCancelledAtDisposal = ownerToken.IsCancellationRequested;
            CallSettledAtDisposal = call.IsCompleted;
            DispatchSettledAtDisposal = Dispatch.Completed.IsCompleted;
            ProbeSettledAtDisposal = _probeExited.Task.IsCompleted;
            ProbeAcknowledgedRawCancellationAtDisposal = _probeObservedCancellation.Task.IsCompleted;
            LegacyReplySettledAtDisposal = elicitation?.Reply.IsCompleted == true;

            // Release the observation hook only after recording the actual disposal boundary.
            Dispatch.ReleasePublication();
            try
            {
                if (pausePublication && Dispatch.PublicationEntered.IsCompleted)
                {
                    DispatchAdmittedAfterDisposalSnapshot = await Dispatch.Admission.WaitAsync(TimeSpan.FromSeconds(3));
                    if (DispatchAdmittedAfterDisposalSnapshot)
                    {
                        await _probeStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                    }

                    LoadDispatchesAfterPublication = SyntheticWorkspaceLoadTools.WorkspaceLoadDispatchCount;
                }
            }
            finally
            {
                // Red-only safety guard. It settles work stranded by the original cleanup.
                _allowProbeCancellation.TrySetResult();
                if (!OwnerCancelledAtDisposal)
                {
                    if (guardOwner is not null)
                    {
                        await CancelForRedGuardAsync(guardOwner);
                        await Dispatch.ReleaseProbeForRedGuardAsync();
                    }

                    await WaitForRedGuardAsync(call);
                    if (Dispatch.PublicationEntered.IsCompleted)
                    {
                        await Dispatch.Completed.WaitAsync(TimeSpan.FromSeconds(3));
                    }
                }

                StatusDispatchesAfterSettlement = SyntheticWorkspaceLoadTools.WorkspaceStatusDispatchCount;
            }
        }

        private async Task CancelForRedGuardAsync(CancellationTokenSource owner)
        {
            try
            {
                await owner.CancelAsync();
            }
            catch (AggregateException failure) when (cleanupFault is not null &&
                failure.Flatten().InnerExceptions.All(error => ReferenceEquals(error, cleanupFault)))
            {
                // The red guard fired the known callback after the scored boundary.
            }
        }

        private static async Task WaitForRedGuardAsync(Task task)
        {
            try
            {
                await task.WaitAsync(TimeSpan.FromSeconds(3));
            }
            catch (OperationCanceledException) when (task.IsCanceled)
            {
                // Cancellation of this exact call is expected after the red guard cancels its owner.
            }
        }
    }

    private enum SyntheticLoadBehavior
    {
        Success,
        MissingWorkspaceId,
        WaitForCancellation,
    }

    private static WorkspaceStatusDto WorkspaceStatus(string workspaceId) => new(
        WorkspaceId: workspaceId,
        LoadedPath: "C:/synthetic/loaded.slnx",
        WorkspaceVersion: 1,
        SnapshotToken: workspaceId + ":1",
        LoadedAtUtc: DateTimeOffset.UtcNow,
        ProjectCount: 1,
        DocumentCount: 1,
        Projects: Array.Empty<ProjectStatusDto>(),
        IsLoaded: true,
        IsStale: false,
        WorkspaceDiagnostics: Array.Empty<DiagnosticDto>());
}
