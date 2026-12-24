using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CodeRefactorings;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcp.Core.Models;
using RoslynMcp.Roslyn.Helpers;
using RoslynMcp.Roslyn.Services;

namespace RoslynMcp.Tests;

/// <summary>A preview or its apply never overwrites a file that already occupies a new-file destination.</summary>
[TestClass]
public sealed class DestinationCollisionPreviewApplyTests : IsolatedWorkspaceTestBase
{
    private const string Occupant = "// occupant\n";
    private const string HostSource =
        "namespace SampleLib;\n\npublic class CollisionHost\n{\n    public int Keep() => 1;\n\n    public int Move() => 2;\n}\n";
    private const string TwoTypes =
        "namespace SampleLib;\n\npublic class CollisionStays { }\n\npublic class CollisionMoves { }\n";

    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    [TestMethod]
    [DataRow(true, DisplayName = "file on disk outside the workspace")]
    [DataRow(false, DisplayName = "workspace document")]
    public async Task ExtractTypePreview_OccupiedDestination_ReturnsGuidanceWithoutToken(bool onDiskOnly)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var sourcePath = workspace.GetPath("SampleLib", "CollisionHost.cs");
        await File.WriteAllTextAsync(sourcePath, HostSource);
        var id = await workspace.LoadAsync(CancellationToken.None);
        var target = workspace.GetPath("SampleLib", onDiskOnly ? "CollisionHelper.cs" : "Dog.cs");
        if (onDiskOnly)
            await File.WriteAllTextAsync(target, Occupant);
        var before = await File.ReadAllBytesAsync(target);

        var preview = await TypeExtractionService.PreviewExtractTypeAsync(
            id, sourcePath, "CollisionHost", ["Move"], "CollisionHelper", onDiskOnly ? null : target, CancellationToken.None);

        AssertRefusedPreview(preview);
        CollectionAssert.AreEqual(before, await File.ReadAllBytesAsync(target));
    }

    [TestMethod]
    public async Task MoveTypeToFilePreview_OnDiskDestinationOutsideWorkspace_ReturnsGuidanceWithoutToken()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var sourcePath = workspace.GetPath("SampleLib", "CollisionSource.cs");
        await File.WriteAllTextAsync(sourcePath, TwoTypes);
        var id = await workspace.LoadAsync(CancellationToken.None);
        var target = workspace.GetPath("SampleLib", "CollisionMoves.cs");
        await File.WriteAllTextAsync(target, Occupant);

        var preview = await TypeMoveService.PreviewMoveTypeToFileAsync(
            id, sourcePath, "CollisionMoves", null, CancellationToken.None);

        AssertRefusedPreview(preview);
        Assert.AreEqual(Occupant, await File.ReadAllTextAsync(target));
    }

    [TestMethod]
    [DataRow("created-after-preview")]
    [DataRow("provider-adds-over-disk-file")]
    [DataRow("provider-adds-over-workspace-document-missing-on-disk")]
    [DataRow("replaced-path-still-held-by-linked-owner")]
    public async Task Apply_NewFileDestinationOccupied_RefusesWithoutWriting(string shape)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var sourcePath = workspace.GetPath("SampleLib", "CollisionSource.cs");
        await File.WriteAllTextAsync(sourcePath, TwoTypes);
        var linkedPath = workspace.GetPath("SampleLib", "CollisionLinked.cs");
        if (shape == "replaced-path-still-held-by-linked-owner")
        {
            await File.WriteAllTextAsync(linkedPath, Occupant);
            var appProject = workspace.GetPath("SampleApp", "SampleApp.csproj");
            await File.WriteAllTextAsync(appProject, (await File.ReadAllTextAsync(appProject)).Replace("</Project>",
                "<ItemGroup><Compile Include=\"../SampleLib/CollisionLinked.cs\" Link=\"CollisionLinked.cs\" /></ItemGroup></Project>",
                StringComparison.Ordinal));
        }

        var id = await workspace.LoadAsync(CancellationToken.None);
        string target;
        string token;
        switch (shape)
        {
            case "created-after-preview":
                target = workspace.GetPath("SampleLib", "CollisionMoves.cs");
                token = (await TypeMoveService.PreviewMoveTypeToFileAsync(
                    id, sourcePath, "CollisionMoves", null, CancellationToken.None)).PreviewToken;
                await File.WriteAllTextAsync(target, Occupant);
                break;
            case "provider-adds-over-disk-file":
                target = workspace.GetPath("SampleLib", "CollisionProvided.cs");
                await File.WriteAllTextAsync(target, Occupant);
                token = await PreviewProviderAddAsync(id, sourcePath, target);
                break;
            case "provider-adds-over-workspace-document-missing-on-disk":
                target = workspace.GetPath("SampleLib", "Dog.cs");
                File.Delete(target);
                token = await PreviewProviderAddAsync(id, sourcePath, target);
                break;
            default:
                target = linkedPath;
                var current = WorkspaceManager.GetCurrentSolution(id);
                var owned = current.Projects.Single(project => project.Name == "SampleLib").Documents
                    .Single(document => document.Name == "CollisionLinked.cs");
                var replaced = current.RemoveDocument(owned.Id).AddDocument(DocumentId.CreateNewId(owned.Project.Id),
                    owned.Name, SourceText.From("// replacement\n"), filePath: owned.FilePath);
                token = PreviewStore.Store(id, replaced, WorkspaceManager.GetCurrentVersion(id), "replace linked");
                break;
        }

        var existed = File.Exists(target);
        var before = existed ? await File.ReadAllBytesAsync(target) : [];

        var result = await RefactoringService.ApplyRefactoringAsync(token, "test_apply", CancellationToken.None);

        Assert.IsFalse(result.Success);
        Assert.IsEmpty(result.AppliedFiles);
        StringAssert.Contains(result.Error, "already occupied");
        Assert.AreEqual(existed, File.Exists(target));
        if (existed)
            CollectionAssert.AreEqual(before, await File.ReadAllBytesAsync(target));
        Assert.AreEqual(TwoTypes, await File.ReadAllTextAsync(sourcePath));
    }

    private static void AssertRefusedPreview(RefactoringPreviewDto preview)
    {
        Assert.AreEqual(string.Empty, preview.PreviewToken);
        Assert.IsEmpty(preview.Changes);
        StringAssert.Contains(preview.GuidanceMessage, "already exists");
    }

    private static async Task<string> PreviewProviderAddAsync(string workspaceId, string sourcePath, string target)
    {
        var service = new CodeActionService(
            WorkspaceManager,
            PreviewStore,
            NullLogger<CodeActionService>.Instance,
            () => new FeatureProviderLoadResult<CodeFixProvider>([], []),
            () => new FeatureProviderLoadResult<CodeRefactoringProvider>(
                ImmutableArray.Create<CodeRefactoringProvider>(new AddFileProvider(target)), []));
        var preview = await service.PreviewCodeActionAsync(
            workspaceId, sourcePath, 1, 1, null, null, 0, CancellationToken.None);
        return preview.PreviewToken;
    }

    private sealed class AddFileProvider(string target) : CodeRefactoringProvider
    {
        public override Task ComputeRefactoringsAsync(CodeRefactoringContext context)
        {
            context.RegisterRefactoring(CodeAction.Create("Add file", _ => Task.FromResult(context.Document.Project
                .AddDocument(Path.GetFileName(target), SourceText.From("// generated\n"), filePath: target)
                .Project.Solution), equivalenceKey: "add-file"));
            return Task.CompletedTask;
        }
    }
}
