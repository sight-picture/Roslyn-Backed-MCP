using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcp.Core.Models;
using RoslynMcp.Roslyn.Helpers;
using RoslynMcp.Roslyn.Services;

namespace RoslynMcp.Tests;

[TestClass]
public sealed class NullFilePathPersistenceTests : IsolatedWorkspaceTestBase
{
    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    [TestMethod]
    [DataRow("added", null)]
    [DataRow("added", "")]
    [DataRow("added", "   ")]
    [DataRow("changed-pathless", null)]
    [DataRow("changed-pathless", "")]
    [DataRow("changed-pathless", "   ")]
    [DataRow("changed-cleared-path", null)]
    [DataRow("changed-cleared-path", "")]
    [DataRow("changed-cleared-path", "   ")]
    [DataRow("removed", null)]
    [DataRow("removed", "")]
    [DataRow("removed", "   ")]
    public async Task PersistAsync_NullOrWhitespaceDocumentFilePath_RefusesBeforeAnyFilesystemOrWorkspaceEffect(
        string changeKind,
        string? invalidPath)
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync(CancellationToken.None);
        var baseSolution = WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId);
        var sampleLib = baseSolution.Projects.Single(project => project.Name == "SampleLib");
        var cat = sampleLib.Documents.Single(document => document.Name == "Cat.cs");
        var dog = sampleLib.Documents.Single(document => document.Name == "Dog.cs");
        var catOriginalBytes = await File.ReadAllBytesAsync(cat.FilePath!, CancellationToken.None);
        var dogOriginalBytes = await File.ReadAllBytesAsync(dog.FilePath!, CancellationToken.None);

        Solution current;
        Solution modified;
        var siblingEditText = SourceText.From((await cat.GetTextAsync(CancellationToken.None)).ToString() + "\n// valid sibling edit\n");

        switch (changeKind)
        {
            case "added":
                current = baseSolution;
                modified = current
                    .WithDocumentText(cat.Id, siblingEditText)
                    .AddDocument(
                        DocumentId.CreateNewId(sampleLib.Id, "PathlessAdded.cs"),
                        "PathlessAdded.cs",
                        SourceText.From("namespace SampleLib; public class PathlessAdded { }\n"),
                        filePath: invalidPath);
                break;
            case "changed-pathless":
                {
                    var pathlessId = DocumentId.CreateNewId(sampleLib.Id, "PathlessExisting.cs");
                    current = baseSolution.AddDocument(
                        pathlessId,
                        "PathlessExisting.cs",
                        SourceText.From("namespace SampleLib; public class PathlessExisting { }\n"),
                        filePath: invalidPath);
                    modified = current
                        .WithDocumentText(cat.Id, siblingEditText)
                        .WithDocumentText(pathlessId, SourceText.From("namespace SampleLib; public class PathlessExisting { public int X => 1; }\n"));
                    break;
                }
            case "changed-cleared-path":
                current = baseSolution;
                modified = current
                    .WithDocumentText(cat.Id, siblingEditText)
                    .WithDocumentFilePath(dog.Id, invalidPath)
                    .WithDocumentText(dog.Id, SourceText.From("namespace SampleLib; public class Dog { public int X => 2; }\n"));
                break;
            case "removed":
                {
                    var pathlessId = DocumentId.CreateNewId(sampleLib.Id, "PathlessRemoved.cs");
                    current = baseSolution.AddDocument(
                        pathlessId,
                        "PathlessRemoved.cs",
                        SourceText.From("namespace SampleLib; public class PathlessRemoved { }\n"),
                        filePath: invalidPath);
                    modified = current
                        .WithDocumentText(cat.Id, siblingEditText)
                        .RemoveDocument(pathlessId);
                    break;
                }
            default:
                throw new AssertFailedException($"Unknown changeKind: {changeKind}");
        }

        var solutionBefore = WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId);
        var persistence = new DocumentSetPersistenceService(WorkspaceManager, NullLogger.Instance);

        var (success, appliedFiles) = await persistence.PersistAsync(
            workspace.WorkspaceId,
            current,
            modified,
            modified.GetChanges(current),
            CancellationToken.None,
            reportRecovery: null);

        Assert.IsFalse(success, $"PersistAsync must refuse {changeKind} with invalid path '{invalidPath ?? "<null>"}'.");
        Assert.HasCount(0, appliedFiles);
        CollectionAssert.AreEqual(catOriginalBytes, await File.ReadAllBytesAsync(cat.FilePath!, CancellationToken.None));
        CollectionAssert.AreEqual(dogOriginalBytes, await File.ReadAllBytesAsync(dog.FilePath!, CancellationToken.None));
        Assert.AreSame(solutionBefore, WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId));
    }

    [TestMethod]
    public async Task PersistAsync_RemovedDocumentWithPhysicalPath_DeletesFileFromDisk()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync(CancellationToken.None);
        var current = WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId);
        var dog = SymbolResolver.FindDocument(current, workspace.GetPath("SampleLib", "Dog.cs"))!;
        var dogPath = dog.FilePath!;
        Assert.IsTrue(File.Exists(dogPath));

        var modified = current.RemoveDocument(dog.Id);
        var persistence = new DocumentSetPersistenceService(WorkspaceManager, NullLogger.Instance);

        var (success, appliedFiles) = await persistence.PersistAsync(
            workspace.WorkspaceId,
            current,
            modified,
            modified.GetChanges(current),
            CancellationToken.None,
            reportRecovery: null);

        Assert.IsTrue(success);
        Assert.IsTrue(appliedFiles.Contains(dogPath, FileSystemPath.Comparer));
        Assert.IsFalse(File.Exists(dogPath));
    }

    [TestMethod]
    [DataRow("added", null)]
    [DataRow("added", "")]
    [DataRow("added", "   ")]
    [DataRow("changed-cleared-path", null)]
    [DataRow("changed-cleared-path", "")]
    [DataRow("changed-cleared-path", "   ")]
    public async Task ApplyRefactoringAsync_NullOrWhitespaceDocumentFilePath_ReturnsDtoRefusalAndPreservesWorkspaceUndoAndSiblingBytes(
        string changeKind,
        string? invalidPath)
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync(CancellationToken.None);
        var baseSolution = WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId);
        var sampleLib = baseSolution.Projects.Single(project => project.Name == "SampleLib");
        var cat = sampleLib.Documents.Single(document => document.Name == "Cat.cs");
        var dog = sampleLib.Documents.Single(document => document.Name == "Dog.cs");
        var catOriginalBytes = await File.ReadAllBytesAsync(cat.FilePath!, CancellationToken.None);
        var dogOriginalBytes = await File.ReadAllBytesAsync(dog.FilePath!, CancellationToken.None);
        var siblingEditText = SourceText.From((await cat.GetTextAsync(CancellationToken.None)).ToString() + "\n// valid sibling edit\n");

        var modified = changeKind == "added"
            ? baseSolution
                .WithDocumentText(cat.Id, siblingEditText)
                .AddDocument(
                    DocumentId.CreateNewId(sampleLib.Id, "PathlessAdded.cs"),
                    "PathlessAdded.cs",
                    SourceText.From("namespace SampleLib; public class PathlessAdded { }\n"),
                    filePath: invalidPath)
            : baseSolution
                .WithDocumentText(cat.Id, siblingEditText)
                .WithDocumentFilePath(dog.Id, invalidPath)
                .WithDocumentText(dog.Id, SourceText.From("namespace SampleLib; public class Dog { public int V => 2; }\n"));

        await AssertApplyRefusedAsync(workspace.WorkspaceId, modified, cat.FilePath!, catOriginalBytes, dog.FilePath!, dogOriginalBytes);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    public async Task RebaseModifiedSolutionOntoCurrentAsync_ChangedDocumentWithNullOrWhitespaceFilePath_ThrowsPreviewRebaseConflict(
        string? invalidPath)
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync(CancellationToken.None);
        var original = WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId);
        var sampleLib = original.Projects.Single(project => project.Name == "SampleLib");
        var dog = sampleLib.Documents.Single(document => document.Name == "Dog.cs");
        var cat = sampleLib.Documents.Single(document => document.Name == "Cat.cs");

        var modified = original
            .WithDocumentFilePath(dog.Id, invalidPath)
            .WithDocumentText(dog.Id, SourceText.From("namespace SampleLib; public class Dog { public int V => 1; }\n"));
        var current = original.WithDocumentText(
            cat.Id,
            SourceText.From((await cat.GetTextAsync(CancellationToken.None)).ToString() + "\n// sibling edit\n"));

        await Assert.ThrowsAsync<PreviewRebaseConflictException>(() =>
            RefactoringService.RebaseModifiedSolutionOntoCurrentAsync(
                original,
                modified,
                current,
                CancellationToken.None));
    }

    private static async Task AssertApplyRefusedAsync(
        string workspaceId,
        Solution modified,
        string catPath,
        byte[] catOriginalBytes,
        string dogPath,
        byte[] dogOriginalBytes)
    {
        var versionBefore = WorkspaceManager.GetCurrentVersion(workspaceId);
        var solutionBefore = WorkspaceManager.GetCurrentSolution(workspaceId);
        var changesBefore = ChangeTracker.GetChanges(workspaceId).Count;
        var lastUndoBefore = UndoService.GetLastOperation(workspaceId);

        var token = PreviewStore.Store(
            workspaceId,
            modified,
            versionBefore,
            "Null filepath apply regression",
            diffTruncated: false,
            PreviewKind.CodeAction);

        ApplyResultDto result = await RefactoringService.ApplyRefactoringAsync(
            token,
            "apply_code_action",
            CancellationToken.None);

        Assert.IsFalse(result.Success, "ApplyRefactoringAsync must refuse a null/whitespace document FilePath.");
        Assert.HasCount(0, result.AppliedFiles);
        Assert.IsFalse(string.IsNullOrWhiteSpace(result.Error));
        CollectionAssert.AreEqual(catOriginalBytes, await File.ReadAllBytesAsync(catPath, CancellationToken.None));
        CollectionAssert.AreEqual(dogOriginalBytes, await File.ReadAllBytesAsync(dogPath, CancellationToken.None));
        Assert.AreSame(solutionBefore, WorkspaceManager.GetCurrentSolution(workspaceId));
        Assert.AreEqual(versionBefore, WorkspaceManager.GetCurrentVersion(workspaceId));
        Assert.HasCount(changesBefore, ChangeTracker.GetChanges(workspaceId));
        Assert.AreEqual(lastUndoBefore, UndoService.GetLastOperation(workspaceId));

        ApplyResultDto retry = await RefactoringService.ApplyRefactoringAsync(
            token,
            "apply_code_action",
            CancellationToken.None);
        Assert.IsFalse(retry.Success);
    }
}
