using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Services;

namespace RoslynMcp.Tests;

[TestClass]
public sealed class GeneratedTypeNameValidationTests : InterfaceRouteTestBase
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
    [DataRow("../Evil")]
    [DataRow("123Invalid")]
    [DataRow("class")]
    public async Task ExtractInterface_Refuses_NonIdentifier_InterfaceName(string invalidName)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        UseAcyclicAnimalServiceSignature(workspace);
        await workspace.LoadAsync(CancellationToken.None);

        var sourceFilePath = workspace.GetPath("SampleLib", "AnimalService.cs");

        await Assert.ThrowsAsync<PublicArgumentException>(() =>
            InterfaceExtractionService.PreviewExtractInterfaceAsync(
                workspace.WorkspaceId,
                sourceFilePath,
                "AnimalService",
                invalidName,
                memberNames: null,
                replaceUsages: false,
                CancellationToken.None));
    }

    [TestMethod]
    public async Task ExtractInterface_Refuses_OnDisk_File_Collision()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        UseAcyclicAnimalServiceSignature(workspace);
        await workspace.LoadAsync(CancellationToken.None);

        var sourceFilePath = workspace.GetPath("SampleLib", "AnimalService.cs");
        var collisionPath = workspace.GetPath("SampleLib", "IAnimalService.cs");
        await File.WriteAllTextAsync(collisionPath, "// existing untracked file\n", CancellationToken.None);

        await Assert.ThrowsAsync<PublicInvalidOperationException>(() =>
            InterfaceExtractionService.PreviewExtractInterfaceAsync(
                workspace.WorkspaceId,
                sourceFilePath,
                "AnimalService",
                "IAnimalService",
                memberNames: null,
                replaceUsages: false,
                CancellationToken.None));
    }

    [TestMethod]
    public async Task ExtractInterface_Refuses_Workspace_Document_Collision()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        UseAcyclicAnimalServiceSignature(workspace);
        var collisionPath = workspace.GetPath("SampleLib", "IAnimalService.cs");
        await File.WriteAllTextAsync(collisionPath, "namespace SampleLib;\npublic interface IOtherPlaceholder { }\n", CancellationToken.None);
        await workspace.LoadAsync(CancellationToken.None);
        File.Delete(collisionPath);

        var sourceFilePath = workspace.GetPath("SampleLib", "AnimalService.cs");

        await Assert.ThrowsAsync<PublicInvalidOperationException>(() =>
            InterfaceExtractionService.PreviewExtractInterfaceAsync(
                workspace.WorkspaceId,
                sourceFilePath,
                "AnimalService",
                "IAnimalService",
                memberNames: null,
                replaceUsages: false,
                CancellationToken.None));
    }

    [TestMethod]
    [DataRow("../Evil")]
    [DataRow("123Invalid")]
    [DataRow("class")]
    public async Task SplitServiceWithDi_Refuses_NonIdentifier_PartitionTypeName(string invalidName)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        UseAcyclicAnimalServiceSignature(workspace);
        await workspace.LoadAsync(CancellationToken.None);

        var sourceFilePath = workspace.GetPath("SampleLib", "AnimalService.cs");
        var compositeStore = new CompositePreviewStore();
        var service = CreateSymbolRefactorService(compositeStore);

        await Assert.ThrowsAsync<PublicArgumentException>(() =>
            service.PreviewSplitServiceWithDiAsync(
                workspace.WorkspaceId,
                sourceFilePath,
                "AnimalService",
                [new SplitServicePartition(invalidName, ["GetAllAnimals"])],
                hostRegistrationFile: null,
                CancellationToken.None));
    }

    [TestMethod]
    [DataRow("../Evil")]
    [DataRow("123Invalid")]
    [DataRow("class")]
    public async Task CrossProjectInterfaceRoutes_Refuse_NonIdentifier_InterfaceName(string invalidName)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        AddProjectToCopiedSolution(workspace.RootPath, "Contracts", "net10.0");
        UseAcyclicAnimalServiceSignature(workspace);
        await workspace.LoadAsync(CancellationToken.None);

        var sourceFilePath = workspace.GetPath("SampleLib", "AnimalService.cs");

        await Assert.ThrowsAsync<PublicArgumentException>(() =>
            CrossProjectRefactoringService.PreviewExtractInterfaceAsync(
                workspace.WorkspaceId,
                sourceFilePath,
                "AnimalService",
                invalidName,
                "Contracts",
                CancellationToken.None));

        await Assert.ThrowsAsync<PublicArgumentException>(() =>
            CrossProjectRefactoringService.PreviewDependencyInversionAsync(
                workspace.WorkspaceId,
                sourceFilePath,
                "AnimalService",
                invalidName,
                "Contracts",
                CancellationToken.None));

        await Assert.ThrowsAsync<PublicArgumentException>(() =>
            ExtractAndWireOrchestrator.PreviewExtractAndWireInterfaceAsync(
                workspace.WorkspaceId,
                sourceFilePath,
                "AnimalService",
                invalidName,
                "Contracts",
                updateDiRegistrations: false,
                CancellationToken.None));
    }

    [TestMethod]
    public async Task CrossProjectInterfaceRoutes_Refuse_Workspace_Document_Collision()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        AddProjectToCopiedSolution(workspace.RootPath, "Contracts", "net10.0");
        UseAcyclicAnimalServiceSignature(workspace);
        var collisionPath = workspace.GetPath("Contracts", "IAnimalService.cs");
        await File.WriteAllTextAsync(collisionPath, "namespace Contracts;\npublic interface IOtherPlaceholder { }\n", CancellationToken.None);
        await workspace.LoadAsync(CancellationToken.None);
        File.Delete(collisionPath);

        var sourceFilePath = workspace.GetPath("SampleLib", "AnimalService.cs");

        await Assert.ThrowsAsync<PublicInvalidOperationException>(() =>
            CrossProjectRefactoringService.PreviewExtractInterfaceAsync(
                workspace.WorkspaceId,
                sourceFilePath,
                "AnimalService",
                "IAnimalService",
                "Contracts",
                CancellationToken.None));

        await Assert.ThrowsAsync<PublicInvalidOperationException>(() =>
            CrossProjectRefactoringService.PreviewDependencyInversionAsync(
                workspace.WorkspaceId,
                sourceFilePath,
                "AnimalService",
                "IAnimalService",
                "Contracts",
                CancellationToken.None));

        await Assert.ThrowsAsync<PublicInvalidOperationException>(() =>
            ExtractAndWireOrchestrator.PreviewExtractAndWireInterfaceAsync(
                workspace.WorkspaceId,
                sourceFilePath,
                "AnimalService",
                "IAnimalService",
                "Contracts",
                updateDiRegistrations: false,
                CancellationToken.None));
    }

    [TestMethod]
    public async Task MoveTypeToProject_Refuses_Workspace_Document_Collision_With_Preserved_Message()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        AddProjectToCopiedSolution(workspace.RootPath, "Contracts", "net10.0");
        UseAcyclicAnimalServiceSignature(workspace);
        var collisionPath = workspace.GetPath("Contracts", "AnimalService.cs");
        await File.WriteAllTextAsync(collisionPath, "namespace Contracts;\npublic class OtherPlaceholder { }\n", CancellationToken.None);
        await workspace.LoadAsync(CancellationToken.None);
        File.Delete(collisionPath);

        var sourceFilePath = workspace.GetPath("SampleLib", "AnimalService.cs");

        var exception = await Assert.ThrowsAsync<PublicInvalidOperationException>(() =>
            CrossProjectRefactoringService.PreviewMoveTypeToProjectAsync(
                workspace.WorkspaceId,
                sourceFilePath,
                "AnimalService",
                "Contracts",
                targetNamespace: null,
                CancellationToken.None));

        Assert.AreEqual(
            "Target file already exists. Resolve the destination collision or choose a different destination project before previewing again.",
            exception.Message);
    }

    private static SymbolRefactorService CreateSymbolRefactorService(CompositePreviewStore compositeStore)
    {
        var restructureService = new RestructureService(WorkspaceManager, PreviewStore);
        return new SymbolRefactorService(
            WorkspaceManager,
            RefactoringService,
            EditService,
            restructureService,
            compositeStore,
            DiRegistrationService,
            Helpers.ForkStorageFixtureBoundary.ValidateAsync);
    }
}
