using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;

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
        //   Line 56: "        if (result > 0)"            (if keyword starts at col 9, 1-based)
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
}
