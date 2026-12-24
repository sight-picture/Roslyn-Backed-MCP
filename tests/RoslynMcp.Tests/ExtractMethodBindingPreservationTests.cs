using System.Reflection;
using Microsoft.CodeAnalysis;
using RoslynMcp.Core.Models;

namespace RoslynMcp.Tests;

/// <summary>
/// <c>extract_method_preview</c> must not change what the code does without saying so: the new method's name must not
/// take over an existing binding, and a variable whose storage is aliased must not be copied into the new method.
/// Fixtures mark the selection with <c>//&lt;</c> and <c>//&gt;</c> lines.
/// </summary>
[TestClass]
public sealed class ExtractMethodBindingPreservationTests : IsolatedWorkspaceTestBase
{
    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    private const string CountedBody = "        int x = 1;\n//<\n        int y = x + 1;\n//>\n        return Other() + y;";
    private const string LongLog = "    static int Log(long v) => 100;\n    static string Other() => Log(5).ToString();";

    [TestMethod]
    // The moved call would bind to the new method, which then calls itself.
    [DataRow("Foo", "    static int Foo(long v) => 1;", "        int x = 1;\n//<\n        int y = Foo(x);\n//>\n        return y.ToString();", "")]
    [DataRow("Log", LongLog, CountedBody, "")]
    [DataRow("Log", "    static string Other() => Log(5).ToString();", CountedBody,
        "using static SampleLib.Lib;\nnamespace SampleLib;\npublic static class Lib { public static int Log(long v) => 100; }")]
    // The new call would bind to the local function or delegate, so the extracted code would never run.
    [DataRow("Log", "    static int Seen;", "        void Log(int v) { }\n        int x = 7;\n//<\n        Seen = x;\n//>\n        Log(0);\n        return \"\";", "")]
    [DataRow("Log", "    static int Seen;", "        System.Action<int> Log = _ => { };\n        int x = 7;\n//<\n        Seen = x;\n//>\n        Log(0);\n        return \"\";", "")]
    public async Task ExtractMethod_NameAlreadyTaken_IsRefused(string methodName, string members, string body, string header)
    {
        var source = (header.Length == 0 ? "namespace SampleLib;" : header) +
            "\npublic static class Probe\n{\n" + members + "\n    public static string Run()\n    {\n" + body + "\n    }\n}\n";

        await AssertNameRefusedAsync(methodName, source);
    }

    [TestMethod]
    public async Task ExtractMethod_NameOfInheritedMethod_IsRefused() =>
        await AssertNameRefusedAsync("Log", """
            namespace SampleLib;
            public class Base { protected static int Log(long v) => 100; }
            public class Probe : Base
            {
                public static string Run()
                {
                    int x = 1;
            //<
                    int y = x + 1;
            //>
                    return Log(5) + "/" + y;
                }
            }
            """);

    [TestMethod]
    public async Task ExtractMethod_NameOfApplicableExtension_IsRefused() =>
        await AssertNameRefusedAsync("Tag", """
            namespace SampleLib;
            public static class Ext { public static string Tag(this Probe p, long v) => "ext"; }
            public class Probe
            {
                string Other() => this.Tag(5);
                string Work()
                {
                    int x = 1;
            //<
                    string y = x.ToString();
            //>
                    return Other() + y;
                }
                public static string Run() => new Probe().Work();
            }
            """);

    [TestMethod]
    public async Task ExtractMethod_NameImportedByAnotherPartialDeclaration_IsRefused() =>
        await AssertNameRefusedAsync("Log", """
            namespace SampleLib;
            public static partial class Probe
            {
                public static string Run()
                {
                    int x = 1;
            //<
                    int y = x + 1;
            //>
                    return Other() + y;
                }
            }
            """, """
            using static SampleLib.Lib;
            namespace SampleLib;
            public static class Lib { public static int Log(long v) => 100; }
            public static partial class Probe { static string Other() => Log(5).ToString(); }
            """);

    [TestMethod]
    [DataRow("Unused")]
    // A local of the moved code leaves the call site's scope with it, so its name is free for the method.
    [DataRow("y")]
    public async Task ExtractMethod_FreeName_Previews(string methodName)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var (_, preview) = await PreviewAsync(workspace, methodName, """
            namespace SampleLib;
            public static class Probe
            {
                public static void Run()
                {
            //<
                    int y = 1;
                    System.Console.Write(y);
            //>
                }
            }
            """);

        Assert.AreNotEqual(string.Empty, preview.PreviewToken, preview.GuidanceMessage);
    }

    [TestMethod]
    [DataRow("int n = 1; var s = new Span<int>(ref n);", "s[0] = 5; var r = n;", "r.ToString()")]
    [DataRow("int n = 1; var s = new ReadOnlySpan<int>(in n);", "n++; var r = s[0];", "r.ToString()")]
    [DataRow("int n = 1; var s = MemoryMarshal.CreateSpan(ref n, 1);", "s[0] = 5; var r = n;", "r.ToString()")]
    [DataRow("var p = new Pt { X = 1 }; var s = new Span<int>(ref p.X);", "s[0] = 5; var r = p.X;", "r.ToString()")]
    [DataRow("int n = 1; Make(ref n, out var s);", "s[0] = 5; var r = n;", "r.ToString()")]
    [DataRow("int n = 1; ref int a = ref n;", "n++;", "a.ToString()")]
    // A readonly struct can still be replaced as a whole, which the alias of its field observes.
    [DataRow("var ro = new Ro(1); var s = new ReadOnlySpan<int>(in ro.X);", "var seen = ro.X; ro = new Ro(2); var r = s[0] * 10 + seen;", "r.ToString()")]
    [DataRow("int n = 1; var t = __makeref(n);", "__refvalue(t, int) = 5; var r = n;", "r.ToString()")]
    [DataRow("var b = new Buffer(); Span<int> s = b;", "s[0] = 5; var r = b[0];", "r.ToString()")]
    [DataRow("var b = new Buffer(); var s = b[..];", "s[0] = 5; var r = b[0];", "r.ToString()")]
    [DataRow("var u = new Unscoped(); var s = u.View();", "s[0] = 5; var r = u.Value;", "r.ToString()")]
    [DataRow("int n = 1; Span<int> s = (Wrapper)n;", "s[0] = 5; var r = n;", "r.ToString()")]
    public async Task ExtractMethod_AliasedVariable_KeepsBehavior(string before, string selection, string result)
    {
        var source = $$"""
            using System;
            using System.Diagnostics.CodeAnalysis;
            using System.Runtime.CompilerServices;
            using System.Runtime.InteropServices;
            namespace SampleLib;
            public struct Pt { public int X; }
            public readonly struct Ro { public readonly int X; public Ro(int x) => X = x; }
            [InlineArray(2)] public struct Buffer { private int _element; }
            public struct Unscoped
            {
                public int Value;
                [UnscopedRef] public Span<int> View() => new Span<int>(ref Value);
            }
            public ref struct Wrapper
            {
                private Span<int> _span;
                public static implicit operator Wrapper(in int value) =>
                    new() { _span = new Span<int>(ref Unsafe.AsRef(in value)) };
                public static implicit operator Span<int>(Wrapper wrapper) => wrapper._span;
            }
            public static class Probe
            {
                static void Make(ref int x, out Span<int> s) => s = new Span<int>(ref x);

                public static string Run()
                {
                    {{before}}
            //<
                    {{selection}}
            //>
                    return {{result}};
                }
            }
            """;

        await AssertBehaviorKeptAsync(source);
    }

    [TestMethod]
    public async Task ExtractMethod_PointerAliasedVariable_KeepsBehavior()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var project = workspace.GetPath("SampleLib", "SampleLib.csproj");
        await File.WriteAllTextAsync(project, (await File.ReadAllTextAsync(project)).Replace(
            "</PropertyGroup>", "<AllowUnsafeBlocks>true</AllowUnsafeBlocks></PropertyGroup>", StringComparison.Ordinal));

        await AssertBehaviorKeptAsync(workspace, """
            namespace SampleLib;
            public static unsafe class Probe
            {
                public static string Run()
                {
                    int n = 1; int* p = &n;
            //<
                    *p = 5; var r = n;
            //>
                    return r.ToString();
                }
            }
            """);
    }

    [TestMethod]
    [DataRow("int n = 1;", "System.Console.Write(n);", "n")]
    // Nothing keeps the reference: the call returns a value and an out parameter is scoped.
    [DataRow("var reader = new Reader(); int n = 1;", "reader.TryRead(out n); n++;", "n")]
    // A reference into what a span points at is not a reference to the span variable.
    [DataRow("var n = new Span<int>(new int[1]); ref int first = ref n[0];", "n[0] = 5;", "first")]
    public async Task ExtractMethod_UnaliasedVariable_IsNotPassedByReference(string before, string selection, string result)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var (_, preview) = await PreviewAsync(workspace, "Moved", $$"""
            using System;
            namespace SampleLib;
            public ref struct Reader { public bool TryRead(out int value) { value = 1; return true; } }
            public static class Probe
            {
                public static string Run()
                {
                    {{before}}
            //<
                    {{selection}}
            //>
                    return {{result}}.ToString();
                }
            }
            """);

        Assert.AreNotEqual(string.Empty, preview.PreviewToken, preview.GuidanceMessage);
        Assert.IsFalse(preview.Changes.Single().UnifiedDiff.Contains("(ref ", StringComparison.Ordinal),
            preview.Changes.Single().UnifiedDiff);
    }

    private static async Task AssertNameRefusedAsync(string methodName, string source, string? otherFile = null)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        if (otherFile is not null)
            await File.WriteAllTextAsync(workspace.GetPath("SampleLib", "Other.cs"), otherFile);

        var (_, preview) = await PreviewAsync(workspace, methodName, source);

        Assert.AreEqual(string.Empty, preview.PreviewToken, "A taken name must not produce an appliable preview.");
        StringAssert.Contains(preview.GuidanceMessage, "already names");
    }

    private static async Task AssertBehaviorKeptAsync(string source)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        await AssertBehaviorKeptAsync(workspace, source);
    }

    private static async Task AssertBehaviorKeptAsync(IsolatedWorkspaceScope workspace, string source)
    {
        var (path, preview) = await PreviewAsync(workspace, "Moved", source);
        var expected = await RunProbeAsync(workspace.WorkspaceId);
        Assert.AreNotEqual(string.Empty, preview.PreviewToken, preview.GuidanceMessage);

        var applied = await RefactoringService.ApplyRefactoringAsync(preview.PreviewToken, "test_apply", CancellationToken.None);

        Assert.IsTrue(applied.Success, applied.Error);
        Assert.AreEqual(expected, await RunProbeAsync(workspace.WorkspaceId), await File.ReadAllTextAsync(path));
    }

    private static async Task<(string Path, RefactoringPreviewDto Preview)> PreviewAsync(
        IsolatedWorkspaceScope workspace, string methodName, string source)
    {
        var path = workspace.GetPath("SampleLib", "Probe.cs");
        await File.WriteAllTextAsync(path, source);
        await workspace.LoadAsync();

        var lines = source.Replace("\r\n", "\n").Split('\n');
        var first = Array.FindIndex(lines, line => line.Trim() == "//<") + 1;
        var last = Array.FindIndex(lines, line => line.Trim() == "//>") - 1;
        var preview = await ExtractMethodService.PreviewExtractMethodAsync(
            workspace.WorkspaceId, path, first + 1, 1, last + 1, lines[last].Length + 1, methodName, CancellationToken.None);
        return (path, preview);
    }

    /// <summary>Compiles the fixture project in memory and returns what <c>SampleLib.Probe.Run()</c> returns.</summary>
    private static async Task<string> RunProbeAsync(string workspaceId)
    {
        var project = WorkspaceManager.GetCurrentSolution(workspaceId).Projects.Single(p => p.Name == "SampleLib");
        var compilation = await project.GetCompilationAsync();
        using var stream = new MemoryStream();
        var emitted = compilation!.Emit(stream);
        Assert.IsTrue(emitted.Success,
            string.Join("; ", emitted.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        var probe = Assembly.Load(stream.ToArray()).GetType("SampleLib.Probe", throwOnError: true)!;
        return (string)probe.GetMethod("Run")!.Invoke(null, null)!;
    }
}
