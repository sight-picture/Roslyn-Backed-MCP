using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

[TestClass]
public sealed class OrganizeUsingsDisabledTextTests : IsolatedWorkspaceTestBase
{
    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    [TestMethod]
    public async Task OrganizeUsings_WithDisabledIfBlockBeforeUnusedUsing_KeepsGuardedBlockByteIdentical()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string guardedBlock = "#if LEGACY_IMPORT\nusing System.Xml;\n#endif";
        var targetFile = workspace.GetPath("SampleLib", "DisabledImportTarget.cs");
        await File.WriteAllTextAsync(
            targetFile,
            $$"""
            using System.Diagnostics;
            {{guardedBlock}}
            using System.Text;

            namespace SampleLib;

            public sealed class DisabledImportTarget
            {
                public long Describe() => Stopwatch.GetTimestamp();
            }
            """);

        var wsId = await workspace.LoadAsync(CancellationToken.None);
        var preview = await RefactoringService.PreviewOrganizeUsingsAsync(wsId, targetFile, CancellationToken.None);
        var apply = await RefactoringService.ApplyRefactoringAsync(preview.PreviewToken, "test_apply", CancellationToken.None);
        Assert.IsTrue(apply.Success, apply.Error);

        var updated = (await File.ReadAllTextAsync(targetFile)).Replace("\r\n", "\n", StringComparison.Ordinal);
        StringAssert.Contains(updated, guardedBlock);
        Assert.IsFalse(updated.Contains("using System.Text;", StringComparison.Ordinal), updated);
        StringAssert.Contains(updated, "using System.Diagnostics;");
    }

    [TestMethod]
    public async Task OrganizeUsings_WithMixedDirectiveAndPlainUnusedUsings_KeepsGuardedBlockByteIdentical()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string guardedBlock = "#if LEGACY_IMPORT\nusing System.Xml;\n#endif";
        var targetFile = workspace.GetPath("SampleLib", "MixedDisabledImportTarget.cs");
        await File.WriteAllTextAsync(
            targetFile,
            $$"""
            using System.Diagnostics;
            {{guardedBlock}}
            using System.Text;
            using System.Collections.Generic;

            namespace SampleLib;

            public sealed class MixedDisabledImportTarget
            {
                public long Describe() => Stopwatch.GetTimestamp();
            }
            """);

        var wsId = await workspace.LoadAsync(CancellationToken.None);
        var preview = await RefactoringService.PreviewOrganizeUsingsAsync(wsId, targetFile, CancellationToken.None);
        var apply = await RefactoringService.ApplyRefactoringAsync(preview.PreviewToken, "test_apply", CancellationToken.None);
        Assert.IsTrue(apply.Success, apply.Error);

        var updated = (await File.ReadAllTextAsync(targetFile)).Replace("\r\n", "\n", StringComparison.Ordinal);
        StringAssert.Contains(updated, guardedBlock);
        Assert.IsFalse(updated.Contains("using System.Text;", StringComparison.Ordinal), updated);
        Assert.IsFalse(updated.Contains("using System.Collections.Generic;", StringComparison.Ordinal), updated);
        StringAssert.Contains(updated, "using System.Diagnostics;");
    }

    [TestMethod]
    public async Task RemoveUnusedUsingsAsync_WithMixedDirectiveAndPlainUnusedUsings_KeepsGuardedBlockByteIdentical()
    {
        using var workspace = new AdhocWorkspace();
        const string guardedBlock = "#if LEGACY_IMPORT\nusing System.Xml;\n#endif";
        var source = $$"""
            using System;
            {{guardedBlock}}
            using System.Text;
            using System.Collections.Generic;

            public sealed class Target
            {
                public string Describe() => System.Environment.NewLine;
            }
            """;
        var project = workspace.AddProject("Cleanup", LanguageNames.CSharp)
            .AddMetadataReference(MetadataReference.CreateFromFile(typeof(object).Assembly.Location))
            .WithCompilationOptions(new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var document = project.AddDocument("Target.cs", SourceText.From(source));

        var updatedSolution = await TypeMoveService.RemoveUnusedUsingsAsync(
            document.Project.Solution, document.Id, CancellationToken.None);
        var updatedText = (await updatedSolution.GetDocument(document.Id)!.GetTextAsync(CancellationToken.None))
            .ToString()
            .Replace("\r\n", "\n", StringComparison.Ordinal);

        StringAssert.Contains(updatedText, guardedBlock);
        Assert.IsFalse(updatedText.Contains("using System.Text;", StringComparison.Ordinal), updatedText);
        Assert.IsFalse(updatedText.Contains("using System.Collections.Generic;", StringComparison.Ordinal), updatedText);
    }
}
