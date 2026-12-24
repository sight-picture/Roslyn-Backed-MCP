using System.Text;
using System.Xml.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Services;

namespace RoslynMcp.Tests;

/// <summary>
/// Regression coverage for <c>semantic-edit-with-compile-check-wrapper</c>:
/// <c>apply_text_edit</c> and <c>apply_multi_file_edit</c> accept <c>verify</c> +
/// <c>autoRevertOnError</c> parameters. The verify pass runs <c>compile_check</c>
/// scoped to the one project the edit can affect (the whole solution when linked owners or
/// dependent projects exist) and filters pre-existing errors out
/// via a pre-vs-post fingerprint diff, so pre-existing errors are never attributed
/// to the current call. <c>autoRevertOnError=true</c> triggers a single-shot revert
/// through the same snapshot slot the call captured.
/// </summary>
[TestClass]
public sealed class ApplyTextEditVerifyTests : IsolatedWorkspaceTestBase
{
    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    // ------------------------------------------------------------------
    // Default-path preservation: verify omitted → no Verification field.
    // ------------------------------------------------------------------

    [TestMethod]
    public async Task ApplyTextEdit_VerifyFalse_OmitsVerificationField()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync(CancellationToken.None);
        var workspaceId = workspace.WorkspaceId;
        var dogFilePath = workspace.GetPath("SampleLib", "Dog.cs");

        var originalText = await File.ReadAllTextAsync(dogFilePath, CancellationToken.None);
        var edit = AppendCommentEdit(originalText, "// verify-false probe");

        var result = await EditService.ApplyTextEditsAsync(
            workspaceId,
            dogFilePath,
            new[] { edit }, "apply_text_edit", CancellationToken.None,
            skipSyntaxCheck: false,
            verify: false,
            autoRevertOnError: false);

        Assert.IsTrue(result.Success, "Edit with verify=false must apply cleanly.");
        Assert.IsNull(result.Verification, "Default path must not attach a Verification field.");

        var afterEdit = await File.ReadAllTextAsync(dogFilePath, CancellationToken.None);
        StringAssert.Contains(afterEdit, "// verify-false probe");
    }

    // ------------------------------------------------------------------
    // verify=true + clean edit → Verification.Status == "clean".
    // ------------------------------------------------------------------

    [TestMethod]
    public async Task ApplyTextEdit_VerifyTrue_CleanEdit_ReturnsStatusClean()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync(CancellationToken.None);
        var workspaceId = workspace.WorkspaceId;
        var dogFilePath = workspace.GetPath("SampleLib", "Dog.cs");

        var originalText = await File.ReadAllTextAsync(dogFilePath, CancellationToken.None);
        var edit = AppendCommentEdit(originalText, "// clean-verify probe");

        var result = await EditService.ApplyTextEditsAsync(
            workspaceId,
            dogFilePath,
            new[] { edit }, "apply_text_edit", CancellationToken.None,
            skipSyntaxCheck: false,
            verify: true,
            autoRevertOnError: false);

        Assert.IsTrue(result.Success);
        Assert.IsNotNull(result.Verification, "verify=true must populate the Verification field.");
        Assert.AreEqual("clean", result.Verification!.Status);
        Assert.AreEqual(0, result.Verification.NewDiagnostics.Count);
        Assert.IsNull(result.Verification.ProjectFilter,
            "SampleLib has dependent projects, so verify must not narrow to SampleLib alone.");
    }

    [TestMethod]
    public async Task ApplyTextEdit_VerifyTrue_LeafProjectEdit_ScopesToThatProject()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync(CancellationToken.None);
        var programPath = workspace.GetPath("SampleApp", "Program.cs");
        var originalText = await File.ReadAllTextAsync(programPath, CancellationToken.None);

        var result = await EditService.ApplyTextEditsAsync(
            workspace.WorkspaceId,
            programPath,
            [AppendCommentEdit(originalText, "// leaf-project probe")],
            "apply_text_edit", CancellationToken.None,
            verify: true);

        Assert.IsNotNull(result.Verification);
        Assert.AreEqual("clean", result.Verification.Status);
        Assert.AreEqual("SampleApp", result.Verification.ProjectFilter,
            "A project with no dependents and no linked sharers keeps the single-project scope.");
    }

    // ------------------------------------------------------------------
    // An edit that compiles in its own project but breaks a dependent or a
    // linked sharer must be seen by verify and reverted.
    // ------------------------------------------------------------------

    [TestMethod]
    [DataRow("apply_text_edit", "dependent")]
    [DataRow("apply_multi_file_edit", "dependent")]
    // Which sharer resolves the path depends on project load order, so the linked file is broken
    // once for each sharer: one direction is always outside the resolved project.
    [DataRow("apply_text_edit", "linked-breaks-linker")]
    [DataRow("apply_multi_file_edit", "linked-breaks-linker")]
    [DataRow("apply_text_edit", "linked-breaks-declaring")]
    [DataRow("apply_multi_file_edit", "linked-breaks-declaring")]
    public async Task VerifyTrue_BreakOutsideEditedProject_IsCaughtAndReverted(string toolName, string breakage)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        string editedPath;
        string benignPath;
        string find;
        string replacement;
        if (breakage == "dependent")
        {
            // SampleApp calls AnimalFormatter.FormatAll; SampleLib itself does not.
            editedPath = workspace.GetPath("SampleLib", "AnimalFormatter.cs");
            benignPath = workspace.GetPath("SampleLib", "Dog.cs");
            find = "FormatAll(";
            replacement = "FormatEvery(";
        }
        else
        {
            // Declared in the leaf SampleApp and linked into an unrelated project: SampleLib exists only
            // for SampleApp, LinkerOnly only for Linker.
            editedPath = workspace.GetPath("SampleApp", "Linked.cs");
            // The benign batch leg stays in the sharer the break still compiles in, so the batch alone
            // does not already span both sharers.
            benignPath = breakage == "linked-breaks-linker"
                ? workspace.GetPath("SampleApp", "Program.cs")
                : workspace.GetPath("Linker", "LinkerOnly.cs");
            find = "=> 1;";
            replacement = breakage == "linked-breaks-linker"
                ? "=> new SampleLib.Dog().Name.Length;"
                : "=> new LinkerOnly().Value;";
            await File.WriteAllTextAsync(
                editedPath,
                "namespace Linked;\n\npublic static class Probe\n{\n    public static int Value => 1;\n}\n");
            AddProjectToCopiedSolution(workspace.RootPath, "Linker", "net10.0");
            var linkerPath = workspace.GetPath("Linker", "Linker.csproj");
            var linker = XDocument.Load(linkerPath);
            linker.Root!.Add(new XElement("ItemGroup",
                new XElement("Compile", new XAttribute("Include", "../SampleApp/Linked.cs"))));
            linker.Save(linkerPath);
            await File.WriteAllTextAsync(
                workspace.GetPath("Linker", "LinkerOnly.cs"),
                "public sealed class LinkerOnly\n{\n    public int Value => 1;\n}\n");
            await RestoreWorkspaceAsync(workspace);
        }

        await workspace.LoadAsync(CancellationToken.None);
        var originalText = await File.ReadAllTextAsync(editedPath, CancellationToken.None);
        var lines = originalText.Split('\n');
        var line = Array.FindIndex(lines, candidate => candidate.Contains(find, StringComparison.Ordinal));
        Assert.IsTrue(line >= 0, $"Fixture drift: '{find}' not found.");
        var column = lines[line].IndexOf(find, StringComparison.Ordinal) + 1;
        var breakingEdit = new TextEditDto(line + 1, column, line + 1, column + find.Length, replacement);

        VerifyOutcomeDto? verification;
        if (toolName == "apply_text_edit")
        {
            verification = (await EditService.ApplyTextEditsAsync(
                workspace.WorkspaceId, editedPath, [breakingEdit], toolName, CancellationToken.None,
                verify: true, autoRevertOnError: true)).Verification;
        }
        else
        {
            var benignText = await File.ReadAllTextAsync(benignPath, CancellationToken.None);
            verification = (await EditService.ApplyMultiFileTextEditsAsync(
                workspace.WorkspaceId,
                [
                    new FileEditsDto(benignPath, [AppendCommentEdit(benignText, "// benign leg")]),
                    new FileEditsDto(editedPath, [breakingEdit]),
                ],
                toolName, CancellationToken.None,
                verify: true, autoRevertOnError: true)).Verification;
        }

        Assert.IsNotNull(verification);
        Assert.AreEqual("reverted", verification.Status);
        Assert.IsTrue(verification.NewDiagnostics.Count > 0);
        Assert.AreEqual(originalText, await File.ReadAllTextAsync(editedPath, CancellationToken.None));
    }

    // ------------------------------------------------------------------
    // verify=true + compile error + autoRevertOnError=false →
    // Status == "errors_introduced"; file on disk still has the bad edit.
    // ------------------------------------------------------------------

    [TestMethod]
    public async Task ApplyTextEdit_VerifyTrue_CompileError_NoAutoRevert_PreservesBrokenState()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync(CancellationToken.None);
        var workspaceId = workspace.WorkspaceId;
        var dogFilePath = workspace.GetPath("SampleLib", "Dog.cs");

        var originalText = await File.ReadAllTextAsync(dogFilePath, CancellationToken.None);

        // Break Speak's return expression with an undefined symbol. Syntax-valid
        // (so the pre-apply syntax check passes), but compile-invalid (so the verify
        // pass MUST flag it as a new error).
        var edit = ReplaceSpeakReturnEdit(originalText, "UndefinedSymbolForCompileError");

        var result = await EditService.ApplyTextEditsAsync(
            workspaceId,
            dogFilePath,
            new[] { edit }, "apply_text_edit", CancellationToken.None,
            skipSyntaxCheck: false,
            verify: true,
            autoRevertOnError: false);

        Assert.IsTrue(result.Success, "Core apply should succeed — the edit is syntactically valid.");
        Assert.IsNotNull(result.Verification);
        Assert.AreEqual("errors_introduced", result.Verification!.Status);
        Assert.IsTrue(result.Verification.NewDiagnostics.Count > 0,
            "Verification must list at least one new compile diagnostic.");

        // File on disk should still have the broken edit (no auto-revert).
        var afterEdit = await File.ReadAllTextAsync(dogFilePath, CancellationToken.None);
        StringAssert.Contains(afterEdit, "UndefinedSymbolForCompileError");

        // The undo snapshot still carries the pre-edit state so the caller can
        // manually call revert_last_apply.
        var undoEntry = UndoService.GetLastOperation(workspaceId);
        Assert.IsNotNull(undoEntry, "Undo snapshot must remain so the caller can revert manually.");
    }

    // ------------------------------------------------------------------
    // verify=true + compile error + autoRevertOnError=true →
    // Status == "reverted"; file on disk matches original byte-for-byte.
    // ------------------------------------------------------------------

    [TestMethod]
    public async Task ApplyTextEdit_VerifyTrue_CompileError_AutoRevert_RollsBackEdit()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync(CancellationToken.None);
        var workspaceId = workspace.WorkspaceId;
        var dogFilePath = workspace.GetPath("SampleLib", "Dog.cs");

        var originalText = await File.ReadAllTextAsync(dogFilePath, CancellationToken.None);
        var edit = ReplaceSpeakReturnEdit(originalText, "UndefinedSymbolForRevertPath");

        var result = await EditService.ApplyTextEditsAsync(
            workspaceId,
            dogFilePath,
            new[] { edit }, "apply_text_edit", CancellationToken.None,
            skipSyntaxCheck: false,
            verify: true,
            autoRevertOnError: true);

        Assert.IsTrue(result.Success, "Core apply should still report Success=true — the rollback is recorded in Verification.");
        Assert.IsNotNull(result.Verification);
        Assert.AreEqual("reverted", result.Verification!.Status);
        Assert.IsTrue(result.Verification.NewDiagnostics.Count > 0);

        // File on disk must match the original byte-for-byte — the auto-revert
        // used the same undo slot this call captured.
        var afterRevert = await File.ReadAllTextAsync(dogFilePath, CancellationToken.None);
        Assert.AreEqual(originalText, afterRevert,
            "After auto-revert, Dog.cs must match the original byte-for-byte.");
        Assert.IsFalse(afterRevert.Contains("UndefinedSymbolForRevertPath", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------
    // Pre-vs-post filter: a compile error left in place by a PRIOR call
    // (autoRevertOnError=false) must NOT cause a later benign call's
    // verify to report "errors_introduced" — the filter treats that
    // error as pre-existing.
    // ------------------------------------------------------------------

    [TestMethod]
    public async Task ApplyTextEdit_VerifyTrue_DoesNotFlagPreExistingErrors()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync(CancellationToken.None);
        var workspaceId = workspace.WorkspaceId;
        var dogFilePath = workspace.GetPath("SampleLib", "Dog.cs");
        var catFilePath = workspace.GetPath("SampleLib", "Cat.cs");

        // Call 1: break Cat.cs with an undefined symbol. verify=false so the broken
        // state is left in place; no auto-revert.
        var originalCat = await File.ReadAllTextAsync(catFilePath, CancellationToken.None);
        var catEdit = ReplaceSpeakReturnEdit(originalCat, "PreExistingErrorMarker");
        var call1 = await EditService.ApplyTextEditsAsync(
            workspaceId, catFilePath, new[] { catEdit }, "apply_text_edit", CancellationToken.None,
            skipSyntaxCheck: false, verify: false, autoRevertOnError: false);
        Assert.IsTrue(call1.Success);
        Assert.IsNull(call1.Verification, "Sanity: call 1 should not have a Verification field.");

        // Sanity: workspace now has at least one compile error.
        var baselineCheck = await CompileCheckService.CheckAsync(
            workspaceId,
            new CompileCheckOptions(ProjectFilter: "SampleLib", SeverityFilter: "error", Limit: 50),
            CancellationToken.None);
        Assert.IsTrue(baselineCheck.ErrorCount > 0,
            "Pre-existing error baseline must be non-zero for this test to be meaningful.");

        // Call 2: benign edit to Dog.cs with verify=true AND autoRevertOnError=true.
        // The pre-existing error from call 1 must NOT be attributed to call 2, so
        // the verify outcome should be "clean" and the file should keep the edit.
        var originalDog = await File.ReadAllTextAsync(dogFilePath, CancellationToken.None);
        var dogEdit = AppendCommentEdit(originalDog, "// benign-in-broken-workspace");
        var call2 = await EditService.ApplyTextEditsAsync(
            workspaceId, dogFilePath, new[] { dogEdit }, "apply_text_edit", CancellationToken.None,
            skipSyntaxCheck: false, verify: true, autoRevertOnError: true);

        Assert.IsTrue(call2.Success);
        Assert.IsNotNull(call2.Verification);
        Assert.AreEqual("clean", call2.Verification!.Status,
            "Pre-existing errors from call 1 must be filtered out of call 2's verify outcome.");
        Assert.IsTrue(call2.Verification.PreErrorCount > 0,
            "PreErrorCount must reflect the pre-existing errors so the caller can inspect them.");

        // Dog edit survives — the benign edit was not auto-reverted.
        var afterCall2 = await File.ReadAllTextAsync(dogFilePath, CancellationToken.None);
        StringAssert.Contains(afterCall2, "// benign-in-broken-workspace");
    }

    // ------------------------------------------------------------------
    // apply_multi_file_edit — symmetry with apply_text_edit.
    // verify=true + clean edits → Verification.Status == "clean".
    // ------------------------------------------------------------------

    [TestMethod]
    public async Task ApplyMultiFileEdit_VerifyTrue_CleanEdits_ReturnsStatusClean()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync(CancellationToken.None);
        var workspaceId = workspace.WorkspaceId;
        var dogFilePath = workspace.GetPath("SampleLib", "Dog.cs");
        var catFilePath = workspace.GetPath("SampleLib", "Cat.cs");

        var originalDog = await File.ReadAllTextAsync(dogFilePath, CancellationToken.None);
        var originalCat = await File.ReadAllTextAsync(catFilePath, CancellationToken.None);

        var fileEdits = new[]
        {
            new FileEditsDto(dogFilePath, new[] { AppendCommentEdit(originalDog, "// multi-file verify dog") }),
            new FileEditsDto(catFilePath, new[] { AppendCommentEdit(originalCat, "// multi-file verify cat") }),
        };

        var result = await EditService.ApplyMultiFileTextEditsAsync(
            workspaceId,
            fileEdits, "apply_multi_file_edit", CancellationToken.None,
            skipSyntaxCheck: false,
            verify: true,
            autoRevertOnError: false);

        Assert.IsTrue(result.Success);
        Assert.AreEqual(2, result.FilesModified);
        Assert.IsNotNull(result.Verification, "apply_multi_file_edit verify=true must populate Verification.");
        Assert.AreEqual("clean", result.Verification!.Status);
    }

    // ------------------------------------------------------------------
    // apply_multi_file_edit — auto-revert on a batch that introduces a
    // compile error. All files in the batch must be restored to pre-edit
    // state because the undo snapshot is batch-level (single-slot).
    // ------------------------------------------------------------------

    [TestMethod]
    public async Task ApplyMultiFileEdit_VerifyTrue_CompileError_AutoRevert_RollsBackWholeBatch()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync(CancellationToken.None);
        var workspaceId = workspace.WorkspaceId;
        var dogFilePath = workspace.GetPath("SampleLib", "Dog.cs");
        var catFilePath = workspace.GetPath("SampleLib", "Cat.cs");

        var originalDog = await File.ReadAllTextAsync(dogFilePath, CancellationToken.None);
        var originalCat = await File.ReadAllTextAsync(catFilePath, CancellationToken.None);

        var fileEdits = new[]
        {
            // Benign edit in Dog.cs that would survive on its own.
            new FileEditsDto(dogFilePath, new[] { AppendCommentEdit(originalDog, "// batch-revert dog") }),
            // Cat.cs edit introduces an undefined symbol, failing the batch's compile.
            new FileEditsDto(catFilePath, new[] { ReplaceSpeakReturnEdit(originalCat, "BatchRevertMarker") }),
        };

        var result = await EditService.ApplyMultiFileTextEditsAsync(
            workspaceId,
            fileEdits, "apply_multi_file_edit", CancellationToken.None,
            skipSyntaxCheck: false,
            verify: true,
            autoRevertOnError: true);

        Assert.IsTrue(result.Success);
        Assert.IsNotNull(result.Verification);
        Assert.AreEqual("reverted", result.Verification!.Status);
        Assert.IsTrue(result.Verification.NewDiagnostics.Count > 0);

        // Both files must match the original — the batch-level snapshot rolled back
        // the benign edit alongside the breaking one.
        var afterDog = await File.ReadAllTextAsync(dogFilePath, CancellationToken.None);
        var afterCat = await File.ReadAllTextAsync(catFilePath, CancellationToken.None);
        Assert.AreEqual(originalDog, afterDog,
            "Dog.cs must match the original after batch-level auto-revert.");
        Assert.AreEqual(originalCat, afterCat,
            "Cat.cs must match the original after batch-level auto-revert.");
    }

    [TestMethod]
    public async Task ApplyTextEdit_VerifyTrue_RegressionBeyondLegacyPage_IsCaughtAndReverted()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync(CancellationToken.None);
        var dogFilePath = workspace.GetPath("SampleLib", "Dog.cs");
        var originalText = await File.ReadAllTextAsync(dogFilePath, CancellationToken.None);

        const int preExistingCount = 505;
        var preExisting = Enumerable.Range(0, preExistingCount)
            .Select(index => new DiagnosticDto("CS9999", $"pre-existing error {index}", "Error", "Compiler", "Existing.cs", new LocationDto("Existing.cs", index + 1, 1, index + 1, 2, null, null)))
            .ToList();
        var introduced = new DiagnosticDto("CS0103", "The name 'BeyondLegacyPage' does not exist in the current context", "Error", "Compiler", "New.cs", new LocationDto("New.cs", 999, 1, 999, 2, null, null));

        var compileCheck = new PaginatingCompileCheck(
            preExisting,
            new List<DiagnosticDto>(preExisting) { introduced });
        var editService = new EditService(
            WorkspaceManager,
            NullLogger<EditService>.Instance,
            UndoService,
            ChangeTracker,
            PreviewStore,
            compileCheck);

        var result = await editService.ApplyTextEditsAsync(
            workspace.WorkspaceId,
            dogFilePath,
            [AppendCommentEdit(originalText, "// complete diagnostic verification")],
            "apply_text_edit",
            CancellationToken.None,
            verify: true,
            autoRevertOnError: true);

        Assert.IsTrue(result.Success);
        Assert.IsNotNull(result.Verification);
        Assert.AreEqual("reverted", result.Verification.Status);
        Assert.IsTrue(
            result.Verification.NewDiagnostics.Any(diagnostic => diagnostic.Id == introduced.Id),
            "An introduced error beyond the legacy 500-row page must remain visible.");
        CollectionAssert.AreEqual(
            new[] { int.MaxValue, int.MaxValue },
            compileCheck.RecordedLimits,
            "Both verification legs must request the complete error set.");
        Assert.AreEqual(
            originalText,
            await File.ReadAllTextAsync(dogFilePath, CancellationToken.None),
            "The edit must be rolled back when the complete diagnostic set exposes a regression.");
    }

    // ------------------------------------------------------------------
    // A compile cut off by the request timeout returns a partial result: it
    // must never verify an edit as clean.
    // ------------------------------------------------------------------

    [TestMethod]
    [DataRow("post-edit", true)]
    [DataRow("post-edit", false)]
    [DataRow("baseline", true)]
    public async Task ApplyTextEdit_VerifyCancelledCompile_PropagatesInsteadOfReportingClean(
        string cancelledLeg,
        bool autoRevertOnError)
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync(CancellationToken.None);
        var dogFilePath = workspace.GetPath("SampleLib", "Dog.cs");
        var originalText = await File.ReadAllTextAsync(dogFilePath, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        var editService = new EditService(
            WorkspaceManager,
            NullLogger<EditService>.Instance,
            UndoService,
            ChangeTracker,
            PreviewStore,
            new CancellingCompileCheck(cancelledLeg == "baseline" ? 1 : 2, cancellation));

        await Assert.ThrowsAsync<OperationCanceledException>(() => editService.ApplyTextEditsAsync(
            workspace.WorkspaceId,
            dogFilePath,
            [AppendCommentEdit(originalText, "// cancelled-verify probe")],
            "apply_text_edit",
            cancellation.Token,
            verify: true,
            autoRevertOnError: autoRevertOnError));

        var after = await File.ReadAllTextAsync(dogFilePath, CancellationToken.None);
        if (cancelledLeg == "post-edit" && !autoRevertOnError)
        {
            StringAssert.Contains(after, "// cancelled-verify probe");
        }
        else
        {
            Assert.AreEqual(originalText, after, "An unverified edit must not remain.");
        }
    }

    // ------------------------------------------------------------------
    // A compile that did not evaluate every project (restore required) has no
    // diagnostics to diff, so it must never read as "clean".
    // ------------------------------------------------------------------

    [TestMethod]
    [DataRow("apply_text_edit", "baseline", true, false, "skipped", false)]
    [DataRow("apply_text_edit", "baseline", false, true, "skipped", true)]
    [DataRow("apply_multi_file_edit", "baseline", true, false, "skipped", false)]
    [DataRow("apply_multi_file_edit", "baseline", false, true, "skipped", true)]
    [DataRow("apply_text_edit", "post-edit", true, true, "reverted", false)]
    [DataRow("apply_text_edit", "post-edit", false, true, "skipped", true)]
    public async Task VerifyTrue_CompileNotEvaluated_IsNeverReportedClean(
        string toolName,
        string unevaluatedLeg,
        bool autoRevertOnError,
        bool expectedSuccess,
        string expectedStatus,
        bool editRemains)
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync(CancellationToken.None);
        var dogFilePath = workspace.GetPath("SampleLib", "Dog.cs");
        var originalText = await File.ReadAllTextAsync(dogFilePath, CancellationToken.None);
        var editService = new EditService(
            WorkspaceManager,
            NullLogger<EditService>.Instance,
            UndoService,
            ChangeTracker,
            PreviewStore,
            new UnevaluatedCompileCheck(unevaluatedLeg == "baseline" ? 1 : 2));
        TextEditDto[] edits = [AppendCommentEdit(originalText, "// unverified probe")];

        bool success;
        VerifyOutcomeDto? verification;
        if (toolName == "apply_text_edit")
        {
            var result = await editService.ApplyTextEditsAsync(
                workspace.WorkspaceId, dogFilePath, edits, toolName, CancellationToken.None,
                verify: true, autoRevertOnError: autoRevertOnError);
            (success, verification) = (result.Success, result.Verification);
        }
        else
        {
            var result = await editService.ApplyMultiFileTextEditsAsync(
                workspace.WorkspaceId, [new FileEditsDto(dogFilePath, edits)], toolName, CancellationToken.None,
                verify: true, autoRevertOnError: autoRevertOnError);
            (success, verification) = (result.Success, result.Verification);
        }

        Assert.AreEqual(expectedSuccess, success);
        Assert.IsNotNull(verification);
        Assert.AreEqual(expectedStatus, verification.Status);
        StringAssert.Contains(verification.Message, "Verification could not run");
        Assert.IsEmpty(verification.NewDiagnostics);
        var after = await File.ReadAllTextAsync(dogFilePath, CancellationToken.None);
        Assert.AreEqual(editRemains, after.Contains("// unverified probe", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------
    // mutation-write-paths-drop-original-encoding: the on-disk write must
    // round-trip the source file's original BOM/encoding.
    // ------------------------------------------------------------------

    /// <summary>
    /// Regression guard for <c>mutation-write-paths-drop-original-encoding</c>:
    /// <c>apply_text_edit</c> persisted the edited document through
    /// <c>AtomicFileWriter.WriteAllTextAsync</c> without an <see cref="Encoding"/>, and the
    /// encoding-less BCL overload is UTF-8-no-BOM by definition — so editing a UTF-8-BOM or
    /// UTF-16 source file silently stripped its byte-order mark and re-encoded the whole file.
    /// The <c>utf8-nobom</c> row is the inverse guard: a file that had no BOM must not gain one.
    /// </summary>
    [TestMethod]
    [DataRow("utf8-nobom")]
    [DataRow("utf8-bom")]
    [DataRow("utf16-bom")]
    public async Task ApplyTextEdit_PreservesOriginalFileEncoding(string encodingKind)
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync(CancellationToken.None);
        var workspaceId = workspace.WorkspaceId;
        var dogFilePath = workspace.GetPath("SampleLib", "Dog.cs");

        var originalContent = await File.ReadAllTextAsync(dogFilePath, CancellationToken.None);
        Encoding encoding = encodingKind switch
        {
            "utf16-bom" => new UnicodeEncoding(bigEndian: false, byteOrderMark: true),
            "utf8-bom" => new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
            _ => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };
        var preamble = encoding.GetPreamble();

        await File.WriteAllBytesAsync(
            dogFilePath,
            preamble.Concat(encoding.GetBytes(originalContent)).ToArray(),
            CancellationToken.None);
        // Reload so Roslyn re-reads the file and populates SourceText.Encoding from the new BOM.
        await workspace.ReloadAsync(CancellationToken.None);

        const string probe = "// encoding-preservation probe";
        var result = await EditService.ApplyTextEditsAsync(
            workspaceId,
            dogFilePath,
            new[] { AppendCommentEdit(originalContent, probe) },
            "apply_text_edit",
            CancellationToken.None);
        Assert.IsTrue(result.Success, "Edit must apply cleanly as a precondition.");

        var afterBytes = await File.ReadAllBytesAsync(dogFilePath, CancellationToken.None);
        Assert.IsTrue(
            afterBytes.AsSpan().StartsWith(preamble),
            $"apply_text_edit must re-emit the original {encodingKind} byte-order mark instead of rewriting the file as UTF-8-no-BOM.");
        if (preamble.Length == 0)
        {
            Assert.IsFalse(
                afterBytes.AsSpan().StartsWith(Encoding.UTF8.GetPreamble()),
                "A source file that had no BOM must not gain one.");
        }

        StringAssert.Contains(
            encoding.GetString(afterBytes, preamble.Length, afterBytes.Length - preamble.Length),
            probe,
            "Sanity check: the edit must be readable back through the original encoding.");
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static TextEditDto AppendCommentEdit(string fileText, string commentLine)
    {
        var lines = fileText.Split('\n');
        var lastLine = lines.Length;
        var lastColumn = lines[^1].Length + 1;
        return new TextEditDto(lastLine, lastColumn, lastLine, lastColumn, "\n" + commentLine);
    }

    /// <summary>
    /// Replaces the <c>"Woof"</c> / <c>"Meow"</c> string literal in the
    /// <c>Speak() =&gt; ...</c> expression body with an undefined identifier. Produces a
    /// compile error (CS0103) but keeps the syntax tree valid, so the pre-apply syntax
    /// check passes and the verify pass is the only layer that can catch the breakage.
    /// </summary>
    private static TextEditDto ReplaceSpeakReturnEdit(string fileText, string replacementIdentifier)
    {
        var lines = fileText.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (!lines[i].Contains("Speak()", StringComparison.Ordinal) ||
                !lines[i].Contains("=>", StringComparison.Ordinal))
            {
                continue;
            }

            // Replace the contents AFTER "=>" up to the trailing semicolon.
            // Preserve the "    public string Speak() => " prefix so the syntax
            // tree remains well-formed.
            var arrowIndex = lines[i].IndexOf("=>", StringComparison.Ordinal);
            var semicolonIndex = lines[i].LastIndexOf(';');
            if (arrowIndex < 0 || semicolonIndex <= arrowIndex)
            {
                throw new InvalidOperationException(
                    "Expected 'public string Speak() => \"...\";' pattern — test fixture drift?");
            }

            // TextEditDto is 1-based (line, column). `arrowIndex + 2` + 1 gives the
            // column right after "=> "; use the space-skipped start column.
            var startColumn = arrowIndex + 3 + 1; // +2 for "=>", +1 for space, +1 for 1-based.
            var endColumn = semicolonIndex + 1;   // exclusive-1-based end at the semicolon.
            return new TextEditDto(i + 1, startColumn, i + 1, endColumn, replacementIdentifier);
        }

        throw new InvalidOperationException("Could not locate Speak() expression body in test fixture.");
    }

    /// <summary>Cancels on the given 1-based call and returns the partial result <c>compile_check</c> reports.</summary>
    private sealed class CancellingCompileCheck(int cancelledCall, CancellationTokenSource cancellation) : ICompileCheckService
    {
        private int _calls;

        public Task<CompileCheckDto> CheckAsync(
            string workspaceId,
            CompileCheckOptions options,
            CancellationToken ct)
        {
            var cancelled = ++_calls == cancelledCall;
            if (cancelled)
            {
                cancellation.Cancel();
            }

            return Task.FromResult(new CompileCheckDto(
                Success: !cancelled,
                ErrorCount: 0,
                WarningCount: 0,
                TotalDiagnostics: 0,
                ReturnedDiagnostics: 0,
                Offset: options.Offset,
                Limit: options.Limit,
                HasMore: false,
                Diagnostics: [],
                ElapsedMs: 0,
                Cancelled: cancelled,
                CompletedProjects: 1,
                TotalProjects: 1));
        }
    }

    /// <summary>Reports the restore-required shape of <c>compile_check</c> from the given 1-based call on.</summary>
    private sealed class UnevaluatedCompileCheck(int firstUnevaluatedCall) : ICompileCheckService
    {
        private int _calls;

        public Task<CompileCheckDto> CheckAsync(
            string workspaceId,
            CompileCheckOptions options,
            CancellationToken ct)
        {
            var evaluated = ++_calls < firstUnevaluatedCall;
            return Task.FromResult(new CompileCheckDto(
                Success: evaluated,
                ErrorCount: 0,
                WarningCount: 0,
                TotalDiagnostics: 0,
                ReturnedDiagnostics: 0,
                Offset: options.Offset,
                Limit: options.Limit,
                HasMore: false,
                Diagnostics: [],
                ElapsedMs: 0,
                CompletedProjects: evaluated ? 1 : 0,
                TotalProjects: 1));
        }
    }

    private sealed class PaginatingCompileCheck(
        params IReadOnlyList<DiagnosticDto>[] diagnosticsByCall) : ICompileCheckService
    {
        private int _callIndex;

        public List<int> RecordedLimits { get; } = [];

        public Task<CompileCheckDto> CheckAsync(
            string workspaceId,
            CompileCheckOptions options,
            CancellationToken ct)
        {
            RecordedLimits.Add(options.Limit);
            var full = diagnosticsByCall[Math.Min(_callIndex, diagnosticsByCall.Length - 1)];
            _callIndex++;
            var page = full.Skip(options.Offset).Take(options.Limit).ToList();

            return Task.FromResult(new CompileCheckDto(
                Success: true,
                ErrorCount: full.Count,
                WarningCount: 0,
                TotalDiagnostics: full.Count,
                ReturnedDiagnostics: page.Count,
                Offset: options.Offset,
                Limit: options.Limit,
                HasMore: page.Count < full.Count,
                Diagnostics: page,
                ElapsedMs: 0,
                Cancelled: false,
                CompletedProjects: 1,
                TotalProjects: 1));
        }
    }
}
