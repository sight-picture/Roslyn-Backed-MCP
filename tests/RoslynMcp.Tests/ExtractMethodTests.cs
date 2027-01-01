using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// Integration tests for the custom extract_method_preview / extract_method_apply pipeline.
/// Uses RefactoringProbe.cs in the sample solution as the extraction target.
/// </summary>
[TestClass]
public sealed class ExtractMethodTests : IsolatedWorkspaceTestBase
{
    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    /// <summary>
    /// Extract 3 statements (lines 13-15) from ComputeAndPrint into a new method.
    /// Verifies preview produces a diff with the new method and the call site.
    /// </summary>
    [TestMethod]
    public async Task ExtractMethod_ThreeStatements_ProducesPreviewWithNewMethod()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync();
        var filePath = workspace.GetPath("SampleLib", "RefactoringProbe.cs");

        var result = await ExtractMethodService.PreviewExtractMethodAsync(
            workspace.WorkspaceId,
            filePath,
            startLine: 13, startColumn: 9,
            endLine: 15, endColumn: 36,
            "ComputeCore",
            CancellationToken.None);

        Assert.IsNotNull(result.PreviewToken);
        Assert.IsTrue(result.Changes.Count > 0, "Expected at least one file change.");
        Assert.IsTrue(result.Description.Contains("ComputeCore"),
            "Description should mention the extracted method name.");

        // The diff should contain the new method name
        var diff = result.Changes[0].UnifiedDiff;
        Assert.IsTrue(diff.Contains("ComputeCore"),
            "Diff should contain the extracted method.");
    }

    /// <summary>
    /// Preview + apply extract method, then verify the solution compiles.
    /// </summary>
    [TestMethod]
    public async Task ExtractMethod_PreviewAndApply_CompilationSucceeds()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync();
        var filePath = workspace.GetPath("SampleLib", "RefactoringProbe.cs");

        var preview = await ExtractMethodService.PreviewExtractMethodAsync(
            workspace.WorkspaceId,
            filePath,
            startLine: 13, startColumn: 9,
            endLine: 15, endColumn: 36,
            "ComputeCore",
            CancellationToken.None);

        var applyResult = await RefactoringService.ApplyRefactoringAsync(
            preview.PreviewToken, "test_apply", CancellationToken.None);

        Assert.IsTrue(applyResult.Success, "Apply should succeed.");

        // Verify compilation
        var compileResult = await CompileCheckService.CheckAsync(
            workspace.WorkspaceId, new CompileCheckOptions(), CancellationToken.None);

        Assert.IsTrue(compileResult.Success,
            $"Compilation should succeed after extract method. Errors: " +
            $"{string.Join("; ", compileResult.Diagnostics?.Select(d => $"{d.Id}: {d.Message}") ?? [])}");
    }

    /// <summary>
    /// Extract a statement block where a variable flows out (used after selection).
    /// Verifies the extracted method has a return value.
    /// </summary>
    [TestMethod]
    public async Task ExtractMethod_WithReturnValue_ProducesReturnStatement()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync();
        var filePath = workspace.GetPath("SampleLib", "RefactoringProbe.cs");

        // Select lines 13-14: var sum = a + b; var doubled = sum * 2;
        // 'doubled' flows out (used on line 15 and returned on line 16)
        var result = await ExtractMethodService.PreviewExtractMethodAsync(
            workspace.WorkspaceId,
            filePath,
            startLine: 13, startColumn: 9,
            endLine: 14, endColumn: 31,
            "ComputeDoubled",
            CancellationToken.None);

        Assert.IsNotNull(result.PreviewToken);
        var diff = result.Changes[0].UnifiedDiff;
        Assert.IsTrue(diff.Contains("return"),
            "Diff should contain a return statement for the outflowing variable.");
    }

    [TestMethod]
    [DataRow(false, true, false, false, "string BuildExtracted")]
    [DataRow(true, true, false, false, "string? BuildExtracted")]
    [DataRow(true, false, false, false, "string BuildExtracted")]
    [DataRow(false, true, true, false, "string BuildExtracted")]
    [DataRow(false, true, false, true, "string BuildExtracted")]
    public async Task ExtractMethod_ReturnType_FollowsReturnedLocalFlowState(
        bool mayRemainNull, bool nullableEnabled, bool declaredOutsideSelection,
        bool assignNullAfterSelection, string expectedSignature)
    {
        var solutionPath = CreateSampleSolutionCopy();
        var fixturePath = Path.Combine(Path.GetDirectoryName(solutionPath)!, "SampleLib", "NullableExtractProbe.cs");
        var secondStatement = mayRemainNull
            ? "        if (flag) result = \"ready\";"
            : "        result = \"ready\";";
        var returnType = (mayRemainNull || assignNullAfterSelection) && nullableEnabled ? "string?" : "string";
        var localType = nullableEnabled ? "string?" : "string";
        var source = string.Join('\n',
            nullableEnabled ? "#nullable enable" : "#nullable disable",
            "namespace SampleLib;",
            "",
            "public class NullableExtractProbe",
            "{",
            $"    public {returnType} Build(bool flag)",
            "    {",
            declaredOutsideSelection
                ? $"        {localType} result;"
                : $"        {localType} result = null;",
            secondStatement,
            assignNullAfterSelection ? "        System.Console.WriteLine(result);" : null,
            assignNullAfterSelection ? "        result = null;" : null,
            "        return result;",
            "    }",
            "}",
            "");
        await File.WriteAllTextAsync(fixturePath, source);

        var loadResult = await WorkspaceManager.LoadAsync(solutionPath, CancellationToken.None);
        try
        {
            var preview = await ExtractMethodService.PreviewExtractMethodAsync(
                loadResult.WorkspaceId, fixturePath,
                startLine: declaredOutsideSelection ? 9 : 8, startColumn: 9,
                endLine: 9, endColumn: secondStatement.Length + 1,
                "BuildExtracted", CancellationToken.None);
            StringAssert.Contains(preview.Changes.Single().UnifiedDiff, expectedSignature);
            if (assignNullAfterSelection)
            {
                StringAssert.Contains(preview.Changes.Single().UnifiedDiff,
                    "string? result = BuildExtracted");
            }

            var applyResult = await RefactoringService.ApplyRefactoringAsync(
                preview.PreviewToken, "test_apply", CancellationToken.None);
            Assert.IsTrue(applyResult.Success);

            var compileResult = await CompileCheckService.CheckAsync(
                loadResult.WorkspaceId, new CompileCheckOptions(), CancellationToken.None);
            Assert.IsFalse(compileResult.Diagnostics?.Any(d => d.Id == "CS8603") ?? false,
                $"Extracted return introduced CS8603: {string.Join("; ", compileResult.Diagnostics?.Select(d => d.Message) ?? [])}");
            Assert.IsFalse(compileResult.Diagnostics?.Any(d => d.Id == "CS8625") ?? false,
                $"Extracted call site narrowed the local: {string.Join("; ", compileResult.Diagnostics?.Select(d => d.Message) ?? [])}");
            Assert.IsTrue(compileResult.Success,
                $"Compilation failed: {string.Join("; ", compileResult.Diagnostics?.Select(d => $"{d.Id}: {d.Message}") ?? [])}\n{preview.Changes.Single().UnifiedDiff}");
        }
        finally
        {
            WorkspaceManager.Close(loadResult.WorkspaceId);
        }
    }

    /// <summary>
    /// Reject extraction when selection contains return statements.
    /// </summary>
    [TestMethod]
    public async Task ExtractMethod_WithReturnStatement_Throws()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync();
        var filePath = workspace.GetPath("SampleLib", "RefactoringProbe.cs");

        // Select lines 13-16 including "return doubled;"
        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            ExtractMethodService.PreviewExtractMethodAsync(
                workspace.WorkspaceId,
                filePath,
                startLine: 13, startColumn: 9,
                endLine: 16, endColumn: 24,
                "BadExtract",
                CancellationToken.None));

        StringAssert.Contains(ex.Message, "return");
    }

    /// <summary>
    /// Empty method name is rejected.
    /// </summary>
    [TestMethod]
    public async Task ExtractMethod_EmptyName_Throws()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync();
        var filePath = workspace.GetPath("SampleLib", "RefactoringProbe.cs");

        await Assert.ThrowsExactlyAsync<PublicArgumentException>(() =>
            ExtractMethodService.PreviewExtractMethodAsync(
                workspace.WorkspaceId,
                filePath,
                startLine: 13, startColumn: 9,
                endLine: 14, endColumn: 31,
                "",
                CancellationToken.None));
    }

    /// <summary>
    /// extract-method-apply-var-redeclaration: when the single flowsOut variable is declared
    /// OUTSIDE the extracted region (only reassigned inside), the call site must emit a plain
    /// assignment `result = M(...)` rather than `var result = M(...)` to avoid CS0136 + CS0841.
    /// Apply must succeed and the resulting solution must compile.
    /// </summary>
    [TestMethod]
    public async Task ExtractMethod_ReassignsExistingLocal_EmitsAssignmentNotVarDecl()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync();
        var filePath = workspace.GetPath("SampleLib", "RefactoringProbe.cs");

        // ReassignedLocalScenario: lines 39-40 reassign the existing `result` local (declared on
        // line 38, OUTSIDE the selection). `result` flows IN and flows OUT, but it is NOT in
        // VariablesDeclared, so the call site must use plain assignment.
        var preview = await ExtractMethodService.PreviewExtractMethodAsync(
            workspace.WorkspaceId,
            filePath,
            startLine: 39, startColumn: 9,
            endLine: 40, endColumn: 29,
            "TransformResult",
            CancellationToken.None);

        var diff = preview.Changes[0].UnifiedDiff;
        Assert.IsTrue(diff.Contains("result=TransformResult") || diff.Contains("result = TransformResult"),
            $"Expected plain assignment 'result = TransformResult(...)' at the call site. Diff:\n{diff}");
        Assert.IsFalse(diff.Contains("var result=TransformResult") || diff.Contains("var result = TransformResult"),
            $"Must NOT emit `var result = TransformResult(...)` — that re-declares the existing local. Diff:\n{diff}");

        var applyResult = await RefactoringService.ApplyRefactoringAsync(
            preview.PreviewToken, "test_apply", CancellationToken.None);
        Assert.IsTrue(applyResult.Success, "Apply must succeed.");

        var compileResult = await CompileCheckService.CheckAsync(
            workspace.WorkspaceId, new CompileCheckOptions(), CancellationToken.None);
        Assert.IsTrue(compileResult.Success,
            $"Compilation must succeed after extract; before fix it produced CS0136 + CS0841. Errors: " +
            $"{string.Join("; ", compileResult.Diagnostics?.Select(d => $"{d.Id}: {d.Message}") ?? [])}");
    }

    /// <summary>
    /// Sanity: when the flowsOut variable IS declared inside the region (the original test case
    /// at lines 13-14 with `var doubled = sum * 2;`), the call site still uses `var x = M(...)`
    /// so we can introduce the new local. Guards against an over-correction in the previous test.
    /// </summary>
    [TestMethod]
    public async Task ExtractMethod_DeclaredAndFlowsOut_StillEmitsVarDecl()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync();
        var filePath = workspace.GetPath("SampleLib", "RefactoringProbe.cs");

        // Lines 13-14: var sum = a + b; var doubled = sum * 2;
        // `doubled` is declared inside AND flows out (used on line 15 + return).
        var preview = await ExtractMethodService.PreviewExtractMethodAsync(
            workspace.WorkspaceId,
            filePath,
            startLine: 13, startColumn: 9,
            endLine: 14, endColumn: 31,
            "ComputeDoubled",
            CancellationToken.None);

        var diff = preview.Changes[0].UnifiedDiff;
        Assert.IsTrue(diff.Contains("var doubled=ComputeDoubled") || diff.Contains("var doubled = ComputeDoubled"),
            $"Expected `var doubled = ComputeDoubled(...)` since the local is introduced by the region. Diff:\n{diff}");
    }

    /// <summary>
    /// extract-method-preview-same-block-scope-false-negative (gh #744): selecting a single
    /// multi-line if-block where `endColumn` lands on the closing `}` used to throw the
    /// "All selected statements must be in the same block scope" guard, because the old
    /// `selectionSpan.Contains(s.Span)` filter rejected the outer if-statement (its
    /// exclusive `Span.End` exceeded `selectionSpan.End`), leaving only the nested-block
    /// body children whose parent differed from any outer statements that might have been
    /// captured. The start-anchor filter restores correct collection of the outer if.
    /// </summary>
    [TestMethod]
    public async Task ExtractMethod_SingleIfBlockEndingAtClosingBrace_Succeeds()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync();
        var filePath = workspace.GetPath("SampleLib", "RefactoringProbe.cs");

        // IfBlockScenario lines 56-60: select the entire if-statement.
        //   Line 56: "        if (input > 0)"             (if keyword starts at col 9, 1-based)
        //   Line 60: "        }"                           (closing brace at col 9, 1-based)
        // `endColumn: 9` puts the selection end exactly on the `}` character —
        // the exclusive `Span.End` of the if-statement is one past `}`, so the
        // pre-fix `Contains` predicate dropped the if-statement entirely and
        // the same-block-scope guard fired the false-negative.
        var preview = await ExtractMethodService.PreviewExtractMethodAsync(
            workspace.WorkspaceId,
            filePath,
            startLine: 56, startColumn: 9,
            endLine: 60, endColumn: 10,
            "AmplifyResult",
            CancellationToken.None);

        Assert.IsNotNull(preview.PreviewToken,
            "Preview must produce a token — the if-block is a valid extraction target.");
        Assert.IsTrue(preview.Changes.Count > 0, "Expected at least one file change.");

        var diff = preview.Changes[0].UnifiedDiff;
        Assert.IsTrue(diff.Contains("AmplifyResult"),
            $"Diff should contain the extracted method name. Diff:\n{diff}");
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
    public async Task ArgumentRefusals_MethodCoordinatesAreBounded(
        int startLine, int startColumn, int endLine, int endColumn, string parameter)
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync();
        var error = await Assert.ThrowsExactlyAsync<PublicArgumentOutOfRangeException>(() =>
            ExtractMethodService.PreviewExtractMethodAsync(workspace.WorkspaceId,
                workspace.GetPath("SampleLib", "RefactoringProbe.cs"),
                startLine, startColumn, endLine, endColumn, "Extracted", CancellationToken.None));
        Assert.AreEqual(parameter, error.ParamName);
        StringAssert.Contains(error.PublicMessage, parameter);
        StringAssert.Contains(error.PublicMessage, "1");
    }

    [TestMethod]
    [DataRow(15, 9, 13, 9, "startLine")]
    [DataRow(13, 10, 13, 9, "startColumn")]
    public async Task ArgumentRefusals_MethodReversedSpanNamesStart(
        int startLine, int startColumn, int endLine, int endColumn, string parameter)
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync();
        var error = await Assert.ThrowsExactlyAsync<PublicArgumentException>(() =>
            ExtractMethodService.PreviewExtractMethodAsync(workspace.WorkspaceId, workspace.GetPath("SampleLib", "RefactoringProbe.cs"),
                startLine, startColumn, endLine, endColumn, "Extracted", CancellationToken.None));
        Assert.AreEqual(parameter, error.ParamName);
    }

    [TestMethod]
    public async Task ArgumentRefusals_MethodEqualSpanRetainsDownstreamRefusal()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync();
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            ExtractMethodService.PreviewExtractMethodAsync(workspace.WorkspaceId,
                workspace.GetPath("SampleLib", "RefactoringProbe.cs"),
                13, 9, 13, 9, "Extracted", CancellationToken.None));
    }

    [TestMethod]
    public async Task ArgumentRefusals_MethodLineLengthPlusOneIsValid()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync();
        var path = workspace.GetPath("SampleLib", "RefactoringProbe.cs");
        var text = Microsoft.CodeAnalysis.Text.SourceText.From(await File.ReadAllTextAsync(path));
        var preview = await ExtractMethodService.PreviewExtractMethodAsync(workspace.WorkspaceId,
            path, 13, 9, 15, text.Lines[14].Span.Length + 1, "Extracted", CancellationToken.None);
        Assert.IsNotNull(preview.PreviewToken);
    }

    /// <summary>
    /// extract-method-input-null-flow: an extracted parameter's emitted nullability follows the
    /// entry flow state of the moved code (R1 narrows proven non-null inputs, R2 keeps nullable inputs
    /// nullable, widening a non-null declaration that is null-tested on entry). Each row proves one
    /// mechanism; <c>assertWarningFree</c> also compiles the applied result and requires zero CS86xx.
    /// Body lines are split on '\n' and indented under <c>Run</c>; the region is body lines
    /// <c>firstBodyLine..lastBodyLine</c>.
    /// </summary>
    [TestMethod]
    // Acceptance: `var x = F() ?? throw` leaves x non-null; base emits `string? x` (CS8602).
    [DataRow("#nullable enable", "public class NullFlowProbe", "",
        "var x = F() ?? throw new System.InvalidOperationException();\nSystem.Console.WriteLine(x.Length);",
        2, 2, "string x", true)]
    // R2 guard: an unguarded nullable input stays nullable.
    [DataRow("#nullable enable", "public class NullFlowProbe", "string? s",
        "System.Console.WriteLine(s?.Length);", 1, 1, "string? s", true)]
    // Widening: non-null declaration, null-tested on entry; base emits `string s` (CS8604 at the call site).
    [DataRow("#nullable enable", "public class NullFlowProbe", "string s",
        "if (s is null) System.Console.WriteLine(\"n\");\nSystem.Console.WriteLine(s?.Length);",
        2, 2, "string? s", true)]
    // Written exclusion: a guarded nullable local that the region assigns null stays `string?`
    // (without the exclusion it becomes `string` and `s = null` raises CS8600).
    [DataRow("#nullable enable", "public class NullFlowProbe", "string? s",
        "if (s is null) return;\nSystem.Console.WriteLine(s);\ns = null;", 2, 3, "string? s", true)]
    // Entry state, not first-reference state: the loop re-test reads MaybeNull; entry is NotNull.
    // Signature only: the original already warns on the loop re-test.
    [DataRow("#nullable enable", "public class NullFlowProbe", "string? s",
        "if (s is null) return;\nfor (var i = 0; i < 2; i++)\n{\n    if (s == null) System.Console.WriteLine(\"n\");\n}",
        2, 5, "string s", false)]
    // Type-parameter narrowing: `T? v` guarded, `l.Add(v)`; base emits `T? v` (CS8604).
    [DataRow("#nullable enable", "public class NullFlowProbe<T>", "System.Collections.Generic.List<T> l, T? v",
        "if (v is null) return;\nl.Add(v);", 2, 2, "T v", true)]
    // No widening: unconstrained `T` is MaybeNull after a null test and must stay `T`.
    [DataRow("#nullable enable", "public class NullFlowProbe<T>", "System.Collections.Generic.List<T> l, T v",
        "if (v is null) System.Console.WriteLine(\"n\");\nl.Add(v);", 2, 2, "T v", true)]
    // Constraint gate: `class?` does not license widening; `T v` stays.
    [DataRow("#nullable enable", "public class NullFlowProbe<T> where T : class?", "System.Collections.Generic.List<T> l, T v",
        "if (v is null) System.Console.WriteLine(\"n\");\nl.Add(v);", 2, 2, "T v", true)]
    // Constraint chain: `T : U` with unconstrained or `class?` `U` is not proven non-null.
    [DataRow("#nullable enable", "public class NullFlowProbe<T, U> where T : U", "System.Collections.Generic.List<T> l, T v",
        "if (v is null) System.Console.WriteLine(\"n\");\nl.Add(v);", 2, 2, "T v", true)]
    [DataRow("#nullable enable", "public class NullFlowProbe<T, U> where T : U where U : class?", "System.Collections.Generic.List<T> l, T v",
        "if (v is null) System.Console.WriteLine(\"n\");\nl.Add(v);", 2, 2, "T v", true)]
    // A chain ending in a non-null constraint still widens.
    [DataRow("#nullable enable", "public class NullFlowProbe<T, U> where T : U where U : class", "T v",
        "if (v is null) System.Console.WriteLine(\"n\");\nSystem.Console.WriteLine(v?.ToString());",
        2, 2, "T? v", true)]
    // Constraint-type widening: `where T : Stream` (non-null constraint type) null-tested, `v?.ToString()`; base emits `T v` (CS8604).
    [DataRow("#nullable enable", "public class NullFlowProbe<T> where T : System.IO.Stream", "T v",
        "if (v is null) System.Console.WriteLine(\"n\");\nSystem.Console.WriteLine(v?.ToString());",
        2, 2, "T? v", true)]
    // Oblivious (None) annotation is untouched even when null-tested.
    [DataRow("#nullable disable", "public class NullFlowProbe", "string s",
        "if (s is null) System.Console.WriteLine(\"n\");\nSystem.Console.WriteLine(s?.Length);", 2, 2, "string s", true)]
    // By-reference, no widening: `ref` matches nullability both ways, so the declared type is kept and the argument
    // suppressed; a `ref string? s` parameter raises CS8601 at the call.
    [DataRow("#nullable enable", "public class NullFlowProbe", "ref string s",
        "if (s == null) System.Console.WriteLine(\"n\");\nSystem.Console.WriteLine(s);", 2, 2, "ref string s", true)]
    // By-reference, narrowing kept: a guarded `ref string?` needs `ref string` or the moved dereference raises CS8602.
    [DataRow("#nullable enable", "public class NullFlowProbe", "ref string? s",
        "if (s is null) return;\nSystem.Console.WriteLine(s.Length);", 2, 2, "ref string s", true)]
    public async Task ExtractMethod_InputNullFlow_EmitsEntryStateParameterType(
        string nullableDirective, string classHeader, string parameters, string body,
        int firstBodyLine, int lastBodyLine, string expectedParameter, bool assertWarningFree)
    {
        var solutionPath = CreateSampleSolutionCopy();
        var fixturePath = Path.Combine(Path.GetDirectoryName(solutionPath)!, "SampleLib", "NullFlowProbe.cs");
        var bodyLines = body.Split('\n').Select(line => "        " + line).ToList();
        var lines = new List<string>
        {
            nullableDirective,
            "namespace SampleLib;",
            "",
            classHeader,
            "{",
            $"    private static {(nullableDirective.Contains("disable") ? "string" : "string?")} F() => \"v\";",
            $"    public void Run({parameters})",
            "    {",
        };
        lines.AddRange(bodyLines);
        lines.Add("    }");
        lines.Add("}");
        lines.Add("");
        await File.WriteAllTextAsync(fixturePath, string.Join('\n', lines));

        var loadResult = await WorkspaceManager.LoadAsync(solutionPath, CancellationToken.None);
        try
        {
            if (assertWarningFree)
            {
                var original = await CompileCheckService.CheckAsync(
                    loadResult.WorkspaceId, new CompileCheckOptions(FileFilter: fixturePath), CancellationToken.None);
                Assert.IsFalse(original.Diagnostics?.Any(d => d.Id.StartsWith("CS86", StringComparison.Ordinal)) ?? false,
                    "Fixture must be warning-free before extraction.");
            }

            var preview = await ExtractMethodService.PreviewExtractMethodAsync(
                loadResult.WorkspaceId, fixturePath,
                startLine: 8 + firstBodyLine, startColumn: 9,
                endLine: 8 + lastBodyLine, endColumn: bodyLines[lastBodyLine - 1].Length + 1,
                "Extracted", CancellationToken.None);
            var diff = preview.Changes.Single().UnifiedDiff;
            var header = diff.Split('\n').Single(line => line.StartsWith('+') && line.Contains("void Extracted("));
            StringAssert.Contains(header, expectedParameter,
                $"Extracted parameter must be '{expectedParameter}'. Diff:\n{diff}");

            if (!assertWarningFree) return;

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
                $"Extracted result must compile without nullable warnings. {string.Join("; ", nullDiagnostics)}\n{diff}");
            Assert.IsTrue(compileResult.Success, "Extracted result must compile.");
        }
        finally
        {
            WorkspaceManager.Close(loadResult.WorkspaceId);
        }
    }

    [TestMethod]
    [DataRow(
        "await System.Threading.Tasks.Task.Delay(1);\nSystem.Console.WriteLine(x);",
        1, 1, "async Task Extracted(", "await Extracted(")]
    [DataRow(
        "var v = await System.Threading.Tasks.Task.FromResult(x + 1);\nSystem.Console.WriteLine(v);",
        1, 1, "async Task<int> Extracted(", "var v = await Extracted(x);")]
    public async Task ExtractMethod_AwaitExpression_WithoutTasksUsing_EmitsAsyncTaskAndAwaitedCall(
        string body, int firstBodyLine, int lastBodyLine,
        string expectedSignatureFragment, string expectedCallFragment)
    {
        var bodyLines = body.Split('\n').Select(line => "        " + line).ToList();
        var lines = new List<string>
        {
            "namespace SampleLib;",
            "",
            "public class AsyncExtractProbe",
            "{",
            "    public async System.Threading.Tasks.Task RunAsync(int x)",
            "    {",
        };
        lines.AddRange(bodyLines);
        lines.Add("    }");
        lines.Add("}");
        lines.Add("");

        var (diff, compileResult) = await RunExtractAndCompileAsync(
            "AsyncExtractProbe.cs",
            string.Join('\n', lines),
            startLine: 6 + firstBodyLine,
            startColumn: 9,
            endLine: 6 + lastBodyLine,
            endColumn: bodyLines[lastBodyLine - 1].Length + 1,
            "Extracted");

        StringAssert.Contains(diff, expectedSignatureFragment, $"Expected '{expectedSignatureFragment}'. Diff:\n{diff}");
        StringAssert.Contains(diff, expectedCallFragment, $"Expected '{expectedCallFragment}'. Diff:\n{diff}");
        Assert.IsTrue(compileResult.Success,
            $"Extracted async method must compile. Errors: {FormatDiagnostics(compileResult)}\n{diff}");
    }

    [TestMethod]
    [DataRow(
        "await foreach (var item in items)\n{\n    System.Console.WriteLine(item);\n}",
        1, 4, "async Task Extracted(")]
    [DataRow(
        "await using var d = new AsyncDisposableProbe();\nSystem.Console.WriteLine(d);",
        1, 2, "async Task Extracted(")]
    [DataRow(
        "await using (var d = new AsyncDisposableProbe())\n{\n    System.Console.WriteLine(d);\n}",
        1, 4, "async Task Extracted(")]
    public async Task ExtractMethod_AwaitForeachAndAwaitUsing_EmitsAsyncTask(
        string body, int firstBodyLine, int lastBodyLine, string expectedSignature)
    {
        var bodyLines = body.Split('\n').Select(line => "        " + line).ToList();
        var source = string.Join('\n',
            new[]
            {
                "using System;",
                "using System.Collections.Generic;",
                "using System.Threading.Tasks;",
                "namespace SampleLib;",
                "",
                "public sealed class AsyncDisposableProbe : IAsyncDisposable",
                "{",
                "    public ValueTask DisposeAsync() => ValueTask.CompletedTask;",
                "}",
                "",
                "public class AsyncStatementProbe",
                "{",
                "    public async Task RunAsync(IAsyncEnumerable<int> items)",
                "    {",
            }.Concat(bodyLines).Concat(new[]
            {
                "    }",
                "}",
                "",
            }));

        var (diff, compileResult) = await RunExtractAndCompileAsync(
            "AsyncStatementProbe.cs",
            source,
            startLine: 14 + firstBodyLine,
            startColumn: 9,
            endLine: 14 + lastBodyLine,
            endColumn: bodyLines[lastBodyLine - 1].Length + 1,
            "Extracted");

        StringAssert.Contains(diff, expectedSignature, $"Expected '{expectedSignature}'. Diff:\n{diff}");
        StringAssert.Contains(diff, "await Extracted(", $"Expected awaited call site. Diff:\n{diff}");
        Assert.IsTrue(compileResult.Success,
            $"Extracted await foreach/using must compile. Errors: {FormatDiagnostics(compileResult)}\n{diff}");
    }

    [TestMethod]
    public async Task ExtractMethod_AwaitOnlyInNestedLambdaAndLocalFunction_StaysSync()
    {
        var source = string.Join('\n',
            "using System;",
            "using System.Threading.Tasks;",
            "namespace SampleLib;",
            "",
            "public class NestedAsyncProbe",
            "{",
            "    public void Run()",
            "    {",
            "        Func<Task> fn = async () => await Task.CompletedTask;",
            "        async Task LocalAsync() { await Task.CompletedTask; }",
            "        _ = LocalAsync();",
            "        _ = fn;",
            "    }",
            "}",
            "");

        var (diff, compileResult) = await RunExtractAndCompileAsync(
            "NestedAsyncProbe.cs",
            source,
            startLine: 9,
            startColumn: 9,
            endLine: 11,
            endColumn: 26,
            "BuildCallbacks");

        Assert.IsFalse(diff.Contains("async Task BuildCallbacks", StringComparison.Ordinal),
            $"Nested lambda/local function await must not make extracted method async. Diff:\n{diff}");
        Assert.IsFalse(diff.Contains("await BuildCallbacks", StringComparison.Ordinal),
            $"Sync extracted method must not be awaited at call site. Diff:\n{diff}");
        Assert.IsTrue(compileResult.Success,
            $"Extracted sync method with nested async must compile. Errors: {FormatDiagnostics(compileResult)}\n{diff}");
    }

    [TestMethod]
    [DataRow(false, "s.X = 42;", "s = Extracted(s);")]
    [DataRow(false, "s.Mutate();", "s = Extracted(s);")]
    [DataRow(true, "await System.Threading.Tasks.Task.Yield();\ns.X = 42;", "s = await Extracted(s);")]
    [DataRow(true, "await System.Threading.Tasks.Task.Yield();\ns.Mutate();", "s = await Extracted(s);")]
    public async Task ExtractMethod_StructLocalMutatedInPlace_PreservesMutationAndCompiles(
        bool isAsync, string mutationBody, string expectedCallSite)
    {
        var mutationLines = mutationBody.Split('\n').Select(line => "        " + line).ToList();
        var methodHeader = isAsync
            ? "    public async System.Threading.Tasks.Task<int> RunAsync()"
            : "    public int Run()";
        var source = string.Join('\n',
            new[]
            {
                "namespace SampleLib;",
                "",
                "public struct CounterStruct",
                "{",
                "    public int X;",
                "    public int Y;",
                "    public void Mutate() { X += 10; }",
                "}",
                "",
                "public class StructMutationProbe",
                "{",
                methodHeader,
                "    {",
                "        var s = new CounterStruct { X = 1, Y = 99 };",
            }.Concat(mutationLines).Concat(new[]
            {
                "        return s.X + s.Y;",
                "    }",
                "}",
                "",
            }));

        var (diff, compileResult) = await RunExtractAndCompileAsync(
            "StructMutationProbe.cs",
            source,
            startLine: 15,
            startColumn: 9,
            endLine: 14 + mutationLines.Count,
            endColumn: mutationLines[^1].Length + 1,
            "Extracted");

        StringAssert.Contains(diff, "return s;", $"Extracted method must return mutated struct. Diff:\n{diff}");
        StringAssert.Contains(diff, expectedCallSite, $"Expected '{expectedCallSite}'. Diff:\n{diff}");
        Assert.IsTrue(compileResult.Success,
            $"Extracted struct mutation must compile. Errors: {FormatDiagnostics(compileResult)}\n{diff}");
    }

    [TestMethod]
    public async Task ExtractMethod_SameNamedTypesAcrossNamespaces_InsertsIntoSelectionType()
    {
        var source = string.Join('\n',
            "namespace SampleLib.First",
            "{",
            "    public class Box",
            "    {",
            "        public int FirstOnly => 1;",
            "    }",
            "}",
            "",
            "namespace SampleLib.Second",
            "{",
            "    public class Box",
            "    {",
            "        private readonly int _secondOnly = 2;",
            "        public int Run()",
            "        {",
            "            var value = _secondOnly + 3;",
            "            return value;",
            "        }",
            "    }",
            "}",
            "");

        var (diff, compileResult) = await RunExtractAndCompileAsync(
            "SameNameNamespaceProbe.cs",
            source,
            startLine: 16,
            startColumn: 13,
            endLine: 16,
            endColumn: 41,
            "ComputeValue");

        Assert.IsTrue(compileResult.Success,
            $"Method must be inserted into SampleLib.Second.Box so _secondOnly resolves. Errors: {FormatDiagnostics(compileResult)}\n{diff}");
    }

    [TestMethod]
    public async Task ExtractMethod_SameNamedTypesDifferentGenericArity_InsertsIntoSelectionType()
    {
        var source = string.Join('\n',
            "namespace SampleLib;",
            "",
            "public class Box<T>",
            "{",
            "    public int GenericOnly => 1;",
            "}",
            "",
            "public class Box",
            "{",
            "    private readonly int _nonGenericOnly = 2;",
            "    public int Run()",
            "    {",
            "        var value = _nonGenericOnly + 3;",
            "        return value;",
            "    }",
            "}",
            "");

        var (diff, compileResult) = await RunExtractAndCompileAsync(
            "SameNameGenericProbe.cs",
            source,
            startLine: 13,
            startColumn: 9,
            endLine: 13,
            endColumn: 41,
            "ComputeValue");

        Assert.IsTrue(compileResult.Success,
            $"Method must be inserted into non-generic Box so _nonGenericOnly resolves. Errors: {FormatDiagnostics(compileResult)}\n{diff}");
    }

    [TestMethod]
    public async Task ExtractMethod_NestedSameNamedType_InsertsIntoInnerSelectionType()
    {
        var source = string.Join('\n',
            "namespace SampleLib;",
            "",
            "public class Box",
            "{",
            "    public int TopLevelOnly => 1;",
            "}",
            "",
            "public class Outer",
            "{",
            "    public class Box",
            "    {",
            "        private readonly int _innerOnly = 2;",
            "        public int Run()",
            "        {",
            "            var value = _innerOnly + 3;",
            "            return value;",
            "        }",
            "    }",
            "}",
            "");

        var (diff, compileResult) = await RunExtractAndCompileAsync(
            "SameNameNestedProbe.cs",
            source,
            startLine: 15,
            startColumn: 13,
            endLine: 15,
            endColumn: 40,
            "ComputeValue");

        Assert.IsTrue(compileResult.Success,
            $"Method must be inserted into Outer.Box so _innerOnly resolves. Errors: {FormatDiagnostics(compileResult)}\n{diff}");
    }

    [TestMethod]
    public async Task ExtractMethod_AsyncReturningRefStruct_ReturnsGuidanceMessageEmptyEnvelope()
    {
        var source = string.Join('\n',
            "using System;",
            "using System.Threading.Tasks;",
            "namespace SampleLib;",
            "",
            "public class AsyncRefStructProbe",
            "{",
            "    public async Task RunAsync()",
            "    {",
            "        await Task.Yield();",
            "        Span<int> span = stackalloc int[1];",
            "        _ = span.Length;",
            "    }",
            "}",
            "");

        var solutionPath = CreateSampleSolutionCopy();
        var fixturePath = Path.Combine(Path.GetDirectoryName(solutionPath)!, "SampleLib", "AsyncRefStructProbe.cs");
        await File.WriteAllTextAsync(fixturePath, source);

        var loadResult = await WorkspaceManager.LoadAsync(solutionPath, CancellationToken.None);
        try
        {
            var preview = await ExtractMethodService.PreviewExtractMethodAsync(
                loadResult.WorkspaceId, fixturePath,
                startLine: 9, startColumn: 9,
                endLine: 10, endColumn: 43,
                "Extracted", CancellationToken.None);

            Assert.AreEqual(string.Empty, preview.PreviewToken);
            Assert.AreEqual(0, preview.Changes.Count);
            Assert.IsNotNull(preview.GuidanceMessage);
            StringAssert.Contains(preview.GuidanceMessage, "ref struct");
        }
        finally
        {
            WorkspaceManager.Close(loadResult.WorkspaceId);
        }
    }

    [TestMethod]
    public async Task ExtractMethod_SelectionStartingMidStatement_Refuses()
    {
        // Break it guards: the partly selected statement silently stays behind and only the later ones move.
        var source = Probe(
            "    public void Run()",
            "    {",
            "        System.Console.WriteLine(1);",
            "        System.Console.WriteLine(2);",
            "    }");
        var lines = source.Split('\n');
        var first = Array.FindIndex(lines, line => line.Trim() == "System.Console.WriteLine(1);");

        var preview = await PreviewFixtureAsync(
            "Probe.cs", source,
            first + 1, lines[first].IndexOf("Console", StringComparison.Ordinal) + 1,
            first + 2, lines[first + 1].Length + 1,
            "Extracted",
            (preview, _, _) => Task.FromResult(preview));

        Assert.AreEqual(string.Empty, preview.PreviewToken, string.Join('\n', preview.Changes.Select(c => c.UnifiedDiff)));
        Assert.IsNotNull(preview.GuidanceMessage);
        StringAssert.Contains(preview.GuidanceMessage, "starts inside a statement");
    }

    [TestMethod]
    public async Task ExtractMethod_UsingDeclarationWithLaterStatements_Refuses()
    {
        // Break it guards: moving the declaration alone disposes the resource when the new method returns,
        // before the later statements that still run inside the original scope.
        var source = Probe(
            "    public void Run()",
            "    {",
            "        using var stream = new System.IO.MemoryStream();",
            "        System.Console.WriteLine(1);",
            "    }");

        await AssertExtractionRefusedAsync(
            source,
            "using var stream = new System.IO.MemoryStream();",
            "using var stream = new System.IO.MemoryStream();",
            "'stream'");
    }

    [TestMethod]
    public async Task ExtractMethod_GuardedMemberOutsideSelection_Refuses()
    {
        // Break it guards: the null guard stays in the caller, so the moved dereference of the field
        // compiles in the new method with a new CS8602.
        var source = Probe(
            "#nullable enable",
            "    private string? _name;",
            "",
            "    public void Run()",
            "    {",
            "        if (_name is null) return;",
            "        System.Console.WriteLine(_name.Length);",
            "    }");

        await AssertExtractionRefusedAsync(
            source,
            "System.Console.WriteLine(_name.Length);",
            "System.Console.WriteLine(_name.Length);",
            "CS8602");
    }

    [TestMethod]
    [DataRow(
        "    public void Run()\n    {\n        int Twice(int v) => v * 2;\n        System.Console.WriteLine(Twice(1));\n    }",
        "System.Console.WriteLine(Twice(1));",
        "the local function 'Twice'")]
    [DataRow(
        "    private int count;\n\n    public void Run()\n    {\n        int count = 0;\n        count = 5;\n    }",
        "count = 5;",
        "the local 'count'")]
    [DataRow(
        "    public void Run(int value)\n    {\n        const int Limit = 5;\n        switch (value) { case Limit: System.Console.WriteLine(value); break; }\n    }",
        "switch (value) { case Limit: System.Console.WriteLine(value); break; }",
        "CS9135")]
    public async Task ExtractMethod_UncarriedLocalSymbol_Refuses(string members, string selectedLine, string expectedGuidance)
    {
        // Break it guards: the new method cannot see the declaration, so the name fails to bind there
        // or, when a member has the same name, silently binds to that member. A constant is carried in as a
        // parameter, which is refused where the moved code needs it to stay constant.
        await AssertExtractionRefusedAsync(Probe(members), selectedLine, selectedLine, expectedGuidance);
    }

    [TestMethod]
    [DataRow(
        "    private int count;\n\n    public void Run(int count)\n    {\n        count = 5;\n    }",
        "count = 5;",
        "the parameter 'count'")]
    [DataRow(
        "    private int count;\n\n    public void Run()\n    {\n        System.Action<int> reset = count =>\n        {\n            count = 5;\n        };\n        reset(1);\n    }",
        "count = 5;",
        "the parameter 'count'")]
    public async Task ExtractMethod_UncarriedParameter_Refuses(string members, string selectedLine, string expectedGuidance)
    {
        // Break it guards: data flow reports no input for a write-only parameter, so the name binds to the
        // same-named field in the new method and compiles with changed behavior.
        await AssertExtractionRefusedAsync(Probe(members), selectedLine, selectedLine, expectedGuidance);
    }

    [TestMethod]
    // The type parameter appears in the body only, with constraints that need a qualified, annotated type.
    [DataRow(
        "    public void Run<T>(T seed) where T : class, System.IComparable<T>?\n    {\n        T? local = default(T);\n        System.Console.WriteLine(local?.CompareTo(seed));\n    }",
        "T? local = default(T);", "System.Console.WriteLine(local?.CompareTo(seed));",
        "Extracted<T>(seed);", "where T : class, System.IComparable<T>?")]
    // The type parameter appears in the signature only, and its constraint names an outer one.
    [DataRow(
        "    public void Run<U>(U u)\n    {\n        void Inner<T>(T x) where T : U\n        {\n            var y = x;\n            System.Console.WriteLine(y);\n        }\n\n        Inner(u);\n    }",
        "var y = x;", "System.Console.WriteLine(y);",
        "Extracted<U, T>(x);", "where T : U")]
    // A nested type of the same name must not take the place of the type parameter.
    [DataRow(
        "    private class T { }\n\n    public void Run<T>()\n    {\n        System.Console.WriteLine(typeof(T));\n    }",
        "System.Console.WriteLine(typeof(T));", "System.Console.WriteLine(typeof(T));",
        "Extracted<T>();", "Extracted<T>()")]
    // A generic local function that moves with the selection keeps its own type parameter.
    [DataRow(
        "    public void Run()\n    {\n        void Log<V>(V v) => System.Console.WriteLine(v);\n        Log(1);\n    }",
        "void Log<V>(V v) => System.Console.WriteLine(v);", "Log(1);",
        "Extracted();", "void Extracted()")]
    public async Task ExtractMethod_MethodTypeParameters_AreCarriedAndCompile(
        string members, string firstLine, string lastLine, string expectedCall, string expectedDeclaration)
    {
        // Break it guards: a method type parameter is not in scope in the sibling method, so the new method
        // must declare it, with its constraints, and the call must pass it.
        var source = "#nullable enable\n" + Probe(members);
        var lines = source.Split('\n');
        var first = Array.FindIndex(lines, line => line.Trim() == firstLine);
        var last = Array.FindLastIndex(lines, line => line.Trim() == lastLine);

        var (diff, compileResult) = await RunExtractAndCompileAsync(
            "Probe.cs", source, startLine: first + 1, startColumn: lines[first].IndexOf(firstLine, StringComparison.Ordinal) + 1,
            endLine: last + 1, endColumn: lines[last].Length + 1, "Extracted");

        StringAssert.Contains(diff, expectedCall, $"Diff:\n{diff}");
        StringAssert.Contains(diff, expectedDeclaration, $"Diff:\n{diff}");
        Assert.IsTrue(compileResult.Success, $"Errors: {FormatDiagnostics(compileResult)}\n{diff}");
    }

    [TestMethod]
    public async Task ExtractMethod_MutatedStructTypeParameter_KeepsRuntimeBehavior()
    {
        // Break it guards: a value-type type parameter passed by value loses the mutation the selection makes.
        const string selectedLine = "c.Bump();";
        var source = Probe(
            "    private interface IBump { void Bump(); int Get(); }",
            "    private struct Counter : IBump { private int _n; public void Bump() => _n++; public int Get() => _n; }",
            "    private static int Act<T>(T c) where T : struct, IBump",
            "    {",
            "        " + selectedLine,
            "        return c.Get();",
            "    }",
            "    public static int Run() => Act(new Counter());");
        var lines = source.Split('\n');
        var line = Array.FindIndex(lines, candidate => candidate.Trim() == selectedLine);

        var actual = await PreviewFixtureAsync(
            "Probe.cs", source, line + 1, 9, line + 1, lines[line].Length + 1, "Extracted",
            async (preview, workspaceId, _) =>
            {
                Assert.AreNotEqual(string.Empty, preview.PreviewToken, preview.GuidanceMessage);
                var applyResult = await RefactoringService.ApplyRefactoringAsync(
                    preview.PreviewToken, "test_apply", CancellationToken.None);
                Assert.IsTrue(applyResult.Success, "Apply must succeed.");
                return await CompiledFixtureRunner.RunAsync(
                    WorkspaceManager.GetCurrentSolution(workspaceId), "SampleLib.Probe");
            });

        Assert.AreEqual(1, actual);
    }

    [TestMethod]
    public async Task ExtractMethod_AttributedTypeParameter_Refuses()
    {
        // Break it guards: the new method would drop the attribute and with it the contract it states.
        var source = Probe(
            "    private sealed class MarkAttribute : System.Attribute { }",
            "    public void Run<[Mark] T>()",
            "    {",
            "        System.Console.WriteLine(typeof(T));",
            "    }");
        await AssertExtractionRefusedAsync(
            source, "System.Console.WriteLine(typeof(T));", "System.Console.WriteLine(typeof(T));",
            "the type parameter 'T', whose attributes");
    }

    [TestMethod]
    [DataRow("public class Probe(int total)", "total = 5;")]
    [DataRow("public class Probe", "Run(count: 1);")]
    public async Task ExtractMethod_NameVisibleFromSiblingMember_ExtractsAndCompiles(string classHeader, string statement)
    {
        // Break it guards: a primary-constructor parameter and a named-argument label are legal in a sibling
        // member and must not be refused as uncarried parameters.
        var source = string.Join('\n',
            "namespace SampleLib;",
            "",
            classHeader,
            "{",
            "    public void Run(int count = 0)",
            "    {",
            "        " + statement,
            "    }",
            "}",
            "");

        var (diff, compileResult) = await RunExtractAndCompileAsync(
            "Probe.cs", source, startLine: 7, startColumn: 9, endLine: 7, endColumn: 9 + statement.Length, "Extracted");

        StringAssert.Contains(diff, "Extracted();", $"Diff:\n{diff}");
        Assert.IsTrue(compileResult.Success, $"Errors: {FormatDiagnostics(compileResult)}\n{diff}");
    }

    [TestMethod]
    [DataRow(
        "public void Run()\n    {\n        ref var first = ref _values[0];\n        first++;\n    }",
        "first++;",
        "'first'")]
    [DataRow(
        "public void Run()\n    {\n        ref readonly var first = ref _values[0];\n        _values[0]++; System.Console.WriteLine(first);\n    }",
        "_values[0]++; System.Console.WriteLine(first);",
        "'first'")]
    [DataRow(
        "public void Run(in int seed)\n    {\n        _values[0]++; System.Console.WriteLine(seed);\n    }",
        "_values[0]++; System.Console.WriteLine(seed);",
        "'seed'")]
    [DataRow(
        "public void Run()\n    {\n        ref var first = ref _values[0];\n        first++;\n    }",
        "ref var first = ref _values[0];",
        "'first'")]
    public async Task ExtractMethod_ByReferenceVariableCrossingTheSelection_Refuses(string method, string selectedLine, string expectedGuidance)
    {
        // Break it guards: a ref local or in parameter crossing into or out of the new method by value compiles
        // but loses writes through the reference, or reads the value as it was before the call.
        // Four rows: write, ref readonly read, in parameter and flow-out are distinct input classes.
        var source = Probe("    private readonly int[] _values = new int[1];", "", "    " + method);
        await AssertExtractionRefusedAsync(source, selectedLine, selectedLine, expectedGuidance);
    }

    [TestMethod]
    [DataRow("ref int p", "", "_f++; _seen = p;", "_f = 1; Act(ref _f);", 2)]
    [DataRow("ref int p", "", "p = 5; Record();", "_f = 1; Act(ref _f);", 5)]
    [DataRow("out int p", "", "p = 5; Record();", "_f = 1; Act(out _f);", 5)]
    [DataRow("out int p", "p = 1;", "p++; Record();", "Act(out _f);", 2)]
    [DataRow("ref Counter p", "", "p.Bump(); Record();", "Act(ref _c);", 1)]
    public async Task ExtractMethod_ByReferenceParameter_KeepsRuntimeBehavior(
        string parameter, string before, string selectedLine, string call, int expected)
    {
        // Break it guards: a ref or out parameter copied by value reads the storage as it was before the call, or
        // writes it late or never. Five rows: read, write-only, out, out read after write and struct mutation are
        // distinct ways the new method has to receive the parameter.
        var source = Probe(
            "    private struct Counter { public int N; public void Bump() => N++; }",
            "    private static Counter _c;",
            "    private static int _f, _seen;",
            "    private static void Record() => _seen = _f + _c.N;",
            "    private static void Act(" + parameter + ")",
            "    {",
            "        " + before,
            "        " + selectedLine,
            "    }",
            "    public static int Run()",
            "    {",
            "        " + call,
            "        return _seen;",
            "    }");
        var lines = source.Split('\n');
        var line = Array.FindIndex(lines, candidate => candidate.Trim() == selectedLine);

        var actual = await PreviewFixtureAsync(
            "Probe.cs", source, line + 1, 9, line + 1, lines[line].Length + 1, "Extracted",
            async (preview, workspaceId, _) =>
            {
                Assert.AreNotEqual(string.Empty, preview.PreviewToken, preview.GuidanceMessage);
                var applyResult = await RefactoringService.ApplyRefactoringAsync(
                    preview.PreviewToken, "test_apply", CancellationToken.None);
                Assert.IsTrue(applyResult.Success, "Apply must succeed.");
                return await CompiledFixtureRunner.RunAsync(
                    WorkspaceManager.GetCurrentSolution(workspaceId), "SampleLib.Probe");
            });

        Assert.AreEqual(expected, actual);
    }

    [TestMethod]
    public async Task ExtractMethod_RefReassignedByReferenceParameter_Refuses()
    {
        // Break it guards: passed by reference, only the new method's alias would move; the result compiles while the
        // caller keeps writing the old storage.
        var source = Probe(
            "    private static int _g;",
            "",
            "    public void Run(ref int p)",
            "    {",
            "        p = ref _g; p = 1;",
            "        p = 2;",
            "    }");

        await AssertExtractionRefusedAsync(source, "p = ref _g; p = 1;", "p = ref _g; p = 1;", "ref-assigns the parameter 'p'");
    }

    [TestMethod]
    // Captured by a lambda or local function that writes it, or that reads it while the selection writes it.
    [DataRow("int n = 0; System.Action inc = () => n++;", "inc(); _seen = n;", "return _seen;", 1)]
    [DataRow("int n = 0; void Inc() => n++; System.Action inc = Inc;", "inc(); _seen = n;", "return _seen;", 1)]
    [DataRow("var s = new Counter(); System.Func<int> g = () => s.N;", "s.Bump(); _seen = g();", "return _seen;", 1)]
    [DataRow("int n = 0; System.Func<int> g = () => n;", "n = n + 5; _seen = g();", "return _seen + n * 100;", 505)]
    [DataRow("System.Action inc = () => seed++;", "inc(); _seen = seed;", "return _seen;", 1)]
    [DataRow("var s = new Counter(); System.Func<int> g = () => s.N;", "s.RefBump(); _seen = g();", "return _seen;", 1)]
    [DataRow("var s = new Counter(); System.Func<int> g = () => s.N;", "s[0] = 5; _seen = g();", "return _seen;", 5)]
    // Mutation through a type-parameter receiver, which data flow does not report as an output.
    [DataRow("var s = new T(); System.Func<int> g = () => s.Get();", "s.Bump(); _seen = g();", "return _seen;", 1)]
    [DataRow("var s = new T();", "s.Bump();", "return s.Get();", 1)]
    [DataRow("var s = new T();", "s?.Bump();", "return s.Get();", 1)]
    [DataRow("var s = new T(); for (var i = 0; i < 2; i++) {", "s.Bump(); _seen = s.Get();", "} return _seen;", 2)]
    // Other writes data flow does not report: a member, `?.` or `!` write through a type parameter, a struct event.
    [DataRow("var s = new T();", "s.P = 3;", "return s.Get();", 3)]
    [DataRow("var s = new T();", "s?.P = 3;", "return s.Get();", 3)]
    [DataRow("var s = new T();", "s!.P = 3;", "return s.Get();", 3)]
    [DataRow("var s = new Counter();", "s.Changed += () => { };", "return s.HasHandler() ? 1 : 0;", 1)]
    // Copies that cannot differ keep extracting.
    // An `in` argument cannot write, so this `foreach` variable never has to be passed by reference.
    [DataRow("foreach (var s in new Counter[1]) {", "_seen = Peek(in s.N) + 1;", "_seen += s.N; } return _seen;", 1)]
    // A span element lives outside the span, so this `foreach` variable never has to be passed by reference.
    [DataRow("foreach (var span in new Spans()) {", "span[0] = 3;", "_seen += span[0]; } return _seen;", 3)]
    [DataRow("int n = 1; n = 2;", "System.Func<int> g = () => n; _seen = g();", "return _seen;", 2)]
    [DataRow("var min = 1;", "_seen = System.Array.FindAll(new[] { 1, 2, 3 }, x => x > min).Length;", "return _seen;", 2)]
    [DataRow("for (var i = 0; i < 3; i++) { var n = i; n = n + 1;", "System.Func<int> g = () => n; _seen += g();", "} return _seen;", 6)]
    [DataRow("foreach (var item in new T[1]) {", "_seen += item.ToString().Length > 0 ? 1 : 0;", "} return _seen;", 1)]
    [DataRow("foreach (var item in new T[1]) { if (item.Get() > 9) continue;", "_seen += item.ToString().Length > 0 ? 1 : 0;", "} return _seen;", 1)]
    [DataRow("using (var item = new T()) {", "_seen += item.ToString().Length > 0 ? 1 : 0;", "} return _seen;", 1)]
    // A closure that cannot exist or run while the selection executes does not share the copy.
    [DataRow("int limit;", "limit = 5;", "return System.Array.FindAll(new[] { 1, 6, 7 }, x => x > limit).Length;", 2)]
    [DataRow("int parsed;", "int.TryParse(\"5\", out parsed);", "return System.Array.FindAll(new[] { 6 }, x => x > parsed).Length;", 1)]
    [DataRow("int total;", "total = seed + 3;", "System.Func<int> g = () => total; return g();", 3)]
    [DataRow("int n; int Get() => n;", "n = 5;", "return Get();", 5)]
    // A closure that can: created by a local function declared later, on an earlier loop pass, or run afterwards.
    [DataRow("int n = 0; var g = Make();", "n = n + 5; _seen = g();", "return _seen; System.Func<int> Make() => () => n;", 5)]
    [DataRow("System.Func<int> g = null; var n = 0; for (var i = 0; i < 2; i++) {", "n = n + 5; if (g != null) _seen = g();", "g ??= () => n; } return _seen;", 10)]
    [DataRow("var s = new T(); int Get() => s.Get();", "s.Bump();", "return Get();", 1)]
    // Nullable<T>.ToString() runs on the stored value, not on a copy.
    [DataRow("Counter? n = new Counter();", "n.ToString();", "return n.GetValueOrDefault().N;", 1)]
    public async Task ExtractMethod_CapturedOrMutatedVariable_KeepsRuntimeBehavior(
        string before, string selectedLine, string after, int expected)
    {
        // Break it guards: a variable copied by value into the new method reads stale storage or drops a write. The
        // rows for copies that cannot differ, and for closures that cannot run during the selection, guard the opposite
        // break: refusing or re-wiring a copy that behaves like the original.
        var source = SharedStorageProbe("public static int Run() => Host<Counter>.M(0);", "int M(int seed)", before, selectedLine, after);
        await AssertExtractionKeepsResultAsync(source, selectedLine, expected);
    }

    [TestMethod]
    // A write through a pointer does not write the pointer, which here cannot be passed by reference.
    [DataRow("var a = new int[1]; fixed (int* p = a) {", "p[0] = 1;", "a[0] += p[0] - 1; } return a[0];", 1)]
    // A fixed-size buffer is typed as a pointer but lives inside the struct, so the struct is written.
    [DataRow("var h = new Holder { Seed = 1 };", "h.Items[0] = h.Seed;", "return h.Items[0];", 1)]
    public async Task ExtractMethod_WriteThroughPointerType_KeepsRuntimeBehavior(
        string before, string selectedLine, string after, int expected)
    {
        var source = string.Join('\n',
            "namespace SampleLib;",
            "",
            "public static unsafe class Probe",
            "{",
            "    internal struct Holder { public fixed int Items[1]; public int Seed; }",
            "    public static int Run()",
            "    {",
            "        " + before,
            "        " + selectedLine,
            "        " + after,
            "    }",
            "}",
            "");

        await AssertExtractionKeepsResultAsync(source, selectedLine, expected);
    }

    /// <summary>Extracts <paramref name="selectedLine"/>, applies the preview and runs the result.</summary>
    private async Task AssertExtractionKeepsResultAsync(string source, string selectedLine, int expected)
    {
        var lines = source.Split('\n');
        var line = Array.FindIndex(lines, candidate => candidate.Trim() == selectedLine);

        var actual = await PreviewFixtureAsync(
            "Probe.cs", source, line + 1, 9, line + 1, lines[line].Length + 1, "Extracted",
            async (preview, workspaceId, _) =>
            {
                Assert.AreNotEqual(string.Empty, preview.PreviewToken, preview.GuidanceMessage);
                var applyResult = await RefactoringService.ApplyRefactoringAsync(
                    preview.PreviewToken, "test_apply", CancellationToken.None);
                Assert.IsTrue(applyResult.Success, "Apply must succeed.");
                return await CompiledFixtureRunner.RunAsync(
                    WorkspaceManager.GetCurrentSolution(workspaceId), "SampleLib.Probe");
            });

        Assert.AreEqual(expected, actual);
    }

    [TestMethod]
    [DataRow("int M()", "int n = 1;", "System.Func<int> g = () => n; _seen = g();", "n = 7; return _seen;", "CS1628")]
    [DataRow("int M()", "for (var i = 0; i < 2; i++) {", "if (System.Array.Exists(new[] { 1 }, x => x == i)) _seen++;", "} return _seen;", "CS1628")]
    [DataRow("int M()", "", "int n = 0; _later = () => n++;", "_later(); return n;", "'n' is declared in the selection")]
    [DataRow("async System.Threading.Tasks.Task M()", "int n = 0; System.Action inc = () => n++;",
        "inc(); await System.Threading.Tasks.Task.Yield(); _seen = n;", "", "CS1988")]
    [DataRow("int M()", "foreach (var item in new T[1]) {", "item.Bump();", "_seen += item.Get(); } return _seen;", "CS1657")]
    [DataRow("int M()", "using (var item = new T()) {", "item.Bump();", "} return _seen;", "CS1657")]
    [DataRow("int M()", "int n = 0; F(); n = 7; return _later(); void F() {", "_later = () => n;", "}", "the local 'n'")]
    public async Task ExtractMethod_SharedVariableThatCannotPassByReference_Refuses(
        string methodHeader, string before, string selectedLine, string after, string expectedGuidance)
    {
        // Break it guards: the variable is still shared with a closure, loop or Dispose, and a by-value copy would
        // compile with changed behavior where a reference is not allowed. The last row pins an earlier refusal that
        // a local function hoisted above a later write relies on.
        var source = SharedStorageProbe("", methodHeader, before, selectedLine, after);
        await AssertExtractionRefusedAsync(source, selectedLine, selectedLine, expectedGuidance);
    }

    private static string SharedStorageProbe(string run, string methodHeader, string before, string selectedLine, string after) =>
        string.Join('\n',
            "namespace SampleLib;",
            "",
            "public static class Probe",
            "{",
            "    internal interface IBump : System.IDisposable { void Bump(); int Get(); int P { get; set; } }",
            "    internal struct Counter : IBump",
            "    {",
            "        public int N;",
            "        public void Bump() => N++;",
            "        public override string ToString() { N++; return \"Counter\"; }",
            "        public int Get() => N;",
            "        public void Dispose() { }",
            "        public int this[int index] { get => N; set => N = value; }",
            "        public int P { get => N; set => N = value; }",
            "        public event System.Action Changed;",
            "        public bool HasHandler() => Changed != null;",
            "    }",
            "    internal sealed class Spans",
            "    {",
            "        private readonly int[] _items = new int[1];",
            "        private int _passes;",
            "        public Spans GetEnumerator() => this;",
            "        public bool MoveNext() => _passes++ == 0;",
            "        public System.Span<int> Current => _items;",
            "    }",
            "    " + run,
            "    private static class Host<T> where T : IBump, new()",
            "    {",
            "        private static int _seen;",
            "        private static System.Func<int> _later;",
            "        internal static " + methodHeader,
            "        {",
            "        " + before,
            "        " + selectedLine,
            "        " + after,
            "        }",
            "    }",
            "    private static void RefBump(this ref Counter counter) => counter.N++;",
            "    private static int Peek(in int value) => value;",
            "}",
            "");

    [TestMethod]
    [DataRow("const int Limit = 5;", "const int Doubled = Limit * 2; System.Console.WriteLine(Doubled);")]
    [DataRow("int Twice(int value) => value * 2;", "System.Console.WriteLine(Twice(1));")]
    public async Task ExtractMethod_InnerDeclarationUsedOnlyAfter_StaysInCallerAndCompiles(string declaration, string laterUse)
    {
        // Break it guards: moving a local function that only later statements use leaves them unbound, and returning
        // a moved constant turns it into a local that later constant expressions cannot use.
        var source = Probe(
            "    public void Run()",
            "    {",
            "        " + declaration,
            "        System.Console.WriteLine(0);",
            "        " + laterUse,
            "    }");

        var (diff, compileResult) = await RunExtractAndCompileAsync(
            "Probe.cs", source, startLine: 7, startColumn: 9, endLine: 8, endColumn: 9 + "System.Console.WriteLine(0);".Length, "Extracted");

        Assert.IsTrue(compileResult.Success, $"Errors: {FormatDiagnostics(compileResult)}\n{diff}");
    }

    [TestMethod]
    [DataRow(
        "const int Limit = 5;\n        System.Console.WriteLine(Limit);\n        System.Console.WriteLine(Limit + 1);",
        "const int Limit = 5;",
        "System.Console.WriteLine(Limit);",
        "declares 'Limit'")]
    [DataRow(
        "int total;\n        System.Console.WriteLine(0);\n        total = 1;",
        "int total;",
        "System.Console.WriteLine(0);",
        "declares 'total'")]
    [DataRow(
        "const int Limit = 5;\n        System.Console.WriteLine(Limit);",
        "const int Limit = 5;",
        "const int Limit = 5;",
        "only declarations")]
    public async Task ExtractMethod_InnerDeclarationThatCannotMove_Refuses(
        string body, string firstLine, string lastLine, string expectedGuidance)
    {
        // Break it guards: a declaration needed on both sides of the call, or a selection with nothing left to
        // move, has no faithful extraction.
        var source = Probe("    public void Run()", "    {", "        " + body, "    }");

        await AssertExtractionRefusedAsync(source, firstLine, lastLine, expectedGuidance);
    }

    [TestMethod]
    [DataRow("public struct Probe", "public readonly void Run()", "private readonly void Extracted()")]
    [DataRow("public readonly struct Probe", "public void Run()", "private void Extracted()")]
    public async Task ExtractMethod_ReadOnlyStructMember_ExtractsAndCompiles(
        string typeHeader, string methodHeader, string expectedSignature)
    {
        // Break it guards: a mutable method called from a readonly member copies `this` (CS8656), which the
        // compile gate refuses. A readonly struct already makes every member readonly.
        var source = string.Join('\n',
            "namespace SampleLib;",
            "",
            typeHeader,
            "{",
            "    " + methodHeader,
            "    {",
            "        System.Console.WriteLine(1);",
            "    }",
            "}",
            "");

        var (diff, compileResult) = await RunExtractAndCompileAsync(
            "Probe.cs", source, startLine: 7, startColumn: 9, endLine: 7, endColumn: 9 + "System.Console.WriteLine(1);".Length, "Extracted");

        StringAssert.Contains(diff, expectedSignature, $"Diff:\n{diff}");
        Assert.IsTrue(compileResult.Success, $"Errors: {FormatDiagnostics(compileResult)}\n{diff}");
        Assert.IsFalse(compileResult.Diagnostics?.Any(d => d.Id == "CS8656") ?? false, diff);
    }

    // A variable named by a keyword keeps its verbatim spelling in the parameter, the argument and the returned local.
    [TestMethod]
    [DataRow("public static void Run(int @event)", "System.Console.WriteLine(@event);", "")]
    [DataRow("public static int Run()", "var @class = 1;", "return @class;")]
    [DataRow("public static int Run()", "int @class; @class = 1;", "return @class;")]
    [DataRow("public static int Run(int @class)", "@class = @class + 1;", "return @class;")]
    [DataRow("public static async System.Threading.Tasks.Task Run(int @await)",
        "await System.Threading.Tasks.Task.Delay(@await);", "")]
    // A call site inside a query (here in a lambda body) treats query keywords as keywords.
    [DataRow("public static object Run(int @where)\n    {\n        return from x in new[] { 1 } select new System.Func<int>(() =>",
        "System.Console.WriteLine(@where);", "return x; })();")]
    [DataRow("public static object Run()\n    {\n        return from x in new[] { 1 } select new System.Func<int>(() =>",
        "var @by = 1;", "return x + @by; })();")]
    public async Task ExtractMethod_KeywordNamedVariables_StayVerbatimAndCompile(string header, string selected, string rest)
    {
        var source = Probe("    " + header, "    {", "        " + selected, "        " + rest, "    }");

        var line = Array.FindIndex(source.Split('\n'), text => text.Trim() == selected) + 1;

        await PreviewFixtureAsync(
            "Probe.cs", source, startLine: line, startColumn: 9, endLine: line, endColumn: 9 + selected.Length, "Extracted",
            async (preview, workspaceId, fixturePath) =>
            {
                Assert.AreNotEqual(string.Empty, preview.PreviewToken, preview.GuidanceMessage);
                var applied = await RefactoringService.ApplyRefactoringAsync(
                    preview.PreviewToken, "test_apply", CancellationToken.None);
                Assert.IsTrue(applied.Success, "Apply must succeed.");

                // The in-memory tree holds the generated tokens; only reparsed text shows a lost verbatim prefix.
                var project = WorkspaceManager.GetCurrentSolution(workspaceId).Projects.Single(p => p.Name == "SampleLib");
                var compilation = (await project.GetCompilationAsync())!;
                var tree = compilation.SyntaxTrees.Single(t => t.FilePath == fixturePath);
                var text = await File.ReadAllTextAsync(fixturePath);
                var reparsed = compilation.ReplaceSyntaxTree(tree, Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(
                    text, (Microsoft.CodeAnalysis.CSharp.CSharpParseOptions)tree.Options, fixturePath));
                var errors = reparsed.GetDiagnostics()
                    .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error
                        && d.Location.SourceTree?.FilePath == fixturePath)
                    .ToList();
                Assert.AreEqual(0, errors.Count, string.Join("; ", errors) + "\n" + text);
                return true;
            });
    }

    private static string Probe(params string[] members) =>
        string.Join('\n', new[] { "namespace SampleLib;", "", "public class Probe", "{" }.Concat(members).Append("}").Append(""));

    /// <summary>Selects from the line reading <paramref name="firstLine"/> through the next one reading <paramref name="lastLine"/>.</summary>
    private async Task AssertExtractionRefusedAsync(string source, string firstLine, string lastLine, string expectedGuidance)
    {
        var lines = source.Split('\n');
        var first = Array.FindIndex(lines, line => line.Trim() == firstLine);
        Assert.IsTrue(first >= 0, $"Fixture has no line '{firstLine}'.");
        var last = Array.FindIndex(lines, first, line => line.Trim() == lastLine);
        Assert.IsTrue(last >= 0, $"Fixture has no line '{lastLine}'.");

        var preview = await PreviewFixtureAsync(
            "Probe.cs", source,
            first + 1, lines[first].Length - lines[first].TrimStart().Length + 1,
            last + 1, lines[last].Length + 1,
            "Extracted",
            (preview, _, _) => Task.FromResult(preview));

        Assert.AreEqual(string.Empty, preview.PreviewToken, string.Join('\n', preview.Changes.Select(c => c.UnifiedDiff)));
        Assert.AreEqual(0, preview.Changes.Count);
        Assert.IsNotNull(preview.GuidanceMessage);
        StringAssert.Contains(preview.GuidanceMessage, expectedGuidance);
    }

    /// <summary>Previews an extraction over <paramref name="source"/> in an isolated solution copy that stays loaded for <paramref name="inspect"/>.</summary>
    private async Task<TResult> PreviewFixtureAsync<TResult>(
        string fileName,
        string source,
        int startLine,
        int startColumn,
        int endLine,
        int endColumn,
        string methodName,
        Func<RefactoringPreviewDto, string, string, Task<TResult>> inspect)
    {
        var solutionPath = CreateSampleSolutionCopy();
        var fixturePath = Path.Combine(Path.GetDirectoryName(solutionPath)!, "SampleLib", fileName);
        await File.WriteAllTextAsync(fixturePath, source);
        // Pointer fixtures need the project to allow unsafe code.
        if (source.Contains("unsafe ", StringComparison.Ordinal))
        {
            var projectPath = Path.Combine(Path.GetDirectoryName(solutionPath)!, "SampleLib", "SampleLib.csproj");
            var project = System.Xml.Linq.XDocument.Load(projectPath);
            project.Root!.Add(new System.Xml.Linq.XElement(
                "PropertyGroup", new System.Xml.Linq.XElement("AllowUnsafeBlocks", "true")));
            project.Save(projectPath);
        }

        var loadResult = await WorkspaceManager.LoadAsync(solutionPath, CancellationToken.None);
        try
        {
            var preview = await ExtractMethodService.PreviewExtractMethodAsync(
                loadResult.WorkspaceId, fixturePath,
                startLine, startColumn, endLine, endColumn,
                methodName, CancellationToken.None);
            return await inspect(preview, loadResult.WorkspaceId, fixturePath);
        }
        finally
        {
            WorkspaceManager.Close(loadResult.WorkspaceId);
        }
    }

    private Task<(string Diff, CompileCheckDto CompileResult)> RunExtractAndCompileAsync(
        string fileName,
        string source,
        int startLine,
        int startColumn,
        int endLine,
        int endColumn,
        string methodName) =>
        PreviewFixtureAsync(
            fileName, source, startLine, startColumn, endLine, endColumn, methodName,
            async (preview, workspaceId, fixturePath) =>
            {
                var diff = preview.Changes.Single().UnifiedDiff;

                var applyResult = await RefactoringService.ApplyRefactoringAsync(
                    preview.PreviewToken, "test_apply", CancellationToken.None);
                Assert.IsTrue(applyResult.Success, "Apply must succeed.");

                var compileResult = await CompileCheckService.CheckAsync(
                    workspaceId, new CompileCheckOptions(FileFilter: fixturePath), CancellationToken.None);
                return (diff, compileResult);
            });

    private static string FormatDiagnostics(CompileCheckDto compileResult)
        => string.Join("; ", compileResult.Diagnostics?.Select(d => $"{d.Id}: {d.Message}") ?? []);
}
