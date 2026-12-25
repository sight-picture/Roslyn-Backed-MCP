using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Contracts;

namespace RoslynMcp.Tests;

[TestClass]
public sealed class ChangeSignatureRecordsTests : ChangeSignatureTestBase
{
    /// <summary>
    /// Guards positional-record add/remove against being refused again or leaving a construction site
    /// (positional, target-typed, named, derived base call) behind.
    /// </summary>
    [TestMethod]
    [DataRow("record", "add", "1234569|245896")]
    [DataRow("record", "remove", "2459|245896")]
    [DataRow("record struct", "add", "1234569|24589")]
    [DataRow("record struct", "remove", "2459|24589")]
    public async Task ChangeSignaturePreview_Record_RewritesConstructions(string kind, string op, string expected)
    {
        var derived = kind == "record";
        var source = "namespace SampleLib;\n"
            + $"public {kind} Target(int First, int Second);\n"
            + (derived ? "public record Derived() : Target(1, 6), IShape; public interface IShape { void M() { } void M<T>() { } int Explicit => 1; }\n" : "")
            + "public static class SignatureProof { private static string trace = \"\"; "
            + "public static int Trace(int x) { trace += x; return x; } "
            + "public static string Run() { var a = new Target(Trace(1), Trace(2)); Target b = new(Trace(3), Trace(4)); "
            + "var c = new Target(Second: Trace(5), First: Trace(6)); var d = c with { Second = 8 }; "
            + "var e = new Target(a.First, Trace(9)); "
            + "if (a == b || !a.Equals(a) || a != a || a.GetHashCode() != a.GetHashCode() || a.ToString()!.Length == 0) return \"synthesized\"; "
            + "return trace + \"|\" + a.Second + b.Second + c.Second + d.Second + e.Second"
            + (derived ? " + new Derived().Second" : "") + "; } }";
        var request = op == "add"
            ? new ChangeSignatureRequest("add", Name: "Third", ParameterType: "int", DefaultValue: "0")
            : new ChangeSignatureRequest("remove", Name: "First");

        await AssertSignatureProofAsync(source, request, 2, Column(source, 2, "Target"), expected, derived ? 5 : 4);
    }

    /// <summary>
    /// Guards the edges of record removal: the last parameter, a caret on the parameter itself, and a
    /// parameter spelled like its own type.
    /// </summary>
    [TestMethod]
    [DataRow("record", "int Removed", "Trace(1)", "Removed", "")]
    [DataRow("record struct", "int Removed", "Trace(1)", "Removed", "")]
    [DataRow("record", "int Removed, int Keep", "Trace(1), Trace(2)", "Removed", "2")]
    [DataRow("record", "Status Status, int Keep", "Status.Active, Trace(2)", "Status Status", "2")]
    public async Task ChangeSignaturePreview_Record_RemovesAtCaret(
        string kind, string parameters, string arguments, string caret, string expected)
    {
        var source = "namespace SampleLib;\npublic enum Status { Active }\n"
            + $"public {kind} Target({parameters});\n"
            + "public static class SignatureProof { private static string trace = \"\"; "
            + "public static int Trace(int x) { trace += x; return x; } "
            + "public static string Run() { _ = new Target(" + arguments + "); return trace; } }";
        // The last occurrence puts the caret on the parameter name when the caret text repeats the type.
        var column = Column(source, 3, caret) + (caret == "Status Status" ? "Status ".Length : 0);

        await AssertSignatureProofAsync(source, new ChangeSignatureRequest("remove"), 3, column, expected, 1);
    }

    /// <summary>
    /// Guards a record struct gaining its first parameter: the positional property must exist, runtime
    /// zero construction must still run initializers, and a runtime attribute stays on that constructor.
    /// </summary>
    [TestMethod]
    public async Task ChangeSignaturePreview_RecordStructAddToZero_KeepsPropertyAndInitialization()
    {
        const string source = "namespace SampleLib;\n"
            + "[method: Marker, System.Obsolete(\"contract\")] public record struct Target() { public int Initialized = 5; public Target(string text) : this() { } }\n"
            + "[System.AttributeUsage(System.AttributeTargets.Constructor)] public sealed class MarkerAttribute : System.Attribute { }\n"
            + "public static class SignatureProof { private static bool Marked(params System.Type[] types) => "
            + "typeof(Target).GetConstructor(types)?.IsDefined(typeof(MarkerAttribute), false) ?? false; "
            + "public static string Run() => string.Join('|', new Target().Initialized, new Target(\"x\").Initialized, "
            + "System.Activator.CreateInstance<Target>().Initialized, default(Target).Initialized, "
            + "typeof(Target).GetProperty(\"Value\") is not null, Marked(), Marked(typeof(int))); }";

        await AssertSignatureProofAsync(source,
            new ChangeSignatureRequest("add", Name: "Value", ParameterType: "int", DefaultValue: "3"),
            2, Column(source, 2, "Target"), "5|5|5|0|True|True|False", expectedCalls: null);
    }

    /// <summary>
    /// Guards against a preview that breaks, or silently redirects, a use of a member the record
    /// synthesizes from its parameters.
    /// </summary>
    [TestMethod]
    [DataRow("record", "remove", "return new Target(1, 2).First;", "positional property 'First'")]
    [DataRow("record struct", "remove", "return new Target(1, 2).First;", "positional property 'First'")]
    [DataRow("record", "remove", "return (new Target(1, 2) with { First = 3 }).Second;", "positional property 'First'")]
    [DataRow("record", "remove", "return new Target(1, 2) is { First: 1 } ? 1 : 0;", "positional property 'First'")]
    [DataRow("record", "remove", "var (a, b) = new Target(1, 2); return a + b;", "Deconstruct")]
    [DataRow("record", "add", "var (a, b) = new Target(1, 2); return a + b;", "Deconstruct")]
    [DataRow("record", "add", "foreach (var (a, b) in new[] { new Target(1, 2) }) return a + b; return 0;", "Deconstruct")]
    [DataRow("record", "add", "return new Target(1, 2) is (1, 2) ? 1 : 0;", "Deconstruct")]
    [DataRow("record", "remove-to-extension", "var (a, b) = new Target(1, 2); return a + b;", "Deconstruct")]
    public async Task ChangeSignaturePreview_RecordSynthesizedMemberUse_IsRefused(
        string kind, string op, string body, string consequence)
    {
        var extension = op == "remove-to-extension"
            ? "public static class Extensions { public static void Deconstruct(this Target t, out int a, out int b, out int c) { a = b = c = 0; } }\n"
            : "";
        var source = "namespace SampleLib;\n"
            + $"public {kind} Target(int First, int Second);\n" + extension
            + "public static class Reader { public static int Read() { " + body + " } }";
        var request = op == "add"
            ? new ChangeSignatureRequest("add", Name: "Third", ParameterType: "int", DefaultValue: "0")
            : new ChangeSignatureRequest("remove", Name: "First");
        if (op == "remove-to-extension")
        {
            // Three parameters and a three-way deconstruction, so removal leaves only the extension.
            source = source.Replace("int First, int Second)", "int First, int Second, int Third)", StringComparison.Ordinal)
                .Replace("var (a, b) = new Target(1, 2)", "var (a, b, c) = new Target(1, 2, 3)", StringComparison.Ordinal);
            request = new ChangeSignatureRequest("remove", Name: "Third");
        }

        var message = await RefusalAsync(source, request);

        StringAssert.Contains(message, consequence);
    }

    /// <summary>
    /// Guards a derived record's own positional value: adding the same name to its base would stop the
    /// derived record synthesizing the property and drop the value.
    /// </summary>
    [TestMethod]
    [DataRow("B", "B")]
    [DataRow("@event", "event")]
    public async Task ChangeSignaturePreview_RecordAddHidingDerivedPositionalProperty_IsRefused(string name, string property)
    {
        var source = "namespace SampleLib;\npublic record Target(int A);\n"
            + "public record Middle(int A) : Target(A);\npublic record Derived(int A, int " + name + ") : Middle(A);";

        var message = await RefusalAsync(source,
            new ChangeSignatureRequest("add", Name: name, ParameterType: "int", DefaultValue: "0"));

        StringAssert.Contains(message, "'Derived." + property + "'");
    }

    /// <summary>Guards warnings that claim a property change only when the record synthesizes that property.</summary>
    [TestMethod]
    [DataRow("public record Target(int A);", "add", "positional property 'B' is added")]
    [DataRow("public record Target(int A, int B);", "remove", "positional property 'B' is removed")]
    [DataRow("public record Target(int A) { public int B => 1; }", "add", "value passed for 'B' is discarded")]
    [DataRow("public record Target(int A) : Parent; public record Parent { public int B { get; init; } }", "add",
        "value passed for 'B' is discarded")]
    [DataRow("public record Target(int A, int B) { public int B { get; init; } = 1; }", "remove",
        "declared member 'B' remains")]
    [DataRow("public record Target(int A); public record Derived(int A, int B) : Target(A) { public int B { get; init; } = B; }",
        "add", "positional property 'B' is added")]
    public async Task ChangeSignaturePreview_Record_WarnsWhatTheEditChanges(string declaration, string op, string expected)
    {
        await using var workspace = CreateSingleProjectWorkspace();
        var path = workspace.GetPath("SampleLib", "SignatureProof.cs");
        var source = "namespace SampleLib;\n" + declaration;
        await File.WriteAllTextAsync(path, source);
        await workspace.LoadAsync(CancellationToken.None);
        var request = op == "add"
            ? new ChangeSignatureRequest("add", Name: "B", ParameterType: "int", DefaultValue: "0")
            : new ChangeSignatureRequest("remove", Name: "B");

        var preview = await ChangeSignature.PreviewChangeSignatureAsync(workspace.WorkspaceId,
            SymbolLocator.BySource(path, 2, Column(source, 2, "Target")), request, CancellationToken.None);

        var warnings = string.Join("\n", preview.Warnings ?? []);
        StringAssert.Contains(warnings, expected);
        StringAssert.Contains(warnings, "Deconstruct");
    }

    /// <summary>
    /// Guards edits that compile cleanly but hand a use of the changed property set to another member:
    /// an interface implementation, a derived record, a late-bound read, or a Length-based index.
    /// </summary>
    [TestMethod]
    [DataRow("public record Target(int Id, int K) : IHas;|public interface IHas { int Id => -1; }", "remove", "Id",
        "IHas.Id'")]
    [DataRow("public record Target(int K) : IHas;|public interface IHas { int Id => -1; }", "add", "Id",
        "IHas.Id'")]
    [DataRow("public record struct Target(int Id, int K) : IHas;|public interface IHas { int Id => -1; }", "remove", "Id",
        "IHas.Id'")]
    [DataRow("public record Target(int K);|public record Derived(int Id) : Target(0), IHas; public interface IHas { int Id => -1; }",
        "add", "Id", "'Derived.Id'")]
    [DataRow("public record Target(int Id, int K);|public record Derived(int Id) : Target(Id * 2, 0);", "remove", "Id",
        "'Derived.Id'")]
    [DataRow("public record Target(int Id, int K);|public record Derived(int Id) : Target(0, 0);", "remove", "Id",
        "'Derived.Id'")]
    [DataRow("public record Target(int Id, int K);|public static class Reader { public static object Read() { dynamic d = new Target(1, 2); return d.Id; } }",
        "remove", "Id", "dynamic")]
    [DataRow("public record Target(int Id, int K);|public static class Reader { public static object? Read() { dynamic? d = new Target(1, 2); return d?.Id; } }",
        "remove", "Id", "dynamic")]
    [DataRow("public record Target(int Count) { public int this[int i] => i; }|public static class Reader { public static int Read() => new Target(3)[^1]; }",
        "add", "Length", "Length/Count")]
    [DataRow("public record Target(int Count) { public int this[int i] => i; }|public static class Reader { public static bool Read() => new Target(3) is [.., 2]; }",
        "add", "Length", "Length/Count")]
    [DataRow("public record Target(int Count) { public int this[int i] => i; }|public static class Reader { public static int? Read(Target? t) => t?[^1]; }",
        "add", "Length", "Length/Count")]
    [DataRow("public record Target(int Count) { public int this[int i] { get => i; set { } } }|public static class Reader { public static Target Read() => new Target(3) { [^1] = 3 }; }",
        "add", "Length", "Length/Count")]
    [DataRow("public record Target(string Id, int K);|public record Derived(string Id, int K) : Target(Id, K);", "remove", "Id",
        "'Derived.Id'")]
    [DataRow("public record Target(string Id, int K);|public record Derived(string Id, int K) : Target(Id, K) { protected Derived(Derived other) : base(other) { } }",
        "remove", "Id", "'Derived.Id'")]
    [DataRow("public record Target(string Id, int K) { public Target(string Id, bool f) : this(\"const\", 0) { } }|public record Derived(string Id) : Target(Id, true);",
        "remove", "Id", "'Derived.Id'")]
    [DataRow("public record Target(int Id, int K);|public record Middle(int Label) : Target(Label, 0); public record Derived(int Id) : Middle(0);",
        "remove", "Id", "'Derived.Id'")]
    [DataRow("public record Target(int A) { public int N() => Outer.Count; } }|",
        "add", "Count", "reference to 'Count'")]
    public async Task ChangeSignaturePreview_RecordSilentTakeover_IsRefused(
        string declarations, string op, string name, string consequence)
    {
        var lines = declarations.Split('|');
        var source = "namespace SampleLib;\n" + lines[0] + "\n" + lines[1];
        if (name == "Count")
            source = "namespace SampleLib;\npublic static class Outer { public static int Count => 3; "
                + "public record Target(int A) { public int N() => Count; } }";
        var request = op == "add"
            ? new ChangeSignatureRequest("add", Name: name, ParameterType: "int", DefaultValue: "0")
            : new ChangeSignatureRequest("remove", Name: name);

        var message = await RefusalAsync(source, request);

        StringAssert.Contains(message, consequence);
        if (op == "add")
            Assert.IsFalse(message.Contains("removes or replaces", StringComparison.Ordinal), message);
    }

    /// <summary>Guards against refusing a dynamic read of a property the record declares itself.</summary>
    [TestMethod]
    public async Task ChangeSignaturePreview_RecordRemoveKeepingDeclaredProperty_AllowsDynamicRead()
    {
        const string source = "namespace SampleLib;\npublic record Target(string Id, int K) { public string Id { get; } = \"own\"; }\n"
            + "public static class SignatureProof { public static string Run() { return ((dynamic)new Target(\"x\", 1)).Id; } }";

        await AssertSignatureProofAsync(source, new ChangeSignatureRequest("remove", Name: "Id"),
            2, Column(source, 2, "Target"), "own", expectedCalls: null);
    }

    /// <summary>Guards removing a parameter whose attributes leave with it: their bindings are not retained calls.</summary>
    [TestMethod]
    [DataRow("public record Target([property: System.ComponentModel.Description(\"d\")] int Removed, int Keep);",
        "new Target(1, 2).Keep")]
    [DataRow("public static class Target { public static int M([System.ComponentModel.Description(\"d\")] int Removed, int Keep) => Keep; }",
        "Target.M(1, 2)")]
    public async Task ChangeSignaturePreview_RemoveAttributedParameter_Succeeds(string declaration, string call)
    {
        var source = "namespace SampleLib;\n" + declaration
            + "\npublic static class SignatureProof { public static int Run() => " + call + "; }";

        await AssertSignatureProofAsync(source, new ChangeSignatureRequest("remove", Name: "Removed"),
            2, Column(source, 2, "Removed"), "2", 1);
    }

    /// <summary>Guards the generated zero constructor against adding a nullability warning of its own.</summary>
    [TestMethod]
    [DataRow("", "string", "\"z\"")]
    [DataRow("<T>", "T", "default!")]
    public async Task ChangeSignaturePreview_RecordStructAddToZero_ReferenceTypeAddsNoWarning(
        string typeParameters, string type, string value)
    {
        var source = "namespace SampleLib;\n#nullable enable\npublic record struct Target" + typeParameters + "();";

        var (preview, _) = await PreviewTextAsync(source, 3,
            new ChangeSignatureRequest("add", Name: "Value", ParameterType: type, DefaultValue: value));

        var warnings = string.Join("\n", preview.Warnings ?? []);
        Assert.IsFalse(warnings.Contains("CS8", StringComparison.Ordinal), warnings);
    }

    /// <summary>Guards a type's XML documentation against moving to a generated constructor.</summary>
    [TestMethod]
    [DataRow("record struct", "int A", "remove", "System.Obsolete(\"c\")")]
    [DataRow("struct", "int A", "remove", "System.Obsolete(\"c\")")]
    [DataRow("record struct", "", "add", "System.Obsolete(\"c\")")]
    [DataRow("record struct", "", "add", "System.ComponentModel.Description(\"runtime\")")]
    [DataRow("struct", "", "add", "System.Obsolete(\"c\")")]
    public async Task ChangeSignaturePreview_PrimaryStructRewrite_KeepsDocumentationOnType(
        string kind, string parameters, string op, string attribute)
    {
        var source = "namespace SampleLib;\n/// <summary>KEEPDOC</summary>\n[method: " + attribute + "]\n// KEEPNOTE\n"
            + $"public {kind} Target({parameters}) {{ }}";
        var request = op == "add"
            ? new ChangeSignatureRequest("add", Name: "A", ParameterType: "int", DefaultValue: "0")
            : new ChangeSignatureRequest("remove", Name: "A");

        var (_, text) = await PreviewTextAsync(source, 5, request);

        var type = CSharpSyntaxTree.ParseText(text).GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>()
            .Single(declaration => declaration.Identifier.ValueText == "Target");
        StringAssert.Contains(type.GetLeadingTrivia().ToFullString(), "KEEPDOC", text);
        Assert.AreEqual(1, text.Split("KEEPDOC", StringSplitOptions.None).Length - 1, text);
        Assert.AreEqual(1, text.Split("KEEPNOTE", StringSplitOptions.None).Length - 1, text);
    }

    private async Task<(RefactoringPreviewDto Preview, string Text)> PreviewTextAsync(
        string source, int line, ChangeSignatureRequest request)
    {
        await using var workspace = CreateSingleProjectWorkspace();
        var path = workspace.GetPath("SampleLib", "SignatureProof.cs");
        await File.WriteAllTextAsync(path, source);
        await workspace.LoadAsync(CancellationToken.None);
        var preview = await ChangeSignature.PreviewChangeSignatureAsync(workspace.WorkspaceId,
            SymbolLocator.BySource(path, line, Column(source, line, "Target")), request, CancellationToken.None);
        var document = Services.PreviewStore.Retrieve(preview.PreviewToken)!.Value.ModifiedSolution.Projects
            .Single(p => p.Name == "SampleLib").Documents.Single(d => d.FilePath == path);
        return (preview, (await document.GetTextAsync()).ToString());
    }

    private static int Column(string source, int line, string text) =>
        source.Split('\n')[line - 1].IndexOf(text, StringComparison.Ordinal) + 1;

    private async Task<string> RefusalAsync(string source, ChangeSignatureRequest request)
    {
        await using var workspace = CreateSingleProjectWorkspace();
        var path = workspace.GetPath("SampleLib", "SignatureProof.cs");
        await File.WriteAllTextAsync(path, source);
        await workspace.LoadAsync(CancellationToken.None);

        var refusal = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() =>
            ChangeSignature.PreviewChangeSignatureAsync(workspace.WorkspaceId,
                SymbolLocator.BySource(path, 2, Column(source, 2, "Target")), request, CancellationToken.None));

        return refusal.Message;
    }
}
