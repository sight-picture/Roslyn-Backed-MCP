using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using RoslynMcp.Core.Models;
using RoslynMcp.Roslyn.Helpers;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// Regression tests for <c>apply-with-verify-misses-linked-owners-and-dependents</c>:
/// <list type="number">
/// <item><description>
/// An apply that breaks a linked owner (another project linking the same physical file)
/// or a dependent project is caught and rolled back (or reported), not <c>applied</c>.
/// </description></item>
/// <item><description>
/// Linked sibling documents in the live workspace have current text when verification
/// compiles them after apply.
/// </description></item>
/// </list>
/// </summary>
[TestClass]
public sealed class ApplyWithVerifyLinkedAndDependentTests
{
    [TestMethod]
    public async Task ApplyWithVerify_BreakingLinkedOwner_RollsBackAsync()
    {
        using var fixture = await CreateLinkedOwnerWorkspaceAsync(CancellationToken.None);
        using var services = TestServiceContainer.Create(new ValidationServiceOptions());
        var loaded = await services.WorkspaceManager.LoadAsync(fixture.SolutionPath, CancellationToken.None);

        var token = StoreSharedFileBreakingPreview(services, loaded.WorkspaceId, fixture.SharedFilePath);
        var outcome = await services.ApplyUndoWorkflowService.ApplyWithVerifyAsync(
            token, rollbackOnError: true, force: false, CancellationToken.None);

        var rolledBack = outcome as ApplyVerifyOutcome.RolledBack;
        Assert.IsNotNull(rolledBack,
            $"Breaking a linked owner must roll back, not report {outcome.GetType().Name}.");
        Assert.IsTrue(rolledBack.Reverted, "Rollback must succeed.");
        Assert.IsTrue(rolledBack.IntroducedErrors.Count > 0, "IntroducedErrors must include the linked owner's compile error.");

        var diskText = await File.ReadAllTextAsync(fixture.SharedFilePath, CancellationToken.None);
        StringAssert.Contains(diskText, "public static int Value => 1;",
            "Rollback must restore the original Shared.cs content on disk.");
    }

    [TestMethod]
    public async Task ApplyWithVerify_BreakingLinkedOwner_NoRollback_KeepsLinkedSiblingCurrentInWorkspaceAsync()
    {
        using var fixture = await CreateLinkedOwnerWorkspaceAsync(CancellationToken.None);
        using var services = TestServiceContainer.Create(new ValidationServiceOptions());
        var loaded = await services.WorkspaceManager.LoadAsync(fixture.SolutionPath, CancellationToken.None);

        var token = StoreSharedFileBreakingPreview(services, loaded.WorkspaceId, fixture.SharedFilePath);
        var outcome = await services.ApplyUndoWorkflowService.ApplyWithVerifyAsync(
            token, rollbackOnError: false, force: false, CancellationToken.None);

        var withErrors = outcome as ApplyVerifyOutcome.AppliedWithErrors;
        Assert.IsNotNull(withErrors,
            $"Breaking a linked owner with rollbackOnError=false must report AppliedWithErrors, not {outcome.GetType().Name}.");
        Assert.IsTrue(withErrors.IntroducedErrors.Count > 0, "IntroducedErrors must include the linked owner's compile error.");

        var currentSolution = services.WorkspaceManager.GetCurrentSolution(loaded.WorkspaceId);
        var linkedDocs = SymbolResolver.FindDocuments(currentSolution, fixture.SharedFilePath).ToList();
        Assert.AreEqual(2, linkedDocs.Count, "Both ProjA and ProjB must own linked documents for Shared.cs.");

        foreach (var doc in linkedDocs)
        {
            var text = (await doc.GetTextAsync(CancellationToken.None)).ToString();
            StringAssert.Contains(text, "BrokenForProjB",
                $"Linked sibling document in project '{doc.Project.Name}' must have the current post-apply text.");
        }
    }

    [TestMethod]
    public async Task ApplyWithVerify_BreakingDependentProject_RollsBackAsync()
    {
        using var fixture = await CreateDependentWorkspaceAsync(CancellationToken.None);
        using var services = TestServiceContainer.Create(new ValidationServiceOptions());
        var loaded = await services.WorkspaceManager.LoadAsync(fixture.SolutionPath, CancellationToken.None);

        var solution = services.WorkspaceManager.GetCurrentSolution(loaded.WorkspaceId);
        var libDoc = SymbolResolver.FindDocument(solution, fixture.LibFilePath)!;
        var brokenLibText = SourceText.From(
            "namespace Lib;\npublic static class Helper { public static int RenamedValue() => 1; }\n");
        var modified = solution.WithDocumentText(libDoc.Id, brokenLibText);
        var token = services.PreviewStore.Store(
            loaded.WorkspaceId, modified, workspaceVersion: 1, description: "break dependent");

        var outcome = await services.ApplyUndoWorkflowService.ApplyWithVerifyAsync(
            token, rollbackOnError: true, force: false, CancellationToken.None);

        var rolledBack = outcome as ApplyVerifyOutcome.RolledBack;
        Assert.IsNotNull(rolledBack,
            $"Breaking a dependent project must roll back, not report {outcome.GetType().Name}.");
        Assert.IsTrue(rolledBack.Reverted, "Rollback must succeed.");
        Assert.IsTrue(
            rolledBack.IntroducedErrors.Any(d => d.Id == "CS0117"),
            $"IntroducedErrors must include CS0117 from the dependent project. Got: [{string.Join(", ", rolledBack.IntroducedErrors.Select(e => e.Id))}]");

        var diskText = await File.ReadAllTextAsync(fixture.LibFilePath, CancellationToken.None);
        StringAssert.Contains(diskText, "public static int Value() => 1;");
    }

    private static string StoreSharedFileBreakingPreview(
        TestServiceContainer services,
        string workspaceId,
        string sharedFilePath)
    {
        var solution = services.WorkspaceManager.GetCurrentSolution(workspaceId);
        var projADoc = solution.Projects
            .Single(p => string.Equals(p.Name, "ProjA", StringComparison.OrdinalIgnoreCase))
            .Documents
            .Single(d => d.FilePath is not null && FileSystemPath.Comparer.Equals(
                PhysicalPathResolver.Resolve(d.FilePath), PhysicalPathResolver.Resolve(sharedFilePath)));

        // Deliberately modify ONLY ProjA's DocumentId (simulating single-project preview tools)
        // with code that still compiles in ProjA but fails under ProjB's #if PROJB symbol.
        var brokenText = SourceText.From(
            """
            namespace Shared;
            public static class SharedApi
            {
            #if PROJB
                public static int Value => BrokenForProjB;
            #else
                public static int Value => 1;
            #endif
            }
            """);
        var modified = solution.WithDocumentText(projADoc.Id, brokenText);
        return services.PreviewStore.Store(
            workspaceId, modified, workspaceVersion: 1, description: "modify linked shared file");
    }

    private static async Task<LinkedFixture> CreateLinkedOwnerWorkspaceAsync(CancellationToken ct)
    {
        var root = Path.Combine(Path.GetTempPath(), $"roslyn-mcp-linked-verify-{Guid.NewGuid():N}");
        var projADir = Path.Combine(root, "ProjA");
        var projBDir = Path.Combine(root, "ProjB");
        var sharedDir = Path.Combine(root, "Shared");
        Directory.CreateDirectory(projADir);
        Directory.CreateDirectory(projBDir);
        Directory.CreateDirectory(sharedDir);

        var sharedPath = Path.Combine(sharedDir, "Shared.cs");
        await File.WriteAllTextAsync(
            sharedPath,
            """
            namespace Shared;
            public static class SharedApi
            {
                public static int Value => 1;
            }
            """,
            ct);

        var projACsproj = Path.Combine(projADir, "ProjA.csproj");
        await File.WriteAllTextAsync(
            projACsproj,
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="..\Shared\Shared.cs" Link="Shared.cs" />
              </ItemGroup>
            </Project>
            """,
            ct);

        var projBCsproj = Path.Combine(projBDir, "ProjB.csproj");
        await File.WriteAllTextAsync(
            projBCsproj,
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
                <DefineConstants>$(DefineConstants);PROJB</DefineConstants>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="..\Shared\Shared.cs" Link="Shared.cs" />
              </ItemGroup>
            </Project>
            """,
            ct);

        var slnxPath = Path.Combine(root, "LinkedTest.slnx");
        await File.WriteAllTextAsync(
            slnxPath,
            """
            <Solution>
              <Project Path="ProjA/ProjA.csproj" />
              <Project Path="ProjB/ProjB.csproj" />
            </Solution>
            """,
            ct);

        return new LinkedFixture(root, slnxPath, sharedPath);
    }

    private static async Task<DependentFixture> CreateDependentWorkspaceAsync(CancellationToken ct)
    {
        var root = Path.Combine(Path.GetTempPath(), $"roslyn-mcp-dep-verify-{Guid.NewGuid():N}");
        var libDir = Path.Combine(root, "Lib");
        var appDir = Path.Combine(root, "App");
        Directory.CreateDirectory(libDir);
        Directory.CreateDirectory(appDir);

        var libFilePath = Path.Combine(libDir, "Helper.cs");
        await File.WriteAllTextAsync(
            libFilePath,
            "namespace Lib;\npublic static class Helper { public static int Value() => 1; }\n",
            ct);
        await File.WriteAllTextAsync(
            Path.Combine(appDir, "Consumer.cs"),
            "namespace App;\npublic static class Consumer { public static int Use() => Lib.Helper.Value(); }\n",
            ct);

        await File.WriteAllTextAsync(
            Path.Combine(libDir, "Lib.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """,
            ct);
        await File.WriteAllTextAsync(
            Path.Combine(appDir, "App.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="..\Lib\Lib.csproj" />
              </ItemGroup>
            </Project>
            """,
            ct);

        var slnxPath = Path.Combine(root, "DependentTest.slnx");
        await File.WriteAllTextAsync(
            slnxPath,
            """
            <Solution>
              <Project Path="Lib/Lib.csproj" />
              <Project Path="App/App.csproj" />
            </Solution>
            """,
            ct);

        return new DependentFixture(root, slnxPath, libFilePath);
    }

    private sealed record LinkedFixture(string RootDir, string SolutionPath, string SharedFilePath) : IDisposable
    {
        public void Dispose()
        {
            if (Directory.Exists(RootDir))
            {
                Directory.Delete(RootDir, recursive: true);
            }
        }
    }

    private sealed record DependentFixture(string RootDir, string SolutionPath, string LibFilePath) : IDisposable
    {
        public void Dispose()
        {
            if (Directory.Exists(RootDir))
            {
                Directory.Delete(RootDir, recursive: true);
            }
        }
    }
}
