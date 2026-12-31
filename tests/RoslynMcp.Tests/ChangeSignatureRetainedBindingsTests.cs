using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Contracts;

namespace RoslynMcp.Tests;

[TestClass]
public sealed class ChangeSignatureRetainedBindingsTests : ChangeSignatureTestBase
{
    /// <summary>Guards against a compile-clean edit that silently moves a reference to another symbol.</summary>
    [TestMethod]
    [DataRow("remove", "public class Target { private int value = 1; public int /*M*/Read(int value) => value; }")]
    [DataRow("add", "public class Target { private int value = 1; public int /*M*/Read() => value; }")]
    public async Task ChangeSignaturePreview_NameRebinding_IsRefused(string op, string declaration)
    {
        var request = op == "remove"
            ? new ChangeSignatureRequest(op, Name: "value")
            : new ChangeSignatureRequest(op, Name: "value", ParameterType: "int", DefaultValue: "2");

        var message = await RefusalAsync("namespace SampleLib;\n" + declaration, request);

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
        var declaration = "public class Target { public void /*M*/Deconstruct(out int a, out int b"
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

        var message = await RefusalAsync(source, request);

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

    /// <summary>
    /// Guards against a compile-clean edit that changes which method the compiler calls on its own, or what it
    /// passes to it. Each row is one construct the check learns from the compiler, so a compiler that stops
    /// reporting one turns its row red.
    /// </summary>
    [TestMethod]
    [DataRow("add", "public class En { int i; public int Current => i; public bool MoveNext() => ++i <= 1; }\npublic class En2 { public int Current => 100; public bool MoveNext() => false; }\npublic class Seq { public En /*M*/GetEnumerator() => new En(); }\npublic static class Ext { public static En2 GetEnumerator(this Seq s) => new En2(); }\npublic static class Use { public static void Run() { foreach (var v in new Seq()) { } } }")]
    [DataRow("add", "public struct W1 : System.Runtime.CompilerServices.INotifyCompletion { public bool IsCompleted => true; public int GetResult() => 1; public void OnCompleted(System.Action a) => a(); }\npublic struct W2 : System.Runtime.CompilerServices.INotifyCompletion { public bool IsCompleted => true; public int GetResult() => 2; public void OnCompleted(System.Action a) => a(); }\npublic class A { public W1 /*M*/GetAwaiter() => default; }\npublic static class Ext { public static W2 GetAwaiter(this A a) => default; }\npublic static class Use { public static async System.Threading.Tasks.Task<int> Run() => await new A(); }")]
    [DataRow("add", "public class En { int i; public int Current => i; public System.Threading.Tasks.Task<bool> MoveNextAsync() => System.Threading.Tasks.Task.FromResult(++i <= 1); }\npublic class En2 { int i; public int Current => i; public System.Threading.Tasks.Task<bool> MoveNextAsync() => System.Threading.Tasks.Task.FromResult(++i <= 1); }\npublic class Seq { public En /*M*/GetAsyncEnumerator() => new En(); }\npublic static class Ext { public static En2 GetAsyncEnumerator(this Seq s) => new En2(); }\npublic static class Use { public static async System.Threading.Tasks.Task Run() { await foreach (var v in new Seq()) { } } }")]
    [DataRow("add", "public class BR { public System.Threading.Tasks.ValueTask DisposeAsync() => default; }\npublic class R : BR, System.IAsyncDisposable { public new System.Threading.Tasks.ValueTask /*M*/DisposeAsync() => default; }\npublic static class Use { public static async System.Threading.Tasks.Task Run() { await using var r = new R(); } }")]
    [DataRow("add", "public struct W1 : System.Runtime.CompilerServices.INotifyCompletion { public bool IsCompleted => true; public int GetResult() => 1; public void OnCompleted(System.Action a) => a(); }\npublic struct W2 : System.Runtime.CompilerServices.INotifyCompletion { public bool IsCompleted => true; public int GetResult() => 2; public void OnCompleted(System.Action a) => a(); }\npublic class D { public W1 /*M*/GetAwaiter() => default; }\npublic static class Ext { public static W2 GetAwaiter(this D d) => default; }\npublic class R : System.IAsyncDisposable { public D DisposeAsync() => new D(); System.Threading.Tasks.ValueTask System.IAsyncDisposable.DisposeAsync() => default; }\npublic static class Use { public static async System.Threading.Tasks.Task Run() { await using var r = new R(); } }")]
    [DataRow("remove", "public class B { public int Current => 0; public bool MoveNext() => false; }\npublic class D : B { public new bool /*M*/MoveNext(int extra) => false; }\npublic class Seq { public D GetEnumerator() => new D(); }\npublic static class Use { public static void Run() { foreach (var v in new Seq()) { } } }")]
    [DataRow("remove", "public class B : System.Runtime.CompilerServices.INotifyCompletion { public bool IsCompleted => true; public int GetResult() => 1; public void OnCompleted(System.Action a) => a(); }\npublic class D : B { public new int /*M*/GetResult(int extra) => 2; }\npublic class A { public D GetAwaiter() => new D(); }\npublic static class Use { public static async System.Threading.Tasks.Task<int> Run() => await new A(); }")]
    [DataRow("remove", "public ref struct En { public int Current => 0; public bool MoveNext() => false; public void /*M*/Dispose(int extra) { } }\npublic class Seq { public En GetEnumerator() => default; }\npublic static class Use { public static void Run() { foreach (var v in new Seq()) { } } }")]
    [DataRow("remove", "public ref struct En { public void /*M*/Dispose(int extra) { } public void Dispose(params int[] p) { } }\npublic static class Use { public static void Run() { using var e = new En(); } }")]
    [DataRow("add", "public class B { public int Length => 4; public int this[int i] => i; public int Slice(int start, int length) => 1000; }\npublic class S : B { public new int /*M*/Slice(int start, int length) => 5; }\npublic static class Use { public static int Run() => new S() is [.. var r] ? r : -1; }")]
    [DataRow("add", "public class Bag : System.Collections.IEnumerable { public System.Collections.IEnumerator GetEnumerator() => null!; public void /*M*/Add(int a) { } }\npublic static class Ext { public static void Add(this Bag b, int a) { } }\npublic static class Use { public static Bag Run() => new Bag { 1 }; }")]
    [DataRow("add", "public class Bag : System.Collections.Generic.IEnumerable<int> { public int V; public void /*M*/Add(int a) { } public void Add(long a) { } public System.Collections.Generic.IEnumerator<int> GetEnumerator() => null!; System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => null!; }\npublic static class Use { public static int Run() { Bag b = [1]; return b.V; } }")]
    [DataRow("add", "public class Bag : System.Collections.Generic.IEnumerable<int> { public int V; public void /*M*/Add(int a) { } public void Add(long a) { } public System.Collections.Generic.IEnumerator<int> GetEnumerator() => null!; System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => null!; }\npublic static class Use { static int M(params Bag b) => b.V; public static int Run() => M(1); }")]
    [DataRow("add", "public class Q { public int /*M*/Select(System.Func<int, int> f) => 1; }\npublic static class Ext { public static int Select(this Q q, System.Func<int, int> f) => 2; }\npublic static class Use { public static int Run() => from x in new Q() select x; }")]
    [DataRow("add", "public class Q { public Q /*M*/Where(System.Func<int, bool> f) => this; public int Select(System.Func<int, int> f) => 1; }\npublic static class Ext { public static Q Where(this Q q, System.Func<int, bool> f) => q; }\npublic static class Use { public static int Run() => from x in new Q() where x > 0 select x; }")]
    [DataRow("add", "public class Q { public Q /*M*/Cast<T>() => this; public int Select(System.Func<int, int> f) => 1; }\npublic static class Ext { public static Q Cast<T>(this Q q) => q; }\npublic static class Use { public static int Run() => from int x in new Q() select x; }")]
    [DataRow("add", "public class HB { public void AppendFormatted(int x) { } }\n[System.Runtime.CompilerServices.InterpolatedStringHandler] public class H : HB { public H(int literalLength, int formattedCount) { } public void AppendLiteral(string s) { } public new void /*M*/AppendFormatted(int x) { } }\npublic static class Use { static void M(H h) { } public static void Run() => M($\"{1}\"); }")]
    [DataRow("remove", "public class B { public int V; public /*M*/B(int extra) { V = 1; } public B(params string[] p) { V = 2; } }\npublic class D : B { public D() { } }")]
    [DataRow("remove", "public class B { public int V; public /*M*/B(int extra) { V = 1; } public B(params string[] p) { V = 2; } }\npublic class D : B { }")]
    [DataRow("remove", "public class B { public int V; public /*M*/B(int extra) { V = 1; } public B(params string[] p) { V = 2; } }\npublic class D(int q) : B { public int Q => q; }")]
    [DataRow("remove", "public class Bag : System.Collections.Generic.IEnumerable<int> { public int V; public /*M*/Bag(int extra) { V = 1; } public Bag(params string[] p) { V = 2; } public void Add(int a) { } public System.Collections.Generic.IEnumerator<int> GetEnumerator() => null!; System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => null!; }\npublic static class Use { public static int Run() { Bag b = []; return b.V; } }")]
    [DataRow("remove", "public class Bag : System.Collections.Generic.IEnumerable<int> { public int V; public /*M*/Bag(int extra) { V = 1; } public Bag(params string[] p) { V = 2; } public void Add(int a) { } public System.Collections.Generic.IEnumerator<int> GetEnumerator() => null!; System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => null!; }\npublic static class Use { public static int Run() { Bag b = [1]; return b.V; } }")]
    [DataRow("remove", "public class Bag : System.Collections.Generic.IEnumerable<int> { public int V; public /*M*/Bag(int extra) { V = 1; } public Bag(params string[] p) { V = 2; } public void Add(int a) { } public System.Collections.Generic.IEnumerator<int> GetEnumerator() => null!; System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => null!; }\npublic static class Use { static int M(params Bag b) => b.V; public static int Run() => M(); }")]
    [DataRow("add", "public class En { int i; public int Current => i; public bool MoveNext() => ++i <= 1; }\npublic class En2 { int i; public int Current => 100; public bool MoveNext() => ++i <= 1; }\npublic class Seq { public En /*M*/GetEnumerator() => new En(); }\npublic static class Ext { public static En2 GetEnumerator(this Seq s) => new En2(); }\npublic static class Use { public static int Run() { int[] a = [.. new Seq()]; return a[0]; } }")]
    [DataRow("add", "public class En { int i; public int Current => i; public bool MoveNext() => ++i <= 1; }\npublic class En2 { int i; public int Current => 100; public bool MoveNext() => ++i <= 1; }\npublic class Seq { public En /*M*/GetEnumerator() => new En(); }\npublic static class Ext { public static En2 GetEnumerator(this Seq s) => new En2(); }\npublic static class Use { static int[] A = [.. new Seq()]; public static int Run() => A[0]; }")]
    [DataRow("reorder:length,start", "public class S { public int Length => 4; public int this[int i] => i; public int /*M*/Slice(int start, int length) => start * 10 + length; }\npublic static class Use { public static int Run() => new S() is [_, .. var r] ? r : -1; }")]
    [DataRow("reorder:length,start", "public class S { public int Length => 4; public int this[int i] => i; public int /*M*/Slice(int start, int length) => start * 10 + length; }\npublic static class Use { public static int Run() => new S()[1..3]; }")]
    [DataRow("reorder:b,a", "public class Bag : System.Collections.IEnumerable { public System.Collections.IEnumerator GetEnumerator() => null!; public void /*M*/Add(int a, int b) { } }\npublic static class Use { public static Bag Run() => new Bag { { 1, 2 } }; }")]
    [DataRow("reorder:formattedCount,literalLength", "[System.Runtime.CompilerServices.InterpolatedStringHandler] public ref struct H { public /*M*/H(int literalLength, int formattedCount) { } public void AppendLiteral(string s) { } public void AppendFormatted(int x) { } }\npublic static class Use { static void M(H h) { } public static void Run() => M($\"abc{1}\"); }")]
    [DataRow("reorder:b,a", "public class C { public static C operator /*M*/-(C a, C b) => a; }\npublic static class Use { public static C Run() => new C() - new C(); }")]
    [DataRow("add", "public class En { int i; public int Current => i; public bool MoveNext() => ++i <= 1; }\npublic class En2 { int i; public int Current => 100; public bool MoveNext() => ++i <= 1; }\npublic class Seq { public En /*M*/GetEnumerator() => new En(); }\npublic static class Ext { public static En2 GetEnumerator(this Seq s) => new En2(); }\n[System.Obsolete] public static class Old { public static void Run() { foreach (var v in new Seq()) { } } }")]
    [DataRow("add", "public class En { int i; public int Current => i; public bool MoveNext() => ++i <= 1; }\npublic class En2 { public int Current => 100; public bool MoveNext() => false; }\npublic class Seq { public int V; public En /*M*/GetEnumerator() { foreach (var v in this) { } return new En(); } }\npublic static class Ext { public static En2 GetEnumerator(this Seq s) => new En2(); }")]
    [DataRow("remove", "public class C : System.Collections.IEnumerable { public void /*M*/Add(int a, int extra) { } public void Add(params object[] o) { } public System.Collections.IEnumerator GetEnumerator() => null!; }\npublic static class Use { public static C Run() => new C { { 1 }, { 2, 3 } }; }")]
    [DataRow("reorder:b,a", "public class A { public int /*M*/F(int a, int b) => a; }\npublic static class Use { public static int Run() { System.Func<int, int, int> g = new A().F; return g(1, 2); } }")]
    public async Task ChangeSignaturePreview_CompilerChosenUseChanges_IsRefused(string op, string source)
    {
        var message = await RefusalAsync("namespace SampleLib;\n" + source, Request(op));

        StringAssert.Contains(message, "without an explicit call");
    }

    /// <summary>
    /// Guards a record that reads a positional pattern through <c>ITuple</c> until a removed parameter lets its
    /// synthesized <c>Deconstruct</c> take over.
    /// </summary>
    [TestMethod]
    public async Task ChangeSignaturePreview_ITuplePatternBecomesDeconstruct_IsRefused()
    {
        var message = await RefusalAsync(
            "namespace SampleLib;\n" + "public record /*M*/Pair(int A, int B, int Extra) : System.Runtime.CompilerServices.ITuple { int System.Runtime.CompilerServices.ITuple.Length => 2; object System.Runtime.CompilerServices.ITuple.this[int index] => index; }\npublic static class Use { public static bool Run(Pair pair) => pair is (0, 1); }",
            new ChangeSignatureRequest("remove", Name: "Extra"));

        StringAssert.Contains(message, "positional pattern");
    }

    /// <summary>
    /// Guards the other direction: an edit that leaves every compiler-chosen use as it was, or touches only
    /// explicit ones, still succeeds and behaves the same.
    /// </summary>
    [TestMethod]
    [DataRow("add-optional", "public class En { int i; public int Current => i; public System.Threading.Tasks.Task<bool> MoveNextAsync() => System.Threading.Tasks.Task.FromResult(++i <= 1); }\npublic class Seq { public En /*M*/GetAsyncEnumerator() => new En(); }\npublic static class SignatureProof { static async System.Threading.Tasks.Task<int> R() { var t = 0; await foreach (var v in new Seq()) t += v; return t; } public static int Run() => R().Result; }")]
    [DataRow("add-optional", "public class Bag : System.Collections.IEnumerable { public int V; public System.Collections.IEnumerator GetEnumerator() => null!; public void /*M*/Add(int a) { V = a; } }\npublic static class SignatureProof { public static int Run() => new Bag { 5 }.V; }")]
    [DataRow("reorder:b,a", "public class En { int i; public int Current => i; public bool MoveNext() => ++i <= 1; }\npublic class Seq { public En GetEnumerator() => new En(); }\npublic class A { public int /*M*/F(int a, int b) => a * 10 + b; }\npublic static class SignatureProof { public static string Run() { var x = new A(); var t = 0; foreach (var v in new Seq()) t += v; return nameof(x.F) + x.F(1, 2) + x?.F(a: 5, b: 6) + t; } }")]
    public async Task ChangeSignaturePreview_CompilerChosenUseUnchanged_Succeeds(string op, string source)
    {
        source = "namespace SampleLib;\n" + source;
        var (line, column) = Locate(source);

        await AssertSignatureProofAsync(source, Request(op), line, column, expected: null, expectedCalls: null);
    }

    /// <summary>
    /// Guards the site match for a use in a file the edit leaves untouched, in a dependent project: an edit that
    /// keeps the use succeeds, and one that moves what it passes is refused.
    /// </summary>
    [TestMethod]
    [DataRow("add-optional", false)]
    [DataRow("reorder:b,a", true)]
    public async Task ChangeSignaturePreview_CompilerChosenUseInDependentProject_IsVerified(string op, bool refused)
    {
        await using var workspace = CreateSolutionWorkspace();
        const string source = "namespace SampleLib;\npublic class Bag : System.Collections.IEnumerable { "
            + "public System.Collections.IEnumerator GetEnumerator() => null!; public void /*M*/Add(int a, int b) { } }";
        var path = workspace.GetPath("SampleLib", "SignatureProof.cs");
        await File.WriteAllTextAsync(path, source);
        await File.WriteAllTextAsync(workspace.GetPath("SampleApp", "BagUse.cs"),
            "public static class BagUse { public static SampleLib.Bag Create() => new SampleLib.Bag { { 1, 2 } }; }");
        await workspace.LoadAsync(CancellationToken.None);
        var (line, column) = Locate(source);
        Task<RefactoringPreviewDto> PreviewAsync() => ChangeSignature.PreviewChangeSignatureAsync(
            workspace.WorkspaceId, SymbolLocator.BySource(path, line, column), Request(op), CancellationToken.None);

        if (!refused)
        {
            Assert.IsNotNull((await PreviewAsync()).PreviewToken);
            return;
        }

        var refusal = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(PreviewAsync);
        StringAssert.Contains(refusal.Message, "(BagUse.cs:1)");
    }

    private static ChangeSignatureRequest Request(string op) => op switch
    {
        "add" => new ChangeSignatureRequest("add", Name: "extra", ParameterType: "int"),
        "add-optional" => new ChangeSignatureRequest("add", Name: "extra", ParameterType: "int", DefaultValue: "0"),
        "remove" => new ChangeSignatureRequest("remove", Name: "extra"),
        _ => new ChangeSignatureRequest("reorder", NewOrder: op["reorder:".Length..]),
    };

    // The declaration to edit follows the /*M*/ marker.
    private static (int Line, int Column) Locate(string source)
    {
        var before = source[..source.IndexOf("/*M*/", StringComparison.Ordinal)];
        return (before.Count(c => c == '\n') + 1, before.Length - before.LastIndexOf('\n') + "/*M*/".Length);
    }

    private async Task<string> RefusalAsync(string source, ChangeSignatureRequest request)
    {
        await using var workspace = CreateSingleProjectWorkspace();
        var path = workspace.GetPath("SampleLib", "SignatureProof.cs");
        await File.WriteAllTextAsync(path, source);
        await workspace.LoadAsync(CancellationToken.None);
        var (line, column) = Locate(source);
        var locator = SymbolLocator.BySource(path, line, column);

        var refusal = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() =>
            ChangeSignature.PreviewChangeSignatureAsync(workspace.WorkspaceId, locator, request, CancellationToken.None));

        return refusal.Message;
    }
}
