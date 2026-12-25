using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Contracts;

namespace RoslynMcp.Tests;

[TestClass]
public sealed class ChangeSignatureRetainedBindingsTests : ChangeSignatureTestBase
{
    /// <summary>Guards against a compile-clean edit that silently moves a reference to another symbol.</summary>
    [TestMethod]
    [DataRow("remove", "public class Target { private int value = 1; public int Read(int value) => value; }")]
    [DataRow("add", "public class Target { private int value = 1; public int Read() => value; }")]
    public async Task ChangeSignaturePreview_NameRebinding_IsRefused(string op, string declaration)
    {
        var request = op == "remove"
            ? new ChangeSignatureRequest(op, Name: "value")
            : new ChangeSignatureRequest(op, Name: "value", ParameterType: "int", DefaultValue: "2");

        var message = await RefusalAsync("namespace SampleLib;\n" + declaration, declaration, "Read", request);

        StringAssert.Contains(message, "reference to 'value'");
    }

    /// <summary>
    /// Guards against a compile-clean edit that silently changes what a deconstruction assigns: another
    /// Deconstruct takes over (a required parameter is added or removed) or the same one assigns its
    /// values in a new order (reorder).
    /// </summary>
    [TestMethod]
    [DataRow("add", "var (first, second) = new Target(); return first + second;")]
    [DataRow("add", "foreach (var (first, second) in new[] { new Target() }) return first + second; return 0;")]
    [DataRow("add", "return new Target() is (1, var second) ? second : 0;")]
    [DataRow("remove", "var (first, second) = new Target(); return first + second;")]
    [DataRow("reorder", "var (_, (first, second)) = (0, new Target()); return first - second;")]
    [DataRow("add", "return new Target() is var (first, second) ? first + second : 0;")]
    [DataRow("add", "switch (new Target()) { case var (first, second): return first + second; }")]
    [DataRow("add", "return new Target() switch { var (first, second) => first + second };")]
    [DataRow("add", "return (0, new Target()) is var (_, (first, second)) ? first + second : 0;")]
    [DataRow("remove", "return new Target() is var (first, second) ? first + second : 0;")]
    [DataRow("reorder", "return new Target() is var (first, second) ? first - second : 0;")]
    public async Task ChangeSignaturePreview_DeconstructRebinding_IsRefused(string op, string body)
    {
        // For remove, the extra required parameter keeps the instance method out of deconstruction until it is gone.
        var declaration = "public class Target { public void Deconstruct(out int a, out int b"
            + (op == "remove" ? ", int extra" : "") + ") { a = 1; b = 2; } }";
        var source = "namespace SampleLib;\n" + declaration
            + "\npublic static class Extensions { public static void Deconstruct(this Target target, out int a, out int b) { a = 3; b = 4; } }"
            + "\npublic static class Reader { public static int Read() { " + body + " } }";
        var request = op switch
        {
            "add" => new ChangeSignatureRequest(op, Name: "extra", ParameterType: "int"),
            "remove" => new ChangeSignatureRequest(op, Name: "extra"),
            _ => new ChangeSignatureRequest(op, NewOrder: "b,a"),
        };

        var message = await RefusalAsync(source, declaration, "Deconstruct", request);

        StringAssert.Contains(message, "deconstruction or positional pattern");
    }

    /// <summary>
    /// Guards the other direction: names inside the removed parameter (its type and default, spelled
    /// like the parameter itself) disappear with it and must not count as rebound references.
    /// </summary>
    [TestMethod]
    public async Task ChangeSignaturePreview_RemoveParameterNamedLikeItsType_Succeeds()
    {
        const string source = "namespace SampleLib;\npublic enum Status { Active }\n"
            + "public static class SignatureProof { private static int M(int keep, Status Status = Status.Active) => keep; "
            + "public static int Run() => M(7); }";

        await AssertSignatureProofAsync(source, new ChangeSignatureRequest("remove", Name: "Status"),
            line: 3, column: source.Split('\n')[2].IndexOf("M(int", StringComparison.Ordinal) + 1,
            expected: "7", expectedCalls: null);
    }

    private async Task<string> RefusalAsync(string source, string declaration, string method, ChangeSignatureRequest request)
    {
        await using var workspace = CreateSingleProjectWorkspace();
        var path = workspace.GetPath("SampleLib", "SignatureProof.cs");
        await File.WriteAllTextAsync(path, source);
        await workspace.LoadAsync(CancellationToken.None);
        var locator = SymbolLocator.BySource(path, 2, declaration.IndexOf(method + "(", StringComparison.Ordinal) + 1);

        var refusal = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() =>
            ChangeSignature.PreviewChangeSignatureAsync(workspace.WorkspaceId, locator, request, CancellationToken.None));

        return refusal.Message;
    }
}
