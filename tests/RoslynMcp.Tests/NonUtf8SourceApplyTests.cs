using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

[TestClass]
public sealed class NonUtf8SourceApplyTests
{
    private static readonly byte[] Utf8ReplacementSequence = [0xEF, 0xBF, 0xBD];

    [TestMethod]
    public async Task RefactoringService_FormatDocumentApply_RefusesBomLessLatin1WithoutCorruptingBytesAsync()
    {
        using var fixture = CreateTempProject(out var csprojPath);
        var csPath = Path.Combine(fixture.DirectoryPath, "Sample.cs");
        var originalBytes = Encoding.Latin1.GetBytes(
            "// Café\nnamespace Demo;\npublic class Sample { public int   Value { get; } }\n");
        await File.WriteAllBytesAsync(csPath, originalBytes);

        using var services = TestServiceContainer.Create(new ValidationServiceOptions());
        var loaded = await services.WorkspaceManager.LoadAsync(csprojPath, CancellationToken.None);

        var preview = await services.RefactoringService.PreviewFormatDocumentAsync(
            loaded.WorkspaceId, csPath, CancellationToken.None);
        var result = await services.RefactoringService.ApplyRefactoringAsync(
            preview.PreviewToken, "format_document_apply", CancellationToken.None);

        var afterBytes = await File.ReadAllBytesAsync(csPath);
        AssertPreservedOrRefused(result.Success, originalBytes, afterBytes);
        Assert.IsFalse(result.Success, "BOM-less Latin-1 source must be refused before any write.");
        Assert.IsEmpty(result.AppliedFiles);
    }

    [TestMethod]
    public async Task EditService_ApplyTextEdits_RefusesBomLessLatin1WithoutCorruptingBytesAsync()
    {
        using var fixture = CreateTempProject(out var csprojPath);
        var csPath = Path.Combine(fixture.DirectoryPath, "Sample.cs");
        var originalBytes = Encoding.Latin1.GetBytes(
            "// Café\nnamespace Demo;\npublic class Sample\n{\n    public int Value => 1;\n}\n");
        await File.WriteAllBytesAsync(csPath, originalBytes);

        using var services = TestServiceContainer.Create(new ValidationServiceOptions());
        var loaded = await services.WorkspaceManager.LoadAsync(csprojPath, CancellationToken.None);

        var result = await services.EditService.ApplyTextEditsAsync(
            loaded.WorkspaceId,
            csPath,
            [new TextEditDto(5, 25, 5, 26, "2")],
            "apply_text_edit",
            CancellationToken.None);

        var afterBytes = await File.ReadAllBytesAsync(csPath);
        AssertPreservedOrRefused(result.Success, originalBytes, afterBytes);
        Assert.IsFalse(result.Success, "BOM-less Latin-1 source must be refused before any write.");
        Assert.AreEqual(0, result.EditsApplied);
    }

    [TestMethod]
    public async Task EditService_ApplyMultiFileTextEdits_RefusesEntireBatchWhenAnyFileIsBomLessLatin1Async()
    {
        using var fixture = CreateTempProject(out var csprojPath);
        var utf8Path = Path.Combine(fixture.DirectoryPath, "Clean.cs");
        var latin1Path = Path.Combine(fixture.DirectoryPath, "Latin1.cs");

        var utf8Bytes = Encoding.UTF8.GetBytes(
            "namespace Demo;\npublic class Clean\n{\n    public int First => 1;\n}\n");
        var latin1Bytes = Encoding.Latin1.GetBytes(
            "// Café\nnamespace Demo;\npublic class Latin1\n{\n    public int Second => 1;\n}\n");

        await File.WriteAllBytesAsync(utf8Path, utf8Bytes);
        await File.WriteAllBytesAsync(latin1Path, latin1Bytes);

        using var services = TestServiceContainer.Create(new ValidationServiceOptions());
        var loaded = await services.WorkspaceManager.LoadAsync(csprojPath, CancellationToken.None);

        var result = await services.EditService.ApplyMultiFileTextEditsAsync(
            loaded.WorkspaceId,
            [
                new FileEditsDto(utf8Path, [new TextEditDto(4, 25, 4, 26, "2")]),
                new FileEditsDto(latin1Path, [new TextEditDto(5, 26, 5, 27, "2")]),
            ],
            "apply_multi_file_edit",
            CancellationToken.None);

        Assert.IsFalse(result.Success, "Batch containing a BOM-less Latin-1 file must refuse before any write.");
        Assert.AreEqual(0, result.FilesModified);
        CollectionAssert.AreEqual(utf8Bytes, await File.ReadAllBytesAsync(utf8Path),
            "Clean sibling file must remain untouched when batch refuses.");
        CollectionAssert.AreEqual(latin1Bytes, await File.ReadAllBytesAsync(latin1Path),
            "BOM-less Latin-1 file must remain byte-identical when batch refuses.");
    }

    [TestMethod]
    public async Task CompositeApplyOrchestrator_ApplyComposite_RefusesBomLessLatin1BeforeAnyWriteAsync()
    {
        using var fixture = CreateTempProject(out var csprojPath);
        var latin1Path = Path.Combine(fixture.DirectoryPath, "Service.cs");
        var createdPath = Path.Combine(fixture.DirectoryPath, "Partition.cs");
        var originalBytes = Encoding.Latin1.GetBytes(
            "// Café\nnamespace Demo;\npublic class Service { }\n");
        await File.WriteAllBytesAsync(latin1Path, originalBytes);

        using var services = TestServiceContainer.Create(new ValidationServiceOptions());
        var loaded = await services.WorkspaceManager.LoadAsync(csprojPath, CancellationToken.None);

        var store = new CompositePreviewStore();
        var token = store.Store(
            loaded.WorkspaceId,
            loaded.WorkspaceVersion,
            "Composite test",
            [
                new CompositeFileMutation(
                    createdPath,
                    "namespace Demo;\npublic class Partition { }\n",
                    CompositeFileMutationMode.Create),
                new CompositeFileMutation(
                    latin1Path,
                    "// \uFFFD\nnamespace Demo;\npublic class Service { public int X { get; } }\n",
                    CompositeFileMutationMode.Edit),
            ]);

        var orchestrator = new CompositeApplyOrchestrator(
            services.WorkspaceManager,
            store,
            services.ChangeTracker,
            NullLogger<CompositeApplyOrchestrator>.Instance);
        var admission = new CompositeRedemptionAdmission(
            loaded.WorkspaceId,
            (_, _, _) => Task.CompletedTask);

        var result = await orchestrator.ApplyCompositeAsync(token, admission, CancellationToken.None);

        Assert.IsFalse(result.Success, "Composite apply targeting a BOM-less Latin-1 file must refuse before any write.");
        Assert.IsEmpty(result.AppliedFiles);
        Assert.IsFalse(File.Exists(createdPath), "Create mutation must not run when a Modify target refuses.");
        CollectionAssert.AreEqual(originalBytes, await File.ReadAllBytesAsync(latin1Path));
    }

    [TestMethod]
    public async Task DocumentSetPersistence_PreservesUtf8BomAndUtf16LeOnApplyAsync()
    {
        using var fixture = CreateTempProject(out var csprojPath);
        var utf8BomPath = Path.Combine(fixture.DirectoryPath, "Utf8Bom.cs");
        var utf16Path = Path.Combine(fixture.DirectoryPath, "Utf16Le.cs");

        var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        var utf16Le = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);

        await File.WriteAllBytesAsync(
            utf8BomPath,
            [.. utf8Bom.GetPreamble(), .. utf8Bom.GetBytes("// Café\nnamespace Demo;\npublic class Utf8Bom { public int   A { get; } }\n")]);
        await File.WriteAllBytesAsync(
            utf16Path,
            [.. utf16Le.GetPreamble(), .. utf16Le.GetBytes("// Café\nnamespace Demo;\npublic class Utf16Le { public int   B { get; } }\n")]);

        using var services = TestServiceContainer.Create(new ValidationServiceOptions());
        var loaded = await services.WorkspaceManager.LoadAsync(csprojPath, CancellationToken.None);

        var preview1 = await services.RefactoringService.PreviewFormatDocumentAsync(
            loaded.WorkspaceId, utf8BomPath, CancellationToken.None);
        var apply1 = await services.RefactoringService.ApplyRefactoringAsync(
            preview1.PreviewToken, "format_document_apply", CancellationToken.None);
        Assert.IsTrue(apply1.Success, apply1.Error);

        var preview2 = await services.RefactoringService.PreviewFormatDocumentAsync(
            loaded.WorkspaceId, utf16Path, CancellationToken.None);
        var apply2 = await services.RefactoringService.ApplyRefactoringAsync(
            preview2.PreviewToken, "format_document_apply", CancellationToken.None);
        Assert.IsTrue(apply2.Success, apply2.Error);

        var utf8After = await File.ReadAllBytesAsync(utf8BomPath);
        var utf16After = await File.ReadAllBytesAsync(utf16Path);

        Assert.IsTrue(utf8After.AsSpan().StartsWith(utf8Bom.GetPreamble()), "UTF-8 BOM must be preserved.");
        Assert.IsTrue(utf16After.AsSpan().StartsWith(utf16Le.GetPreamble()), "UTF-16 LE BOM must be preserved.");
        StringAssert.Contains(utf16Le.GetString(utf16After, utf16Le.GetPreamble().Length, utf16After.Length - utf16Le.GetPreamble().Length), "Café");
    }

    private static void AssertPreservedOrRefused(bool success, byte[] originalBytes, byte[] afterBytes)
    {
        if (success)
        {
            Assert.IsFalse(afterBytes.AsSpan().IndexOf(Utf8ReplacementSequence) >= 0,
                "Successful apply wrote U+FFFD replacement bytes over non-UTF-8 source.");
            CollectionAssert.AreEqual(originalBytes, afterBytes);
        }
        else
        {
            CollectionAssert.AreEqual(originalBytes, afterBytes,
                "Refused apply must leave the on-disk file byte-for-byte untouched.");
        }
    }

    private static TempDirectoryFixture CreateTempProject(out string csprojPath)
    {
        var fixture = new TempDirectoryFixture();
        csprojPath = Path.Combine(fixture.DirectoryPath, "Demo.csproj");
        File.WriteAllText(
            csprojPath,
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """);
        return fixture;
    }

    private sealed class TempDirectoryFixture : IDisposable
    {
        public string DirectoryPath { get; } = Path.Combine(
            Path.GetTempPath(),
            "roslynmcp-nonutf8-" + Guid.NewGuid().ToString("N"));

        public TempDirectoryFixture() => Directory.CreateDirectory(DirectoryPath);

        public void Dispose() => TestFixtureFileSystem.DeleteDirectoryIfExists(DirectoryPath);
    }
}
