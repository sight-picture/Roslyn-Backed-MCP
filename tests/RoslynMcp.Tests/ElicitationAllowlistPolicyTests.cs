using RoslynMcp.Host.Stdio.Middleware;

namespace RoslynMcp.Tests;

/// <summary>
/// Coverage for <see cref="ElicitationAllowlistPolicy"/> — the elicitation-allowlist policy layer
/// extracted from <see cref="StructuredCallToolFilter"/> in the
/// <c>structuredcalltoolfilter-god-class-decompose</c> initiative. These assertions exercise the
/// policy members directly. Production filtering and coordination consume this policy rather
/// than retaining test-only forwarding APIs; the live filter/coordinator suites pin those
/// behavioral paths independently.
/// </summary>
[TestClass]
public sealed class ElicitationAllowlistPolicyTests
{
    [TestMethod]
    [DataRow("workspace_load", "path", true)]
    [DataRow("workspace_status", "workspaceId", true)]
    [DataRow("compile_check", "workspaceId", true)]
    [DataRow("apply_text_edit", "workspaceId", false)]
    [DataRow("workspace_load", "token", false)]
    [DataRow("workspace_load", "verbose", false)]
    [DataRow("unknown_tool", "workspaceId", false)]
    public void ElicitationContract_CanonicalPolicy_ReturnsExpectedDecision(
        string toolName,
        string parameterName,
        bool expected)
    {
        Assert.AreEqual(
            expected,
            ElicitationAllowlistPolicy.IsElicitationAllowedFor(toolName, parameterName),
            "The canonical policy returned an unexpected decision.");
    }

    // ── IsSensitiveFieldName ──────────────────────────────────────────────────

    [TestMethod]
    public void IsSensitiveFieldName_FlagsCommonCredentialPatterns()
    {
        Assert.IsTrue(ElicitationAllowlistPolicy.IsSensitiveFieldName("password"));
        Assert.IsTrue(ElicitationAllowlistPolicy.IsSensitiveFieldName("Password"));
        Assert.IsTrue(ElicitationAllowlistPolicy.IsSensitiveFieldName("passwordHash"));
        Assert.IsTrue(ElicitationAllowlistPolicy.IsSensitiveFieldName("secret"));
        Assert.IsTrue(ElicitationAllowlistPolicy.IsSensitiveFieldName("clientSecret"));
        Assert.IsTrue(ElicitationAllowlistPolicy.IsSensitiveFieldName("credential"));
        Assert.IsTrue(ElicitationAllowlistPolicy.IsSensitiveFieldName("credentials"));
        Assert.IsTrue(ElicitationAllowlistPolicy.IsSensitiveFieldName("token"));
        Assert.IsTrue(ElicitationAllowlistPolicy.IsSensitiveFieldName("authToken"));
        Assert.IsTrue(ElicitationAllowlistPolicy.IsSensitiveFieldName("apiKey"));
        Assert.IsTrue(ElicitationAllowlistPolicy.IsSensitiveFieldName("api_key"));
        Assert.IsTrue(ElicitationAllowlistPolicy.IsSensitiveFieldName("api-key"));
        Assert.IsTrue(ElicitationAllowlistPolicy.IsSensitiveFieldName("ApiKey"));
        Assert.IsTrue(ElicitationAllowlistPolicy.IsSensitiveFieldName("auth"));
        Assert.IsTrue(ElicitationAllowlistPolicy.IsSensitiveFieldName("Authorization"));
        Assert.IsTrue(ElicitationAllowlistPolicy.IsSensitiveFieldName("private_key"));
        Assert.IsTrue(ElicitationAllowlistPolicy.IsSensitiveFieldName("privateKey"));
        Assert.IsTrue(ElicitationAllowlistPolicy.IsSensitiveFieldName("private-key"));
    }

    [TestMethod]
    public void IsSensitiveFieldName_DoesNotFlagBenignNames()
    {
        Assert.IsFalse(ElicitationAllowlistPolicy.IsSensitiveFieldName("path"));
        Assert.IsFalse(ElicitationAllowlistPolicy.IsSensitiveFieldName("workspaceId"));
        Assert.IsFalse(ElicitationAllowlistPolicy.IsSensitiveFieldName("filePath"));
        Assert.IsFalse(ElicitationAllowlistPolicy.IsSensitiveFieldName("query"));
        Assert.IsFalse(ElicitationAllowlistPolicy.IsSensitiveFieldName("verbose"));
        Assert.IsFalse(ElicitationAllowlistPolicy.IsSensitiveFieldName(""),
            "Empty string is not a sensitive name — it just isn't a name at all.");
        Assert.IsFalse(ElicitationAllowlistPolicy.IsSensitiveFieldName(null),
            "Null is not a sensitive name — it just isn't a name at all.");
    }

    // ── IsElicitationAllowedFor ───────────────────────────────────────────────

    [TestMethod]
    public void IsElicitationAllowedFor_WorkspaceLoadPath_ReturnsTrue()
    {
        Assert.IsTrue(ElicitationAllowlistPolicy.IsElicitationAllowedFor("workspace_load", "path"),
            "workspace_load.path must stay on the strict elicitation allowlist.");
    }

    [TestMethod]
    public void IsElicitationAllowedFor_RequiredWorkspaceId_ReturnsTrue()
    {
        Assert.IsFalse(ElicitationAllowlistPolicy.IsSensitiveFieldName("workspaceId"),
            "Security review: workspaceId is a freshly minted opaque session identifier, not a credential.");
        Assert.IsTrue(ElicitationAllowlistPolicy.IsElicitationAllowedFor("workspace_status", "workspaceId"));
        Assert.IsTrue(ElicitationAllowlistPolicy.IsElicitationAllowedFor("compile_check", "workspaceId"));
    }

    [TestMethod]
    public void IsElicitationAllowedFor_WriteOrDestructiveWorkspaceId_ReturnsFalse()
    {
        Assert.IsFalse(ElicitationAllowlistPolicy.IsElicitationAllowedFor("apply_text_edit", "workspaceId"),
            "Missing workspaceId recovery must not auto-load-and-retry direct edit tools.");
        Assert.IsFalse(ElicitationAllowlistPolicy.IsElicitationAllowedFor("revert_last_apply", "workspaceId"),
            "Missing workspaceId recovery must not auto-load-and-retry destructive undo tools.");
        Assert.IsFalse(ElicitationAllowlistPolicy.IsElicitationAllowedFor("workspace_close", "workspaceId"),
            "Missing workspaceId recovery must not auto-load-and-retry destructive workspace lifecycle tools.");
    }

    [TestMethod]
    public void IsElicitationAllowedFor_RandomToolOrParam_ReturnsFalse()
    {
        Assert.IsFalse(ElicitationAllowlistPolicy.IsElicitationAllowedFor("workspace_load", "verbose"));
        Assert.IsFalse(ElicitationAllowlistPolicy.IsElicitationAllowedFor("symbol_search", "query"));
        Assert.IsFalse(ElicitationAllowlistPolicy.IsElicitationAllowedFor("unknown_tool", "workspaceId"));
    }

    [TestMethod]
    public void IsElicitationAllowedFor_RefusesSensitiveFields()
    {
        // Even if a sensitive name were on the allowlist, IsElicitationAllowedFor MUST refuse it.
        // MCP spec § Elicitation security: "Servers MUST NOT request sensitive information".
        Assert.IsFalse(ElicitationAllowlistPolicy.IsElicitationAllowedFor("workspace_load", "password"));
        Assert.IsFalse(ElicitationAllowlistPolicy.IsElicitationAllowedFor("workspace_load", "token"));
        Assert.IsFalse(ElicitationAllowlistPolicy.IsElicitationAllowedFor("workspace_load", "apiKey"));
        Assert.IsFalse(ElicitationAllowlistPolicy.IsElicitationAllowedFor("workspace_load", "secret"));
        Assert.IsFalse(ElicitationAllowlistPolicy.IsElicitationAllowedFor("workspace_load", "credential"));
        Assert.IsFalse(ElicitationAllowlistPolicy.IsElicitationAllowedFor("workspace_load", "Authorization"));
    }

    [TestMethod]
    public void IsElicitationAllowedFor_NullOrEmpty_ReturnsFalse()
    {
        Assert.IsFalse(ElicitationAllowlistPolicy.IsElicitationAllowedFor(null, "path"));
        Assert.IsFalse(ElicitationAllowlistPolicy.IsElicitationAllowedFor("workspace_load", null));
        Assert.IsFalse(ElicitationAllowlistPolicy.IsElicitationAllowedFor("", "path"));
        Assert.IsFalse(ElicitationAllowlistPolicy.IsElicitationAllowedFor("workspace_load", ""));
        Assert.IsFalse(ElicitationAllowlistPolicy.IsElicitationAllowedFor(null, null));
    }

    // ── IsWorkspaceIdEligible ─────────────────────────────────────────────────

    [TestMethod]
    public void IsWorkspaceIdEligible_OptionalWorkspaceIdReadOnlyTool_ReturnsTrue()
    {
        // Eligibility is decoupled from the Required flag, so read-only tools that flipped
        // workspaceId to Required:false keep live auto-resolution and path elicitation recovery.
        Assert.IsTrue(ElicitationAllowlistPolicy.IsWorkspaceIdEligible("go_to_definition"),
            "Eligibility must stay true for go_to_definition after workspaceId flipped to optional.");
        Assert.IsTrue(ElicitationAllowlistPolicy.IsWorkspaceIdEligible("find_references"));
        Assert.IsTrue(ElicitationAllowlistPolicy.IsWorkspaceIdEligible("document_symbols"));
    }

    [TestMethod]
    public void IsElicitationAllowedFor_NonWorkspaceIdParam_OnEligibleTool_ReturnsFalse()
    {
        Assert.IsFalse(ElicitationAllowlistPolicy.IsElicitationAllowedFor("go_to_definition", "path"),
            "Only the workspaceId parameter is eligible for the workspaceId recovery gate.");
        Assert.IsFalse(ElicitationAllowlistPolicy.IsElicitationAllowedFor("find_references", "query"));
    }

    [TestMethod]
    public void IsWorkspaceIdEligible_DestructiveTool_ReturnsFalse()
    {
        Assert.IsFalse(ElicitationAllowlistPolicy.IsWorkspaceIdEligible("apply_text_edit"),
            "Destructive edit tools must not have workspaceId auto-resolved or recovered.");
    }

    [TestMethod]
    public void IsWorkspaceIdEligible_NullOrEmpty_ReturnsFalse()
    {
        Assert.IsFalse(ElicitationAllowlistPolicy.IsWorkspaceIdEligible(null));
        Assert.IsFalse(ElicitationAllowlistPolicy.IsWorkspaceIdEligible(""));
    }
}
