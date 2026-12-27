using System.Globalization;
using System.Reflection;
using Microsoft.CodeAnalysis.Text;
using ModelContextProtocol.Server;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Host.Stdio.Tools;
using RoslynMcp.Roslyn.Contracts;
using RoslynMcp.Roslyn.Helpers;
using RoslynMcp.Roslyn.Services;

namespace RoslynMcp.Tests;

/// <summary>
/// Item #4 — regression guard for the apply-truncation safety gate. Before the fix, a
/// preview whose diff exceeded the 64 KB per-solution cap was truncated in the caller-
/// facing response while the stored Solution contained the full change set — the apply
/// proceeded blind. The fix (a) tags truncated previews in PreviewStore, (b) refuses
/// to apply a tagged preview unless the caller passes force=true.
/// </summary>
[TestClass]
public sealed class TruncatedPreviewApplyGateTests : IsolatedWorkspaceTestBase
{
    [ClassInitialize]
    public static void ClassInit(TestContext _)
    {
        InitializeServices();
    }

    [ClassCleanup]
    public static void ClassCleanup()
    {
        DisposeServices();
    }

    [TestMethod]
    public async Task Apply_Refuses_Truncated_Preview_Without_Force()
    {
        var workspaceId = await GetOrLoadWorkspaceIdAsync(SampleSolutionPath, CancellationToken.None);

        // Simulate what a truncated preview looks like: stash the workspace's current
        // solution under a token marked `diffTruncated=true`. No real disk mutation occurs
        // if the apply is refused, which is exactly what this test asserts.
        var solution = WorkspaceManager.GetCurrentSolution(workspaceId);
        var version = WorkspaceManager.GetCurrentVersion(workspaceId);
        var token = PreviewStore.Store(
            workspaceId,
            solution,
            version,
            description: "Item #4 truncation gate probe",
            diffTruncated: true);

        var result = await RefactoringService.ApplyRefactoringAsync(token, "test_apply", force: false, CancellationToken.None);

        Assert.IsFalse(result.Success, "Truncated preview must refuse to apply without force.");
        Assert.IsNotNull(result.Error, "Refusal must carry an actionable error message.");
        Assert.IsTrue(
            result.Error!.Contains("truncated", StringComparison.OrdinalIgnoreCase) &&
            result.Error.Contains("force", StringComparison.OrdinalIgnoreCase),
            $"Refusal message must mention both 'truncated' and 'force'. Got: {result.Error}");
    }

    [TestMethod]
    public async Task Apply_Allows_Truncated_Preview_With_Force()
    {
        var workspaceId = await GetOrLoadWorkspaceIdAsync(SampleSolutionPath, CancellationToken.None);

        var solution = WorkspaceManager.GetCurrentSolution(workspaceId);
        var version = WorkspaceManager.GetCurrentVersion(workspaceId);
        var token = PreviewStore.Store(
            workspaceId,
            solution,
            version,
            description: "Item #4 truncation gate probe (force)",
            diffTruncated: true);

        // force=true opts in to the blind apply. Since we're applying the same Solution
        // that's already loaded, no real disk mutation occurs, but the apply call must
        // proceed past the truncation gate (Success=true, or if Success=false it's for
        // reasons other than the gate).
        var result = await RefactoringService.ApplyRefactoringAsync(token, "test_apply", force: true, CancellationToken.None);

        // The apply may have nothing to do (identity solution) — both Success paths
        // are acceptable. What MUST be true: the Error does NOT mention truncation.
        if (!result.Success && result.Error is not null)
        {
            Assert.IsFalse(
                result.Error.Contains("truncated", StringComparison.OrdinalIgnoreCase),
                $"force=true must bypass the truncation gate. Error was: {result.Error}");
        }
    }

    [TestMethod]
    public async Task Apply_Allows_Non_Truncated_Preview_By_Default()
    {
        var workspaceId = await GetOrLoadWorkspaceIdAsync(SampleSolutionPath, CancellationToken.None);

        var solution = WorkspaceManager.GetCurrentSolution(workspaceId);
        var version = WorkspaceManager.GetCurrentVersion(workspaceId);
        var token = PreviewStore.Store(
            workspaceId,
            solution,
            version,
            description: "Item #4 non-truncated probe",
            diffTruncated: false);

        var result = await RefactoringService.ApplyRefactoringAsync(token, "test_apply", force: false, CancellationToken.None);

        // Identity solution apply; again the gate must not fire. Any failure MUST not
        // reference truncation.
        if (!result.Success && result.Error is not null)
        {
            Assert.IsFalse(
                result.Error.Contains("truncated", StringComparison.OrdinalIgnoreCase),
                $"Non-truncated preview must not hit the truncation gate. Error was: {result.Error}");
        }
    }

    /// <summary>
    /// Pins the tool surface to the refusal text: every route that applies a solution preview
    /// token accepts the advised `force` option, defaults it to false and forwards it.
    /// </summary>
    [TestMethod]
    public async Task Every_Token_Apply_Route_Forwards_Force()
    {
        var routes = typeof(ApplyWithVerifyTool).Assembly.GetTypes()
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Static))
            .Where(method => method.GetCustomAttribute<McpServerToolAttribute>() is { Name: not "apply_with_verify" }
                && method.GetParameters().Any(parameter => parameter.ParameterType == typeof(IPreviewStore)))
            .ToArray();
        Assert.HasCount(19, routes);

        foreach (var route in routes)
        {
            var name = route.GetCustomAttribute<McpServerToolAttribute>()!.Name!;
            var force = route.GetParameters().SingleOrDefault(parameter => parameter.Name == "force");
            Assert.IsNotNull(force, $"{name} must accept force.");
            Assert.AreEqual(false, force.DefaultValue, $"{name} must refuse a truncated preview by default.");
            StringAssert.Contains(force.GetCustomAttribute<System.ComponentModel.DescriptionAttribute>()!.Description, "truncated", name);

            foreach (var requested in new[] { false, true })
            {
                var service = new RecordingApplyRefactoringService("A.cs");
                var arguments = route.GetParameters().Select(parameter => (object?)(parameter.Name switch
                {
                    "force" => requested,
                    "previewToken" => "tok",
                    _ when parameter.ParameterType == typeof(IWorkspaceExecutionGate) => new ForwardingDispatchGate(),
                    _ when parameter.ParameterType == typeof(IRefactoringService) => service,
                    _ when parameter.ParameterType == typeof(IPreviewStore) => new DispatchPreviewStore("tok", "ws"),
                    _ when parameter.ParameterType == typeof(CancellationToken) => CancellationToken.None,
                    _ => throw new AssertFailedException($"{name} has an unexpected parameter '{parameter.Name}'."),
                })).ToArray();

                await (Task<string>)route.Invoke(null, arguments)!;

                Assert.AreEqual(requested, service.LastForce, $"{name} must forward force={requested}.");
            }
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ApplyWithVerify_And_ForkApply_Tools_Forward_Force(bool requested)
    {
        var workflow = new ForceRecordingWorkflow();
        var fork = new ForceRecordingForkApply();

        _ = await ApplyWithVerifyTool.ApplyWithVerify(
            new ForwardingDispatchGate(), workflow, new DispatchPreviewStore("tok", "ws"), "tok",
            force: requested, ct: CancellationToken.None);
        _ = await ValidationBundleTools.WorkspaceForkApply(fork, "ws", "tok", force: requested, ct: CancellationToken.None);

        Assert.AreEqual(requested, workflow.LastForce, "apply_with_verify must forward force.");
        Assert.AreEqual(requested, fork.LastForce, "workspace_fork_apply must forward force.");
    }

    [TestMethod]
    public async Task ApplyWithVerify_Honors_Force()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync(CancellationToken.None);
        var (token, path) = await StoreDogEditAsync(workspace.WorkspaceId, diffTruncated: true);
        var before = await File.ReadAllTextAsync(path);

        var refused = await ApplyUndoWorkflowService.ApplyWithVerifyAsync(
            token, rollbackOnError: false, force: false, CancellationToken.None);

        Assert.IsInstanceOfType<ApplyVerifyOutcome.ApplyFailed>(refused);
        StringAssert.Contains(((ApplyVerifyOutcome.ApplyFailed)refused).Error, "force: true");
        Assert.AreEqual(before, await File.ReadAllTextAsync(path), "A refused apply must not write.");

        var forced = await ApplyUndoWorkflowService.ApplyWithVerifyAsync(
            token, rollbackOnError: false, force: true, CancellationToken.None);

        Assert.IsNotInstanceOfType<ApplyVerifyOutcome.ApplyFailed>(forced);
        StringAssert.Contains(await File.ReadAllTextAsync(path), "// truncated-review edit");
    }

    /// <summary>`force` overrides the truncated review only, never token or rebase checks.</summary>
    [TestMethod]
    [DataRow("spent")]
    [DataRow("target-removed")]
    public async Task Force_Does_Not_Revive_A_Spent_Or_Conflicting_Token(string state)
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync(CancellationToken.None);
        var (token, path) = await StoreDogEditAsync(workspace.WorkspaceId, diffTruncated: true);

        if (state == "spent")
        {
            var first = await RefactoringService.ApplyRefactoringAsync(token, "test_apply", force: true, CancellationToken.None);
            Assert.IsTrue(first.Success, first.Error);
        }
        else
        {
            var current = WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId);
            var removal = PreviewStore.Store(
                workspace.WorkspaceId,
                current.RemoveDocument(current.GetDocumentIdsWithFilePath(path).Single()),
                WorkspaceManager.GetCurrentVersion(workspace.WorkspaceId),
                "remove the reviewed target",
                diffTruncated: false);
            var removed = await RefactoringService.ApplyRefactoringAsync(removal, "test_apply", CancellationToken.None);
            Assert.IsTrue(removed.Success, removed.Error);
        }

        var result = await RefactoringService.ApplyRefactoringAsync(token, "test_apply", force: true, CancellationToken.None);

        Assert.IsFalse(result.Success, $"force must not apply a {state} token.");
        Assert.AreEqual(state == "spent", File.Exists(path), "The refused apply must not recreate or remove the file.");
    }

    /// <summary>
    /// A file review is shown in full up to the 64 KiB review budget; past it the file keeps its
    /// entry and the apply needs `force`.
    /// </summary>
    [TestMethod]
    [DataRow(40_000, false)]
    [DataRow(80_000, true)]
    public async Task Review_Is_Complete_Or_Apply_Refuses(int contentLength, bool truncated)
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync(CancellationToken.None);
        var path = workspace.GetPath("SampleLib", "LargeNewFile.cs");
        var preview = await FileOperationService.PreviewCreateFileAsync(
            workspace.WorkspaceId,
            new CreateFileDto("SampleLib", path, "// " + new string('x', contentLength) + "\n"),
            CancellationToken.None);

        var change = preview.Changes.Single();
        Assert.AreEqual(path, change.FilePath, "A cut file must keep its review entry.");
        Assert.AreEqual(truncated, change.UnifiedDiff.Contains("@@ truncated @@", StringComparison.Ordinal));

        var first = await RefactoringService.ApplyRefactoringAsync(preview.PreviewToken, "test_apply", CancellationToken.None);

        Assert.AreEqual(!truncated, first.Success, first.Error);
        Assert.AreEqual(!truncated, File.Exists(path), "A refused apply must not write.");
        if (!truncated)
            return;

        StringAssert.Contains(first.Error, "force: true");
        var forced = await RefactoringService.ApplyRefactoringAsync(
            preview.PreviewToken, "test_apply", force: true, CancellationToken.None);
        Assert.IsTrue(forced.Success, forced.Error);
        Assert.IsTrue(File.Exists(path));
    }

    /// <summary>
    /// Producers that build their own review: a file whose diff is cut keeps its entry, and the
    /// apply needs `force`.
    /// </summary>
    [TestMethod]
    [DataRow("multi-file-edit")]
    [DataRow("shared-expression")]
    [DataRow("restructure")]
    [DataRow("string-literal")]
    [DataRow("change-signature")]
    [DataRow("parameter-object")]
    public async Task Producer_Cut_Review_Is_Not_Applied(string producer)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var path = workspace.GetPath("SampleLib", "LargeSource.cs");
        var source = LargeSource(producer);
        await File.WriteAllTextAsync(path, source);
        var workspaceId = await workspace.LoadAsync(CancellationToken.None);

        var preview = await PreviewAsync(producer, workspaceId, path, source);

        var change = preview.Changes.Single(item => item.FilePath == path);
        StringAssert.Contains(change.UnifiedDiff, "@@ truncated @@", "The fixture must exceed the review budget.");

        var refused = await RefactoringService.ApplyRefactoringAsync(preview.PreviewToken, "test_apply", CancellationToken.None);

        Assert.IsFalse(refused.Success, "A cut review must not apply without force.");
        StringAssert.Contains(refused.Error, "force: true");
        Assert.AreEqual(source, await File.ReadAllTextAsync(path), "A refused apply must not write.");

        var forced = await RefactoringService.ApplyRefactoringAsync(
            preview.PreviewToken, "test_apply", force: true, CancellationToken.None);

        Assert.IsTrue(forced.Success, forced.Error);
        Assert.AreNotEqual(source, await File.ReadAllTextAsync(path), "A forced apply must write.");
    }

    // One changed line per member; 1,200 of them put the file's diff past the 64 KiB review budget.
    private static string LargeSource(string producer)
    {
        var (declaration, member) = producer switch
        {
            "multi-file-edit" => ("", "public int M{0}() => {0};"),
            "shared-expression" => ("", "public string M{0}(string input) => input.Trim().ToUpperInvariant();"),
            "restructure" => ("", "public string M{0}(string input) => input.Trim();"),
            "string-literal" => (
                "public const string Prefix = \"report:\";\n    public static string Use(string value) => value;",
                "public string M{0}() => Use(\"report:\");"),
            "change-signature" => ("public static int Target(int a, int unused) => a;", "public int M{0}() => Target({0}, 0);"),
            "parameter-object" => ("public static int Target(int a, int b) => a + b;", "public int M{0}() => Target({0}, 0);"),
            _ => throw new ArgumentOutOfRangeException(nameof(producer), producer, null),
        };
        var members = string.Concat(Enumerable.Range(0, 1200)
            .Select(index => "    " + member.Replace("{0}", index.ToString(CultureInfo.InvariantCulture)) + "\n"));
        return $"namespace SampleLib;\n\npublic class LargeSource\n{{\n    {declaration}\n{members}}}\n";
    }

    private static Task<RefactoringPreviewDto> PreviewAsync(string producer, string workspaceId, string path, string source)
    {
        var ct = CancellationToken.None;
        var scope = new RestructureScope(path, null);
        // 1-based position of the first occurrence of a marker in the generated source.
        (int Line, int Column) At(string marker)
        {
            var head = source[..source.IndexOf(marker, StringComparison.Ordinal)];
            return (head.Count(character => character == '\n') + 1, head.Length - head.LastIndexOf('\n'));
        }

        switch (producer)
        {
            case "multi-file-edit":
                return EditService.PreviewMultiFileTextEditsAsync(
                    workspaceId,
                    [new FileEditsDto(path, [new TextEditDto(1, 1, 1, 1, "// " + new string('x', 80_000) + "\n")])],
                    ct);
            case "shared-expression":
                var start = At("input.Trim()");
                return ExtractMethodService.PreviewExtractSharedExpressionToHelperAsync(
                    workspaceId, path, start.Line, start.Column,
                    start.Line, start.Column + "input.Trim().ToUpperInvariant()".Length,
                    "Normalize", "private", allowCrossFile: false, ct);
            case "restructure":
                return new RestructureService(WorkspaceManager, PreviewStore)
                    .PreviewRestructureAsync(workspaceId, "__value__.Trim()", "__value__.TrimEnd()", scope, ct);
            case "string-literal":
                return new StringLiteralReplaceService(WorkspaceManager, PreviewStore).PreviewReplaceAsync(
                    workspaceId, [new StringLiteralReplacementDto("report:", "LargeSource.Prefix", null)], scope, ct);
            case "change-signature":
                var removed = At("Target");
                return new ChangeSignatureService(WorkspaceManager, PreviewStore, RefactoringService)
                    .PreviewChangeSignatureAsync(workspaceId, SymbolLocator.BySource(path, removed.Line, removed.Column),
                        new ChangeSignatureRequest("remove", Name: "unused"), ct);
            default:
                var grouped = At("Target");
                return ParameterObjectService.PreviewParameterObjectAsync(
                    workspaceId, SymbolLocator.BySource(path, grouped.Line, grouped.Column),
                    new ParameterObjectPreviewRequest(["a", "b"], "TargetArgs"), ct);
        }
    }

    private static async Task<(string Token, string Path)> StoreDogEditAsync(string workspaceId, bool diffTruncated)
    {
        var solution = WorkspaceManager.GetCurrentSolution(workspaceId);
        var dog = solution.Projects.SelectMany(project => project.Documents).Single(document => document.Name == "Dog.cs");
        var text = (await dog.GetTextAsync(CancellationToken.None)).ToString();
        var token = PreviewStore.Store(
            workspaceId,
            solution.WithDocumentText(dog.Id, SourceText.From(text + "\n// truncated-review edit\n")),
            WorkspaceManager.GetCurrentVersion(workspaceId),
            "truncated review probe",
            diffTruncated);
        return (token, dog.FilePath!);
    }

    private sealed class ForceRecordingWorkflow : IApplyUndoWorkflowService
    {
        public bool? LastForce { get; private set; }

        public Task<ApplyVerifyOutcome> ApplyWithVerifyAsync(string previewToken, bool rollbackOnError, bool force, CancellationToken ct)
        {
            LastForce = force;
            return Task.FromResult<ApplyVerifyOutcome>(new ApplyVerifyOutcome.ApplyFailed("recorded"));
        }

        public Task<SequenceRevertOutcome> RevertBySequenceAsync(string workspaceId, int sequenceNumber, CancellationToken ct)
            => throw new NotSupportedException();
    }

    private sealed class ForceRecordingForkApply : IWorkspaceForkApplyService
    {
        public bool? LastForce { get; private set; }

        public Task<WorkspaceForkApplyResultDto> ApplyAsync(string workspaceId, string previewToken, string retention,
            bool runTests, string? testFilter, string? forkName, bool force, CancellationToken ct)
        {
            LastForce = force;
            return Task.FromResult<WorkspaceForkApplyResultDto>(null!);
        }
    }

    [TestMethod]
    [DataRow(PreviewKind.CodeFix)]
    [DataRow(PreviewKind.CodeAction)]
    public async Task ChangesShapedPreview_DerivesTruncationAndRequiresForce(PreviewKind kind)
    {
        // The SolutionDiffHelper emits a synthetic FileChangeDto with
        // FilePath == TruncatedSentinelFilePath when its cap fires. The convenience Store
        // overload inspects the list and wires the flag automatically so callers don't
        // have to remember.
        var truncatedChanges = new List<FileChangeDto>
        {
            new("Some/Real/File.cs", "@@ -1 +1 @@\n-old\n+new"),
            new(SolutionDiffHelper.TruncatedSentinelFilePath, "# truncated: omitted 12 files"),
        };

        var workspaceId = await GetOrLoadWorkspaceIdAsync(SampleSolutionPath, CancellationToken.None);
        var solution = WorkspaceManager.GetCurrentSolution(workspaceId);
        var token = PreviewStore.Store(
            workspaceId,
            solution,
            WorkspaceManager.GetCurrentVersion(workspaceId),
            $"{kind} sentinel truncation probe",
            truncatedChanges,
            kind);

        var stored = PreviewStore.Retrieve(token);
        Assert.IsNotNull(stored);
        Assert.IsTrue(stored.Value.DiffTruncated,
            $"The changes-shaped {kind} producer contract must derive DiffTruncated from the sentinel.");
        Assert.AreEqual(kind, PreviewStore.PeekKind(token));

        var refused = await RefactoringService.ApplyRefactoringAsync(
            token, "test_apply", force: false, CancellationToken.None);
        Assert.IsFalse(refused.Success, $"A truncated {kind} preview must be refused without force.");
        StringAssert.Contains(refused.Error!, "force");

        var forced = await RefactoringService.ApplyRefactoringAsync(
            token, "test_apply", force: true, CancellationToken.None);
        if (!forced.Success && forced.Error is not null)
        {
            Assert.IsFalse(
                forced.Error.Contains("truncated", StringComparison.OrdinalIgnoreCase),
                $"force=true must bypass the {kind} truncation gate. Error was: {forced.Error}");
        }
    }
}
