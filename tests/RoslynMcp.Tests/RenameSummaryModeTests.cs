using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using RoslynMcp.Core.Models;
using RoslynMcp.Host.Stdio.Tools;

namespace RoslynMcp.Tests;

/// <summary>
/// Item #8 — regression guard for `rename-preview-output-cap-high-fan-out-symbols`.
/// Jellyfin stress test §5 / §2 Bottleneck #1: rename_preview on IUserManager (233 refs)
/// returned ~98 KB of unified-diff text and exceeded the MCP output cap. The fix adds
/// a summary mode that replaces per-file UnifiedDiff with one-line summaries while the
/// stored Solution still carries every real edit.
/// </summary>
// donotparallelize-audit-wave-22: [DoNotParallelize] removed. The two summary/full-diff methods
// only call rename_preview on the shared sample workspace from the synchronized
// WorkspaceIdCache, and the preview never mutates it. The apply method loads, applies to and
// closes its own GUID-unique copy under TestTempRoot.Current. Undo/change-tracking state is
// keyed by that copy's workspaceId. Verified with 3x repeated concurrent runs alongside
// wave-22 siblings and parallel-enabled classes, green every time.
[TestClass]
public sealed class RenameSummaryModeTests : SharedWorkspaceTestBase
{
    private static string WorkspaceId { get; set; } = null!;

    [ClassInitialize]
    public static async Task ClassInit(TestContext _)
    {
        InitializeServices();
        WorkspaceId = await LoadSharedSampleWorkspaceAsync(CancellationToken.None);
    }

    [ClassCleanup]
    public static void ClassCleanup()
    {
        DisposeServices();
    }

    [TestMethod]
    public async Task Rename_Summary_Mode_Replaces_UnifiedDiff_With_OneLine_Summary()
    {
        var json = await RefactoringTools.PreviewRename(
            WorkspaceExecutionGate,
            RefactoringService,
            WorkspaceId,
            newName: "GetAllAnimalsRenamedBySummary",
            metadataName: "SampleLib.AnimalService.GetAllAnimals",
            summary: true,
            ct: CancellationToken.None);

        using var doc = JsonDocument.Parse(json);
        Assert.IsFalse(
            doc.RootElement.TryGetProperty("error", out _),
            $"rename_preview summary=true should succeed. Got: {json}");

        var changes = doc.RootElement.GetProperty("changes");
        Assert.IsTrue(changes.GetArrayLength() > 0, "Must produce at least one change entry.");

        var preview = PreviewStore.Retrieve(doc.RootElement.GetProperty("previewToken").GetString()!);
        Assert.IsNotNull(preview);
        var original = preview.Value.OriginalSolution;
        var renamed = preview.Value.ModifiedSolution;
        var changedIds = renamed.GetChanges(original).GetProjectChanges()
            .SelectMany(project => project.GetChangedDocuments(onlyGetDocumentsWithTextChanges: true))
            .ToArray();
        Assert.IsTrue(changedIds.Length > 1, "Exercise ordering across multiple renamed files.");
        Assert.AreEqual(changedIds.Length, changes.GetArrayLength());
        for (var index = 0; index < changedIds.Length; index++)
        {
            var change = changes[index];
            var before = original.GetDocument(changedIds[index])!;
            var oldText = await before.GetTextAsync();
            var newText = await renamed.GetDocument(changedIds[index])!.GetTextAsync();
            StringAssert.Contains(newText.ToString(), "GetAllAnimalsRenamedBySummary");
            Assert.AreEqual(before.FilePath, change.GetProperty("filePath").GetString());
            var unifiedDiff = change.GetProperty("unifiedDiff").GetString();
            Assert.IsNotNull(unifiedDiff);
            Assert.AreEqual(ExpectedSummary(oldText.Lines.Count, oldText.Lines.Count, "no net line change"), unifiedDiff);
            StringAssert.StartsWith(
                unifiedDiff!,
                "# summary=true:",
                "Every change in summary mode must carry the compact summary marker, NOT a full unified diff.");

            // Guardrail: a diff with real `@@ ... @@` hunk headers or `+`/`-` content lines
            // would mean summary mode leaked the full payload through.
            Assert.IsFalse(
                unifiedDiff.Contains("@@ ", StringComparison.Ordinal),
                $"Summary mode must not include diff hunk markers. Got: {unifiedDiff}");
        }
    }

    [TestMethod]
    public async Task Rename_Summary_Reports_Signed_Line_Changes_And_Path_Fallbacks_In_Order()
    {
        using var workspace = new AdhocWorkspace();
        var project = workspace.AddProject("Summary", LanguageNames.CSharp);
        var addedLine = DocumentId.CreateNewId(project.Id);
        var removedLine = DocumentId.CreateNewId(project.Id);
        var sameCount = DocumentId.CreateNewId(project.Id);
        var unchanged = DocumentId.CreateNewId(project.Id);
        var original = project.Solution
            .AddDocument(addedLine, "A.cs", "class A {}", filePath: "before.cs")
            .AddDocument(removedLine, "B.cs", "class B {}\n")
            .AddDocument(sameCount, "C.cs", "class C {}")
            .AddDocument(unchanged, "D.cs", "class D {}");
        var renamed = original
            .WithDocumentFilePath(addedLine, "after.cs")
            .WithDocumentText(addedLine, SourceText.From("class AA {}\n"))
            .WithDocumentFilePath(removedLine, "new.cs")
            .WithDocumentText(removedLine, SourceText.From("class BB {}"))
            .WithDocumentText(sameCount, SourceText.From("class CC {}"))
            .WithDocumentName(unchanged, "StillD.cs");

        var changes = await Roslyn.Services.RefactoringService.BuildRenameSummaryChangesAsync(
            original, renamed, CancellationToken.None);

        FileChangeDto[] expected =
        [
            new("before.cs", ExpectedSummary(1, 2, "+1 lines")),
            new("new.cs", ExpectedSummary(2, 1, "-1 lines")),
            new("C.cs", ExpectedSummary(1, 1, "no net line change")),
        ];
        CollectionAssert.AreEqual(expected, changes.ToArray());
    }

    private static string ExpectedSummary(int before, int after, string marker) =>
        $"# summary=true: {before} → {after} lines ({marker}). " +
        "Full unified diff suppressed to keep the response under the MCP output cap; " +
        "pass summary=false to see per-site edits.";

    [TestMethod]
    public async Task Rename_Summary_Apply_Still_Rewrites_All_References()
    {
        // Contract: even with summary=true, the stored preview Solution is complete, so
        // apply rewrites every reference. Use a throwaway workspace to avoid mutating the
        // shared one.
        var copiedSolutionPath = CreateSampleSolutionCopy();
        var solutionDir = Path.GetDirectoryName(copiedSolutionPath)!;
        var loadResult = await WorkspaceManager.LoadAsync(copiedSolutionPath, CancellationToken.None);
        var localWorkspaceId = loadResult.WorkspaceId;

        try
        {
            var sampleLibDir = Path.Combine(solutionDir, "SampleLib");
            var animalServicePath = Path.Combine(sampleLibDir, "AnimalService.cs");
            var preRename = await File.ReadAllTextAsync(animalServicePath);
            Assert.IsTrue(preRename.Contains("GetAllAnimals"), "Fixture sanity: pre-rename file must contain the method.");

            var json = await RefactoringTools.PreviewRename(
                WorkspaceExecutionGate,
                RefactoringService,
                localWorkspaceId,
                newName: "GetAllAnimalsItem8",
                metadataName: "SampleLib.AnimalService.GetAllAnimals",
                summary: true,
                ct: CancellationToken.None);

            using var doc = JsonDocument.Parse(json);
            var token = doc.RootElement.GetProperty("previewToken").GetString();
            Assert.IsFalse(string.IsNullOrWhiteSpace(token));

            var applyResult = await RefactoringService.ApplyRefactoringAsync(token!, "test_apply", CancellationToken.None);
            Assert.IsTrue(applyResult.Success, $"Summary-mode apply must succeed. Error: {applyResult.Error}");

            var postRename = await File.ReadAllTextAsync(animalServicePath);
            Assert.IsTrue(
                postRename.Contains("GetAllAnimalsItem8"),
                $"Apply must rewrite the symbol declaration even when the preview used summary mode. Post-apply:\n{postRename}");
            Assert.IsFalse(
                postRename.Contains("GetAllAnimals("),
                $"Apply must rename every reference even when the preview used summary mode. Post-apply:\n{postRename}");
        }
        finally
        {
            WorkspaceManager.Close(localWorkspaceId);
            TestFixtureFileSystem.DeleteDirectoryIfExists(solutionDir);
        }
    }

    [TestMethod]
    public async Task Rename_Without_Summary_Still_Emits_Full_UnifiedDiff()
    {
        // Sanity: default behavior (summary=false) preserves the full diff payload.
        var json = await RefactoringTools.PreviewRename(
            WorkspaceExecutionGate,
            RefactoringService,
            WorkspaceId,
            newName: "GetAllAnimalsFullDiff",
            metadataName: "SampleLib.AnimalService.GetAllAnimals",
            summary: false,
            ct: CancellationToken.None);

        using var doc = JsonDocument.Parse(json);
        var changes = doc.RootElement.GetProperty("changes");
        var anyHunkFound = false;
        foreach (var change in changes.EnumerateArray())
        {
            var unifiedDiff = change.GetProperty("unifiedDiff").GetString();
            if (unifiedDiff is not null && unifiedDiff.Contains("@@ ", StringComparison.Ordinal))
            {
                anyHunkFound = true;
                break;
            }
        }
        Assert.IsTrue(anyHunkFound, "Default summary=false must emit at least one real unified-diff hunk.");
    }

}
