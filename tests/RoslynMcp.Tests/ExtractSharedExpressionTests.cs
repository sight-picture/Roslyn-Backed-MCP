using System.Reflection;
using Microsoft.CodeAnalysis.CSharp;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;

namespace RoslynMcp.Tests;

/// <summary>
/// Integration tests for <c>extract_shared_expression_to_helper_preview</c>. Uses
/// <c>SharedExpressionProbe.cs</c> — two public methods each contain the same
/// <c>System.Uri.UnescapeDataString(filePath).Replace('/', System.IO.Path.DirectorySeparatorChar)</c>
/// pattern (the concrete PR #178 <c>NormalizeFilePathForResource</c> shape).
/// </summary>
[TestClass]
public sealed class ExtractSharedExpressionTests : IsolatedWorkspaceTestBase
{
    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    /// <summary>
    /// Primary validation per the plan: two methods share the normalization expression;
    /// the preview must synthesize a helper and rewrite both call sites so each method
    /// invokes the new helper.
    /// </summary>
    [TestMethod]
    public async Task ExtractSharedExpression_TwoSitesInSameType_SynthesizesHelperAndRewritesBoth()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync();
        var filePath = workspace.GetPath("SampleLib", "SharedExpressionProbe.cs");

        // Line 18, cols 13..104 (1-based, end exclusive) wraps the expression
        // `System.Uri.UnescapeDataString(filePath).Replace('/', System.IO.Path.DirectorySeparatorChar)`.
        var result = await ExtractMethodService.PreviewExtractSharedExpressionToHelperAsync(
            workspace.WorkspaceId,
            filePath,
            exampleStartLine: 18, exampleStartColumn: 13,
            exampleEndLine: 18, exampleEndColumn: 104,
            helperName: "NormalizeFilePath",
            helperAccessibility: "private",
            allowCrossFile: false,
            CancellationToken.None);

        Assert.IsNotNull(result.PreviewToken, "Preview should produce a token.");
        Assert.AreEqual(1, result.Changes.Count,
            $"Expected exactly one file change (same-type scope). Changes: {result.Changes.Count}");

        var diff = result.Changes[0].UnifiedDiff;

        // The helper must appear in the diff.
        StringAssert.Contains(diff, "NormalizeFilePath",
            $"Helper method name should appear in the diff. Diff:\n{diff}");
        StringAssert.Contains(diff, "private static",
            $"Helper should be rendered as `private static`. Diff:\n{diff}");
        StringAssert.Contains(diff, "string filePath",
            $"Helper should accept the free variable `filePath` as a parameter. Diff:\n{diff}");
        StringAssert.Contains(diff, "return System.Uri.UnescapeDataString(filePath).Replace('/', System.IO.Path.DirectorySeparatorChar);",
            $"Helper body should contain the canonical normalization expression. Diff:\n{diff}");

        // Both call sites must be rewritten to invoke the helper.
        var helperInvocationCount = CountOccurrences(diff, "+            NormalizeFilePath(filePath)");
        Assert.AreEqual(2, helperInvocationCount,
            $"Expected two rewritten call sites (one per method). Found {helperInvocationCount}. Diff:\n{diff}");
    }

    /// <summary>
    /// Error path — when only one instance of the expression exists, the preview must refuse.
    /// The tool is specifically for N≥2 call sites; a single-site extraction belongs to
    /// <c>extract_method_preview</c>.
    /// </summary>
    [TestMethod]
    public async Task ExtractSharedExpression_SingleOccurrence_ThrowsInvalidOperation()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync();
        // RefactoringProbe has only one `Math.PI * radius * radius` expression.
        var filePath = workspace.GetPath("SampleLib", "RefactoringProbe.cs");

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            ExtractMethodService.PreviewExtractSharedExpressionToHelperAsync(
                workspace.WorkspaceId,
                filePath,
                exampleStartLine: 22, exampleStartColumn: 16,
                exampleEndLine: 22, exampleEndColumn: 39,
                helperName: "Area",
                helperAccessibility: "private",
                allowCrossFile: false,
                CancellationToken.None));

        StringAssert.Contains(ex.Message, "Only one occurrence",
            $"Error should name the single-occurrence rejection. Got: {ex.Message}");
    }

    /// <summary>
    /// Empty helper name is rejected with <see cref="ArgumentException"/>.
    /// </summary>
    [TestMethod]
    public async Task ExtractSharedExpression_EmptyHelperName_Throws()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync();
        var filePath = workspace.GetPath("SampleLib", "SharedExpressionProbe.cs");

        await Assert.ThrowsExactlyAsync<PublicArgumentException>(() =>
            ExtractMethodService.PreviewExtractSharedExpressionToHelperAsync(
                workspace.WorkspaceId,
                filePath,
                exampleStartLine: 18, exampleStartColumn: 13,
                exampleEndLine: 18, exampleEndColumn: 104,
                helperName: "",
                helperAccessibility: "private",
                allowCrossFile: false,
                CancellationToken.None));
    }

    /// <summary>
    /// Unsupported accessibility token is rejected (only private / internal / public are accepted).
    /// </summary>
    [TestMethod]
    public async Task ExtractSharedExpression_InvalidAccessibility_Throws()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync();
        var filePath = workspace.GetPath("SampleLib", "SharedExpressionProbe.cs");

        await Assert.ThrowsExactlyAsync<PublicArgumentException>(() =>
            ExtractMethodService.PreviewExtractSharedExpressionToHelperAsync(
                workspace.WorkspaceId,
                filePath,
                exampleStartLine: 18, exampleStartColumn: 13,
                exampleEndLine: 18, exampleEndColumn: 104,
                helperName: "NormalizeFilePath",
                helperAccessibility: "protected",
                allowCrossFile: false,
                CancellationToken.None));
    }

    /// <summary>
    /// Apply after preview: the synthesized helper and rewritten call sites compile cleanly.
    /// Guards against parameter-list or return-type inference mistakes that would produce
    /// CS0103 / CS0029 at the rewrite sites.
    /// </summary>
    [TestMethod]
    public async Task ExtractSharedExpression_ApplyAfterPreview_CompilationSucceeds()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync();
        var filePath = workspace.GetPath("SampleLib", "SharedExpressionProbe.cs");

        var preview = await ExtractMethodService.PreviewExtractSharedExpressionToHelperAsync(
            workspace.WorkspaceId,
            filePath,
            exampleStartLine: 18, exampleStartColumn: 13,
            exampleEndLine: 18, exampleEndColumn: 104,
            helperName: "NormalizeFilePath",
            helperAccessibility: "private",
            allowCrossFile: false,
            CancellationToken.None);

        var applyResult = await RefactoringService.ApplyRefactoringAsync(
            preview.PreviewToken, "test_apply", CancellationToken.None);
        Assert.IsTrue(applyResult.Success, "Apply should succeed.");

        var compileResult = await CompileCheckService.CheckAsync(
            workspace.WorkspaceId, new CompileCheckOptions(), CancellationToken.None);
        Assert.IsTrue(compileResult.Success,
            "Compilation must succeed after extract-shared-expression apply. Errors: " +
            $"{string.Join("; ", compileResult.Diagnostics?.Select(d => $"{d.Id}: {d.Message}") ?? [])}");
    }

    private static int CountOccurrences(string source, string needle)
    {
        if (string.IsNullOrEmpty(needle)) return 0;
        var count = 0;
        var offset = 0;
        while ((offset = source.IndexOf(needle, offset, StringComparison.Ordinal)) >= 0)
        {
            count++;
            offset += needle.Length;
        }
        return count;
    }

    [TestMethod]
    [DataRow(0, 9, 15, 36, "startLine")]
    [DataRow(-1, 9, 15, 36, "startLine")]
    [DataRow(int.MinValue, 9, 15, 36, "startLine")]
    [DataRow(int.MaxValue, 9, 15, 36, "startLine")]
    [DataRow(13, 0, 15, 36, "startColumn")]
    [DataRow(13, -1, 15, 36, "startColumn")]
    [DataRow(13, int.MinValue, 15, 36, "startColumn")]
    [DataRow(13, int.MaxValue, 15, 36, "startColumn")]
    [DataRow(13, 100, 15, 36, "startColumn")]
    [DataRow(13, 9, 0, 39, "endLine")]
    [DataRow(13, 9, -1, 39, "endLine")]
    [DataRow(13, 9, int.MinValue, 39, "endLine")]
    [DataRow(13, 9, int.MaxValue, 39, "endLine")]
    [DataRow(13, 9, 15, 0, "endColumn")]
    [DataRow(13, 9, 15, -1, "endColumn")]
    [DataRow(13, 9, 15, int.MinValue, "endColumn")]
    [DataRow(13, 9, 15, int.MaxValue, "endColumn")]
    [DataRow(13, 9, 15, 100, "endColumn")]
    public async Task ArgumentRefusals_SharedCoordinatesAreBounded(
        int startLine, int startColumn, int endLine, int endColumn, string parameter)
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync();
        var error = await Assert.ThrowsExactlyAsync<PublicArgumentOutOfRangeException>(() =>
            ExtractMethodService.PreviewExtractSharedExpressionToHelperAsync(workspace.WorkspaceId,
                workspace.GetPath("SampleLib", "RefactoringProbe.cs"),
                startLine, startColumn, endLine, endColumn, "Extracted", "private", false, CancellationToken.None));
        Assert.AreEqual("example" + char.ToUpperInvariant(parameter[0]) + parameter[1..], error.ParamName);
        StringAssert.Contains(error.PublicMessage, error.ParamName!);
    }

    [TestMethod]
    [DataRow(15, 9, 13, 9, "exampleStartLine")]
    [DataRow(13, 10, 13, 9, "exampleStartColumn")]
    public async Task ArgumentRefusals_SharedReversedSpanNamesStart(
        int startLine, int startColumn, int endLine, int endColumn, string parameter)
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync();
        var error = await Assert.ThrowsExactlyAsync<PublicArgumentException>(() =>
            ExtractMethodService.PreviewExtractSharedExpressionToHelperAsync(workspace.WorkspaceId, workspace.GetPath("SampleLib", "RefactoringProbe.cs"),
                startLine, startColumn, endLine, endColumn, "Extracted", "private", false, CancellationToken.None));
        Assert.AreEqual(parameter, error.ParamName);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("  ")]
    [DataRow(" PRIVATE ")]
    [DataRow("internal")]
    [DataRow("public")]
    public async Task ArgumentRefusals_SharedAccessibilityAndLineEndRemainValid(string accessibility)
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync();
        var path = workspace.GetPath("SampleLib", "SharedExpressionProbe.cs");
        var text = Microsoft.CodeAnalysis.Text.SourceText.From(await File.ReadAllTextAsync(path));
        var preview = await ExtractMethodService.PreviewExtractSharedExpressionToHelperAsync(
            workspace.WorkspaceId, path, 18, 13, 18, text.Lines[17].Span.Length + 1,
            "Extracted", accessibility, false, CancellationToken.None);
        Assert.IsNotNull(preview.PreviewToken);
    }

    [TestMethod]
    public async Task ArgumentRefusals_SharedEqualSpanHasNamedCallerRefusal()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync();
        await Assert.ThrowsExactlyAsync<PublicArgumentException>(() =>
            ExtractMethodService.PreviewExtractSharedExpressionToHelperAsync(workspace.WorkspaceId,
                workspace.GetPath("SampleLib", "SharedExpressionProbe.cs"),
                18, 13, 18, 13, "Extracted", "private", false, CancellationToken.None));
    }

    [TestMethod]
    [DataRow(13, 9, 12)]
    [DataRow(11, 12, 15)]
    [DataRow(26, 12, 18)]
    [DataRow(1, 11, 20)]
    [DataRow(12, 5, 6)]
    [DataRow(22, 16, 20)]
    [DataRow(13, 9, 9)]
    public async Task ArgumentRefusals_SharedTypeAndEmptySelectionsAreCallerErrors(int line, int start, int end)
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync();
        try
        {
            var preview = await ExtractMethodService.PreviewExtractSharedExpressionToHelperAsync(
                workspace.WorkspaceId, workspace.GetPath("SampleLib", "RefactoringProbe.cs"),
                line, start, line, end, "Extracted", "private", false, CancellationToken.None);
            Assert.Fail("Type-position selection unexpectedly produced a preview: " + preview.Description);
        }
        catch (Exception error) when (error is not AssertFailedException)
        {
            Assert.IsInstanceOfType<PublicArgumentException>(error);
            Assert.AreEqual("exampleStartColumn", ((ArgumentException)error).ParamName);
        }
    }

    [TestMethod]
    public async Task ArgumentRefusals_SharedValueIdentifiersIgnoreMatchingTypeNames()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var path = workspace.GetPath("SampleLib", "TypeValueProbe.cs");
        var source = """
            namespace SampleLib;
            public sealed class TypeValueProbe
            {
                public TypeValueProbe? Field;
                public int Compute(int TypeValueProbe)
                {
                    var a = TypeValueProbe;
                    var b = TypeValueProbe;
                    return a + b;
                }
            }
            """;
        await File.WriteAllTextAsync(path, source, CancellationToken.None);
        var id = await workspace.LoadAsync(CancellationToken.None);
        var root = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source).GetRoot();
        var expression = root.DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.EqualsValueClauseSyntax>().First().Value;
        var location = expression.GetLocation().GetLineSpan();
        var preview = await ExtractMethodService.PreviewExtractSharedExpressionToHelperAsync(id, path,
            location.StartLinePosition.Line + 1, location.StartLinePosition.Character + 1,
            location.EndLinePosition.Line + 1, location.EndLinePosition.Character + 1,
            "ReadValue", "private", false, CancellationToken.None);
        var result = await RefactoringService.ApplyRefactoringAsync(preview.PreviewToken, "test-value-identifier", CancellationToken.None);
        Assert.IsTrue(result.Success);
        var compile = await CompileCheckService.CheckAsync(id, new CompileCheckOptions(), CancellationToken.None);
        Assert.IsTrue(compile.Success, string.Join("; ", compile.Diagnostics?.Select(d => d.Message) ?? []));
        var changed = await File.ReadAllTextAsync(path);
        StringAssert.Contains(changed, "TypeValueProbe? Field");
        StringAssert.Contains(changed, "ReadValue(TypeValueProbe)");
    }

    [TestMethod]
    public async Task ArgumentRefusals_SharedPartialValueOverlapRemainsValid()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync();
        var path = workspace.GetPath("SampleLib", "SharedExpressionProbe.cs");
        var source = await File.ReadAllTextAsync(path);
        var root = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source).GetRoot();
        var identifier = root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax>()
            .First(node => node.Identifier.ValueText == "filePath");
        var position = identifier.GetLocation().GetLineSpan().StartLinePosition;
        var preview = await ExtractMethodService.PreviewExtractSharedExpressionToHelperAsync(
            workspace.WorkspaceId, path, position.Line + 1, position.Character + 1,
            position.Line + 1, position.Character + 2, "ReadPath", "private", false, CancellationToken.None);
        var applied = await RefactoringService.ApplyRefactoringAsync(preview.PreviewToken, "test-partial-value", CancellationToken.None);
        Assert.IsTrue(applied.Success);
        var compile = await CompileCheckService.CheckAsync(workspace.WorkspaceId, new CompileCheckOptions(), CancellationToken.None);
        Assert.IsTrue(compile.Success, string.Join("; ", compile.Diagnostics?.Select(d => d.Message) ?? []));
    }

    /// <summary>
    /// extract-method-input-null-flow (shared-helper parameters): the helper parameter's nullability is
    /// derived from the entry flow state of every hit (any None keeps the declared type; any MaybeNull widens;
    /// otherwise a null-tested declared-nullable parameter narrows). The helper return type is not under test.
    /// </summary>
    [TestMethod]
    public async Task ExtractSharedExpression_AllNonNullHits_NarrowsHelperParameter()
    {
        // Both hits are guarded: every entry state is NotNull, so the helper parameter narrows to `string`.
        // Base emits `string? s` and CS8602 inside the helper.
        await AssertSharedHelperNullFlowAsync(
            """
            #nullable enable
            namespace SampleLib;

            public class NullFlowSharedProbe
            {
                public int First(string? s)
                {
                    if (s is null) return 0;
                    return s.Length + 1;
                }

                public int Second(string? s)
                {
                    if (s is null) return 0;
                    return s.Length + 1;
                }
            }
            """,
            exampleLine: 9, exampleStartColumn: 16, exampleEndColumn: 28,
            helperName: "NormalizedLength", expectedParameter: "string s");
    }

    [TestMethod]
    public async Task ExtractSharedExpression_MixedGuardedHits_AggregatesAllHitsNotFirstHit()
    {
        // The example (first) hit is guarded, a later hit is not. Aggregation over all hits yields MaybeNull,
        // so the helper parameter stays `string?`. A first-hit-only rule would emit `string` and CS8604 at Second.
        await AssertSharedHelperNullFlowAsync(
            """
            #nullable enable
            namespace SampleLib;

            public class NullFlowSharedProbe
            {
                public int First(string? s)
                {
                    if (s is null) return 0;
                    return s?.Length ?? 0;
                }

                public int Second(string? s)
                {
                    return s?.Length ?? 0;
                }
            }
            """,
            exampleLine: 9, exampleStartColumn: 16, exampleEndColumn: 30,
            helperName: "NullableLength", expectedParameter: "string? s");
    }

    [TestMethod]
    public async Task ExtractSharedExpression_NullTestedLaterHit_WidensHelperParameter()
    {
        // The example (declared `string s`) is non-null on entry, but a later hit is null-tested, so the
        // helper parameter must widen to `string?`. Base emits `string s` and CS8604 at the second call site.
        await AssertSharedHelperNullFlowAsync(
            """
            #nullable enable
            namespace SampleLib;

            public class NullFlowSharedProbe
            {
                public int First(string s)
                {
                    return s?.Length ?? 0;
                }

                public int Second(string s)
                {
                    if (s is null) System.Console.WriteLine("n");
                    return s?.Length ?? 0;
                }
            }
            """,
            exampleLine: 8, exampleStartColumn: 16, exampleEndColumn: 30,
            helperName: "NullableLength", expectedParameter: "string? s");
    }

    [TestMethod]
    // A nameof operand is not evaluated and always reads NotNull: it must not stand for the entry state.
    [DataRow("nameof(s) + s?.Length", 37, "Describe(string? s)")]
    // A variable referenced only by nameof is never read: the helper takes its name as a constant, not a parameter.
    [DataRow("nameof(s) + string.Empty", 40, "Describe()")]
    public async Task ExtractSharedExpression_NameofOperand_IsNotReadAsEntryState(
        string expression, int endColumn, string expectedSignature)
    {
        var source = $$"""
            #nullable enable
            namespace SampleLib;

            public class NullFlowSharedProbe
            {
                public string First(string? s)
                {
                    return {{expression}};
                }

                public string Second(string? s)
                {
                    return {{expression}};
                }
            }
            """;
        await AssertSharedHelperNullFlowAsync(
            source, exampleLine: 8, exampleStartColumn: 16, exampleEndColumn: endColumn,
            helperName: "Describe", expectedParameter: expectedSignature);
    }

    private const string DoublingOwner = """
        namespace SampleLib;
        public static class Lib { public static int Twice(long v) => 100; }
        public partial class Owner
        {
            public static int A(int x) => x * 2;
            public static int B(int x) => x * 2;
        }
        """;

    [TestMethod]
    // Another declaration of the type imports the name and calls it unqualified.
    [DataRow("private", DoublingOwner,
        "using static SampleLib.Lib;\nnamespace SampleLib;\npublic partial class Owner { public static int C() => Twice(3); }")]
    // A derived type inherits a non-private helper, which then wins over the import.
    [DataRow("internal", DoublingOwner,
        "using static SampleLib.Lib;\nnamespace SampleLib;\npublic class Derived : Owner { public static int C() => Twice(3); }")]
    [DataRow("internal", """
        namespace SampleLib;
        public static class Lib { public static int Twice(long v) => 100; }
        public partial interface Owner
        {
            static int A(int x) => x * 2;
            static int B(int x) => x * 2;
        }
        """,
        "using static SampleLib.Lib;\nnamespace SampleLib;\npublic interface IDerived : Owner { static int C() => Twice(3); }")]
    // A file importing the owner beside another source of the name would bind to the new helper.
    [DataRow("internal", DoublingOwner,
        "using static SampleLib.Lib;\nusing static SampleLib.Owner;\nnamespace SampleLib;\npublic static class Caller { public static int C() => Twice(3); }")]
    public async Task ExtractSharedExpression_HelperNameBoundElsewhere_IsRefused(string accessibility, string owner, string other)
    {
        var refusal = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(
            () => PreviewSharedAsync(owner, other, "x * 2", "Twice", accessibility));

        StringAssert.Contains(refusal.Message, "already names");
    }

    [TestMethod]
    [DataRow("private")]
    [DataRow("internal")]
    public async Task ExtractSharedExpression_HelperNameUnusedByOtherDeclarations_Previews(string accessibility)
    {
        // The importer's qualified and member-access uses of the name cannot rebind.
        var preview = await PreviewSharedAsync(DoublingOwner, """
            using static SampleLib.Owner;
            namespace SampleLib;
            public static class Caller { public static int C() => Lib.Twice(3) + A(1); }
            """, "x * 2", "Twice", accessibility);

        Assert.AreNotEqual(string.Empty, preview.PreviewToken);
    }

    [TestMethod]
    // The helper's argument is read before the expression runs, so a write through the alias or closure is lost.
    [DataRow("var s = new System.Span<int>(ref n);", "Set(s) + n")]
    [DataRow("System.Func<int> set = () => { n = 5; return 0; };", "set() + n")]
    // Code that no operation list names still runs: a concatenation's ToString and an implicit index's members.
    [DataRow("var w = new Writer(() => n = 5);", "\"\" + w + n")]
    [DataRow("var w = new Writer(() => n = 5);", "w[^1] + n")]
    // A C# 14 `extension(ref int)` receiver writes without any keyword at the call.
    [DataRow("System.Func<int> set = () => n.Bump();", "set() + n")]
    // A lambda with its own parameter is a supported selection; the outer capture keeps the same rule.
    [DataRow("System.Func<int> update = () => n++;", "Pair(v => v + 1, update(), n)")]
    public Task ExtractSharedExpression_CapturedStorageChangedWhileEvaluating_IsRefused(string setup, string expression) =>
        AssertSharedRefusedAsync(StorageProbe(setup, expression), expression, "receive by value");

    [TestMethod]
    // The helper's copy would stay in the closure after a later write.
    [DataRow("", "n = 2;")]
    // Refused without an ordering analysis, although this write is over before the lambda exists.
    [DataRow("n = 3;", "")]
    public Task ExtractSharedExpression_ClosureCaptureOfWrittenVariable_IsRefused(string before, string after)
    {
        const string expression = "new System.Func<int>(() => n)";
        var source = $$"""
            namespace SampleLib;
            public static class Owner
            {
                public static int Run()
                {
                    int n = 1;
                    {{before}}
                    var a = {{expression}};
                    var b = {{expression}};
                    {{after}}
                    return a() + b();
                }
            }
            """;
        return AssertSharedRefusedAsync(source, expression, "receive by value");
    }

    private static async Task AssertSharedRefusedAsync(string source, string expression, string message)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var path = workspace.GetPath("SampleLib", "SharedNameProbe.cs");
        await File.WriteAllTextAsync(path, source);
        var workspaceId = await workspace.LoadAsync();

        var refusal = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(
            () => PreviewFirstAsync(workspaceId, path, source, expression, "Helper", "private"));

        StringAssert.Contains(refusal.Message, message);
        FileOperationIntegrationTests.AssertNoStoredPreviews(PreviewStore, workspaceId);
    }

    [TestMethod]
    public async Task ExtractSharedExpression_AliasedCaptureReadWithoutRunningCode_Previews()
    {
        var preview = await PreviewSharedAsync(
            StorageProbe("var s = new System.Span<int>(ref n);", "n * 2"), null, "n * 2", "Helper", "private");

        Assert.AreNotEqual(string.Empty, preview.PreviewToken);
    }

    [TestMethod]
    // `value` and an accessor's indexer parameter have no declaration syntax of their own.
    [DataRow("public int P { set { a = System.Math.Abs(value); b = System.Math.Abs(value); } }", "value")]
    [DataRow("public int this[int i] { set { a = System.Math.Abs(i); b = System.Math.Abs(i); } }", "i")]
    public async Task ExtractSharedExpression_AccessorParameter_Previews(string member, string parameter)
    {
        var preview = await PreviewSharedAsync(
            "namespace SampleLib;\npublic class Owner\n{\n    int a, b;\n    " + member + "\n}\n",
            null, $"System.Math.Abs({parameter})", "Helper", "private");

        Assert.AreNotEqual(string.Empty, preview.PreviewToken);
    }

    [TestMethod]
    [DataRow("public class Owner { int a, b; static int Run(System.Action act) { act(); return 0; } "
        + "public int P { set { System.Action bump = () => value = 5; a = Run(bump) + value; b = Run(bump) + value; } } }",
        "Run(bump) + value")]
    // A primary constructor parameter is shared by every member of the type.
    [DataRow("public class Owner(int p) { int Bump() => p++; public int A(Owner o) => o.Bump() + p; "
        + "public int B(Owner o) => o.Bump() + p; }", "o.Bump() + p")]
    public async Task ExtractSharedExpression_ParameterWrittenElsewhere_IsRefused(string type, string expression)
    {
        var refusal = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(
            () => PreviewSharedAsync("namespace SampleLib;\n" + type + "\n", null, expression, "Helper", "private"));

        StringAssert.Contains(refusal.Message, "receive by value");
    }

    // What the selection declares is not an argument; what it only reads from outside is, range variables included.
    [TestMethod]
    [DataRow("int n = 1; var items = new[] { 1, 2 };", "string.Join(',', System.Linq.Enumerable.Where(items, x => x > n))")]
    [DataRow("int n = 1;", "new System.Func<int, int>(v => v + 1)(n)")]
    [DataRow("object o = 5; int n = 1;", "o is int i && i > n")]
    [DataRow("object o = 5; int n = 1;", "o switch { int i => i + n, _ => 0 }")]
    [DataRow("string s = \"7\"; int n = 1;", "int.TryParse(s, out var parsed) ? parsed : n")]
    // A captured name that is a keyword where it is emitted keeps its verbatim spelling.
    [DataRow("int @event = -2;", "System.Math.Abs(@event)")]
    // A nameof operand is never read: the helper takes its constant, so an unassigned variable is not passed.
    [DataRow("int n;", "nameof(n) + \"x\"")]
    [DataRow("int n = 1;", "nameof(n) + \"x\"")]
    [DataRow("string s;", "nameof(s.Length) + \"x\"")]
    [DataRow("string s;", "new System.Func<string>(() => nameof(s))()")]
    // A captured variable stays named; an argument name is not a variable.
    [DataRow("int n = 1;", "nameof(n) + n")]
    [DataRow("int n = 1;", "System.Math.Max(val1: n, val2: 0)")]
    public Task ExtractSharedExpression_SelectionBoundary_PreviewAppliesAndKeepsResult(string setup, string expression) =>
        AssertSharedKeepsResultAsync(TwoMethods($"{setup} var a = {expression}; return \"\" + a;"), expression);

    // A value inside a query is a selection within that lambda: its range variables are its captures.
    [TestMethod]
    [DataRow("from v in new[] { 1, 2 } select v + 1", "v + 1")]
    [DataRow("from v in new[] { 1, 2 } from w in new[] { 10, 20 } select v + w", "v + w")]
    [DataRow("from v in new[] { 1, 2 } from w in new[] { 10, 20 } where w > v select v + w", "v + w")]
    [DataRow("from v in new[] { 1, 2 } let w = v * 5 orderby w select System.Math.Max(v, w)", "System.Math.Max(v, w)")]
    public Task ExtractSharedExpression_QueryRangeVariables_AreCapturedAsParameters(string query, string expression) =>
        AssertSharedKeepsResultAsync(TwoMethods($"var a = {query}; return string.Join(',', a);"), expression);

    // Inside a query, lambda bodies included, `select`, `by` and `where` are keywords: the arguments and the owner
    // name at the rewritten site must stay verbatim.
    [TestMethod]
    [DataRow("from @select in new[] { -1 } select System.Math.Abs(@select)", "System.Math.Abs(@select)")]
    [DataRow("from @by in new[] { 1, 2 } where @by > 0 select @by + 1", "@by + 1")]
    [DataRow("from x in new[] { 1 } select new System.Func<int>(() => { int @where = -x; return System.Math.Abs(@where); })()",
        "System.Math.Abs(@where)")]
    public Task ExtractSharedExpression_QueryKeywordNames_StayVerbatimAtTheCallSite(string query, string expression) =>
        AssertSharedKeepsResultAsync(TwoMethods($"var a = {query}; return string.Join(',', a);"), expression);

    // A range variable named like the helper forces the owner-qualified call, through a type named by a query keyword.
    [TestMethod]
    public Task ExtractSharedExpression_QueryKeywordOwner_StaysVerbatimAtTheCallSite() =>
        AssertSharedKeepsResultAsync(
            """
            using System.Linq;
            namespace SampleLib;
            public static class Owner
            {
                public static class @select
                {
                    static string First() { return string.Join(',', from Helper in new[] { -1 } select System.Math.Abs(Helper)); }
                    static string Second() { return string.Join(',', from Helper in new[] { -2 } select System.Math.Abs(Helper)); }
                    public static string Run() => First() + Second();
                }
                public static string Run() => @select.Run();
            }
            """,
            "System.Math.Abs(Helper)");

    // In a property accessor `field` is the backing field, so a variable named @field must stay verbatim.
    [TestMethod]
    public Task ExtractSharedExpression_AccessorLocalNamedField_StaysTheLocal() =>
        AssertSharedKeepsResultAsync(
            """
            namespace SampleLib;
            public static class Owner
            {
                static int First { get { int @field = -2; return System.Math.Abs(@field); } }
                static int Second { get { int @field = -3; return System.Math.Abs(@field); } }
                public static string Run() => "" + First + Second;
            }
            """,
            "System.Math.Abs(@field)");

    // A mutating call on a range variable changes the lambda's own copy, which a helper argument would not.
    [TestMethod]
    public Task ExtractSharedExpression_MutatedStructRangeVariable_IsRefused()
    {
        const string source = """
            using System.Linq;
            namespace SampleLib;
            public struct Counter { public int N; public int Bump() => ++N; }
            public static class Owner
            {
                public static object First() => from c in new Counter[2] let a = c.Bump() + 1 select a + c.N;
                public static object Second() => from c in new Counter[2] let a = c.Bump() + 1 select a + c.N;
            }
            """;
        return AssertSharedRefusedAsync(source, "c.Bump() + 1", "receive by value");
    }

    // One helper signature cannot serve captures of different types.
    [TestMethod]
    public Task ExtractSharedExpression_RangeVariablesOfDifferentTypes_AreRefused()
    {
        const string source = """
            using System.Linq;
            namespace SampleLib;
            public static class Owner
            {
                public static object First() => from v in new[] { 1 } select v + 1;
                public static object Second() => from v in new[] { 1L } select v + 1;
            }
            """;
        return AssertSharedRefusedAsync(source, "v + 1", "provably equivalent bindings");
    }

    // The declaration would move into the helper, leaving the outer use unbound or bound to something else.
    [TestMethod]
    [DataRow("o is int i && o != null", "return \"\" + a;", "if (!a) return \"\"; return \"\" + i;")]
    [DataRow("o is int i && o != null", "if (!a) return \"\"; return \"\" + i;", "return \"\" + a;")]
    [DataRow("o is int field && o != null", "field = 3; return \"\" + a;", "field = 3; return \"\" + a;")]
    [DataRow("int.TryParse(\"1\", out var i)", "return \"\" + a + i;", "return \"\" + a + i;")]
    public Task ExtractSharedExpression_DeclarationUsedOutsideSelection_IsRefused(
        string expression, string firstRest, string secondRest)
    {
        var source = $$"""
            namespace SampleLib;
            public static class Owner
            {
                static int field;
                static string First() { object o = 1; var a = {{expression}}; {{firstRest}} }
                static string Second() { object o = 2; var a = {{expression}}; {{secondRest}} }
            }
            """;
        return AssertSharedRefusedAsync(source, expression, "declares a variable that code outside it uses");
    }

    // The helper declares its own type parameter, so its body is compared with the selection through it.
    [TestMethod]
    [DataRow("typeof(T).Name + System.Collections.Generic.Comparer<T>.Default.Compare(x, y)")]
    [DataRow("new T[] { x }.Length + x.CompareTo(y)")]
    public Task ExtractSharedExpression_MethodTypeParameter_PreviewAppliesAndKeepsResult(string expression) =>
        AssertSharedKeepsResultAsync(
            $$"""
            namespace SampleLib;
            public static class Owner
            {
                static string Both<T>(T x, T y) where T : class, System.IComparable<T>
                {
                    var a = "" + ({{expression}});
                    var b = "" + ({{expression}});
                    return a + b;
                }
                public static string Run() => Both("a", "b") + Both("b", "a");
            }
            """,
            expression);

    [TestMethod]
    public Task ExtractSharedExpression_TypeParametersOfDifferentMethods_AreRefused()
    {
        const string source = """
            namespace SampleLib;
            public static class Owner
            {
                static string First<T>() => typeof(T).Name + "x";
                static string Second<T>() => typeof(T).Name + "x";
            }
            """;
        return AssertSharedRefusedAsync(source, "typeof(T).Name + \"x\"", "provably equivalent bindings");
    }

    [TestMethod]
    public Task ExtractSharedExpression_AttributedTypeParameter_IsRefused()
    {
        const string source = """
            namespace SampleLib;
            public static class Owner
            {
                sealed class MarkAttribute : System.Attribute { }
                static string Both<[Mark] T>()
                {
                    var a = typeof(T).Name + "x";
                    var b = typeof(T).Name + "x";
                    return a + b;
                }
            }
            """;
        return AssertSharedRefusedAsync(source, "typeof(T).Name + \"x\"", "the type parameter 'T', whose attributes");
    }

    private static string TwoMethods(string body) => $$"""
        using System.Linq;
        namespace SampleLib;
        public static class Owner
        {
            static string First() { {{body}} }
            static string Second() { {{body}} }
            public static string Run() => First() + "|" + Second();
        }
        """;

    /// <summary>Previews and applies the extraction, then requires the reparsed text to compile and return what it did.</summary>
    private static async Task AssertSharedKeepsResultAsync(string source, string expression)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var path = workspace.GetPath("SampleLib", "SharedNameProbe.cs");
        await File.WriteAllTextAsync(path, source);
        var workspaceId = await workspace.LoadAsync();
        var before = await RunOwnerAsync(workspaceId, path);

        var preview = await PreviewFirstAsync(workspaceId, path, source, expression, "Helper", "private");
        var applied = await RefactoringService.ApplyRefactoringAsync(preview.PreviewToken, "test_apply", CancellationToken.None);

        Assert.IsTrue(applied.Success, "Apply must succeed.");
        Assert.AreEqual(before, await RunOwnerAsync(workspaceId, path), await File.ReadAllTextAsync(path));
    }

    /// <summary>Compiles the fixture project with <paramref name="path"/> reparsed from disk and runs <c>Owner.Run()</c>.</summary>
    private static async Task<string> RunOwnerAsync(string workspaceId, string path)
    {
        var project = WorkspaceManager.GetCurrentSolution(workspaceId).Projects.Single(p => p.Name == "SampleLib");
        var compilation = (await project.GetCompilationAsync())!;
        var tree = compilation.SyntaxTrees.Single(t => t.FilePath == path);
        var text = await File.ReadAllTextAsync(path);
        compilation = compilation.ReplaceSyntaxTree(
            tree, CSharpSyntaxTree.ParseText(text, (CSharpParseOptions)tree.Options, path));
        using var stream = new MemoryStream();
        var emitted = compilation.Emit(stream);
        Assert.IsTrue(emitted.Success,
            string.Join("; ", emitted.Diagnostics.Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)) + "\n" + text);
        var owner = Assembly.Load(stream.ToArray()).GetType("SampleLib.Owner", throwOnError: true)!;
        return (string)owner.GetMethod("Run")!.Invoke(null, null)!;
    }

    private static string StorageProbe(string setup, string expression) => $$"""
        namespace SampleLib;
        public static class Owner
        {
            static int Set(System.Span<int> s) { s[0] = 5; return 0; }
        static int Pair(System.Func<int, int> map, int first, int second) => map(second) + first;
            public static int Run()
            {
                int n = 1;
                {{setup}}
                var a = {{expression}};
                var b = {{expression}};
                return ("" + a + b).Length;
            }
        }
        public sealed class Writer(System.Func<int> write)
        {
            public int Length { get { write(); return 1; } }
            public int this[int index] => index;
            public override string ToString() { write(); return ""; }
        }
        public static class Extensions
        {
            extension(ref int value)
            {
                public int Bump() => value++;
            }
        }
        """;

    private static async Task<RefactoringPreviewDto> PreviewSharedAsync(
        string owner, string? other, string expression, string helperName, string accessibility)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var path = workspace.GetPath("SampleLib", "SharedNameProbe.cs");
        await File.WriteAllTextAsync(path, owner);
        if (other is not null)
            await File.WriteAllTextAsync(workspace.GetPath("SampleLib", "SharedNameOther.cs"), other);
        var workspaceId = await workspace.LoadAsync();
        return await PreviewFirstAsync(workspaceId, path, owner, expression, helperName, accessibility);
    }

    // Selects the first occurrence of `expression` in `source`, the text written to `path`.
    private static Task<RefactoringPreviewDto> PreviewFirstAsync(
        string workspaceId, string path, string source, string expression, string helperName, string accessibility)
    {
        var lines = source.Replace("\r\n", "\n").Split('\n');
        var line = Array.FindIndex(lines, text => text.Contains(expression, StringComparison.Ordinal));
        var column = lines[line].IndexOf(expression, StringComparison.Ordinal) + 1;
        return ExtractMethodService.PreviewExtractSharedExpressionToHelperAsync(
            workspaceId, path, line + 1, column, line + 1, column + expression.Length,
            helperName, accessibility, allowCrossFile: false, CancellationToken.None);
    }

    private async Task AssertSharedHelperNullFlowAsync(
        string source, int exampleLine, int exampleStartColumn, int exampleEndColumn,
        string helperName, string expectedParameter)
    {
        var solutionPath = CreateSampleSolutionCopy();
        var fixturePath = Path.Combine(Path.GetDirectoryName(solutionPath)!, "SampleLib", "NullFlowSharedProbe.cs");
        await File.WriteAllTextAsync(fixturePath, source);

        var loadResult = await WorkspaceManager.LoadAsync(solutionPath, CancellationToken.None);
        try
        {
            var original = await CompileCheckService.CheckAsync(
                loadResult.WorkspaceId, new CompileCheckOptions(FileFilter: fixturePath), CancellationToken.None);
            Assert.IsFalse(original.Diagnostics?.Any(d => d.Id.StartsWith("CS86", StringComparison.Ordinal)) ?? false,
                "Fixture must be warning-free before extraction.");

            var preview = await ExtractMethodService.PreviewExtractSharedExpressionToHelperAsync(
                loadResult.WorkspaceId, fixturePath,
                exampleStartLine: exampleLine, exampleStartColumn: exampleStartColumn,
                exampleEndLine: exampleLine, exampleEndColumn: exampleEndColumn,
                helperName: helperName, helperAccessibility: "private",
                allowCrossFile: false, CancellationToken.None);
            var diff = preview.Changes.Single().UnifiedDiff;
            var header = diff.Split('\n').Single(line =>
                line.StartsWith('+') && line.Contains(helperName + "(") && line.Contains("static"));
            StringAssert.Contains(header, expectedParameter,
                $"Helper parameter must be '{expectedParameter}'. Diff:\n{diff}");

            var applyResult = await RefactoringService.ApplyRefactoringAsync(
                preview.PreviewToken, "test_apply", CancellationToken.None);
            Assert.IsTrue(applyResult.Success, "Apply must succeed.");

            var compileResult = await CompileCheckService.CheckAsync(
                loadResult.WorkspaceId, new CompileCheckOptions(FileFilter: fixturePath), CancellationToken.None);
            var nullDiagnostics = compileResult.Diagnostics?
                .Where(d => d.Id.StartsWith("CS86", StringComparison.Ordinal))
                .Select(d => $"{d.Id}: {d.Message}")
                .ToList() ?? [];
            Assert.AreEqual(0, nullDiagnostics.Count,
                $"Extracted helper must compile without nullable warnings. {string.Join("; ", nullDiagnostics)}\n{diff}");
            Assert.IsTrue(compileResult.Success, "Extracted helper must compile.");
        }
        finally
        {
            WorkspaceManager.Close(loadResult.WorkspaceId);
        }
    }
}
