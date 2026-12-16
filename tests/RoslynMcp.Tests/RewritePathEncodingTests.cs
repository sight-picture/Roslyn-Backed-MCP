using System.Text;
using Microsoft.CodeAnalysis;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Services;

namespace RoslynMcp.Tests;

/// <summary>
/// Rewrite previews that re-wrap an existing document's text must keep that document's
/// encoding, so the applied file keeps its byte-order mark
/// (<c>rewrite-paths-drop-document-encoding</c>).
/// </summary>
[TestClass]
public sealed class RewritePathEncodingTests : OwnedRefactoringTestBase
{
    private const string Utf16 = "utf-16";
    private const string Utf8Bom = "utf-8-bom";

    private const string RestructureSource =
        """
        namespace SampleLib;

        public static class RewriteEncodingRestructure
        {
            public static int Run(int value) => value + 0;
        }
        """;

    [TestMethod]
    [DataRow(Utf16)]
    [DataRow(Utf8Bom)]
    public async Task Restructure_Apply_KeepsDocumentEncoding(string encodingName)
    {
        var (workspaceId, paths) = await LoadAsync(encodingName, ("RewriteEncodingRestructure.cs", RestructureSource));
        var service = new RestructureService(Services.WorkspaceManager, Services.PreviewStore);

        var preview = await service.PreviewRestructureAsync(
            workspaceId, "__x__ + 0", "__x__", new RestructureScope(paths[0], null), CancellationToken.None);
        await ApplyAsync(preview);

        await AssertEncodedAsync(paths[0], encodingName, "=> value;");
    }

    [TestMethod]
    public async Task RestructureOnSolution_KeepsDocumentEncoding()
    {
        var (workspaceId, paths) = await LoadAsync(Utf16, ("RewriteEncodingRestructure.cs", RestructureSource));
        var service = new RestructureService(Services.WorkspaceManager, Services.PreviewStore);
        var solution = Services.WorkspaceManager.GetCurrentSolution(workspaceId);

        var result = await service.PreviewRestructureOnSolutionAsync(
            solution, "__x__ + 0", "__x__", new RestructureScope(paths[0], null), CancellationToken.None);

        var documentId = result.NewSolution.GetDocumentIdsWithFilePath(paths[0]).Single();
        var text = await result.NewSolution.GetDocument(documentId)!.GetTextAsync();
        Assert.AreEqual(Encoding.Unicode.CodePage, text.Encoding?.CodePage);
    }

    [TestMethod]
    public async Task ReplaceStringLiterals_Apply_KeepsDocumentEncoding()
    {
        var (workspaceId, paths) = await LoadAsync(Utf16, ("RewriteEncodingLiteral.cs",
            """
            namespace SampleLib;

            public static class RewriteEncodingLiteral
            {
                public static string? Run() => System.Environment.GetEnvironmentVariable("rewrite-encoding-literal");
            }
            """));
        var service = new StringLiteralReplaceService(Services.WorkspaceManager, Services.PreviewStore);

        var preview = await service.PreviewReplaceAsync(
            workspaceId,
            [new StringLiteralReplacementDto("rewrite-encoding-literal", "System.String.Empty")],
            new RestructureScope(paths[0], null),
            CancellationToken.None);
        await ApplyAsync(preview);

        await AssertEncodedAsync(paths[0], Utf16, "GetEnvironmentVariable(System.String.Empty)");
    }

    [TestMethod]
    [DataRow(0, "Sum(RewriteSumArgs rewriteSumArgs)")]
    [DataRow(1, "new RewriteSumArgs(1, 2)")]
    public async Task ParameterObject_Apply_KeepsDocumentEncoding(int fileIndex, string expected)
    {
        var (workspaceId, paths) = await LoadAsync(Utf16,
            ("RewriteEncodingTarget.cs",
                """
                namespace SampleLib;

                public static class RewriteEncodingTarget
                {
                    public static int Sum(int left, int right) => left + right;
                }
                """),
            ("RewriteEncodingCaller.cs",
                """
                namespace SampleLib;

                public static class RewriteEncodingCaller
                {
                    public static int Run() => RewriteEncodingTarget.Sum(1, 2);
                }
                """));

        var preview = await Services.ParameterObjectService.PreviewParameterObjectAsync(
            workspaceId,
            SymbolLocator.ByMetadataName("SampleLib.RewriteEncodingTarget.Sum"),
            new ParameterObjectPreviewRequest(["left", "right"], "RewriteSumArgs"),
            CancellationToken.None);
        await ApplyAsync(preview);

        await AssertEncodedAsync(paths[fileIndex], Utf16, expected);
    }

    private async Task<(string WorkspaceId, string[] Paths)> LoadAsync(
        string encodingName, params (string Name, string Source)[] files)
    {
        var solutionPath = CreateSampleSolutionCopy();
        var libraryDirectory = Path.Combine(Path.GetDirectoryName(solutionPath)!, "SampleLib");
        var paths = new string[files.Length];
        for (var i = 0; i < files.Length; i++)
        {
            paths[i] = Path.Combine(libraryDirectory, files[i].Name);
            await File.WriteAllTextAsync(paths[i], files[i].Source, EncodingFor(encodingName));
        }

        var load = await Services.WorkspaceManager.LoadAsync(solutionPath, CancellationToken.None);
        return (load.WorkspaceId, paths);
    }

    private async Task ApplyAsync(RefactoringPreviewDto preview)
    {
        var applied = await Services.RefactoringService.ApplyRefactoringAsync(
            preview.PreviewToken, "test_apply", CancellationToken.None);
        Assert.IsTrue(applied.Success, applied.Error);
    }

    private static Encoding EncodingFor(string name) => name == Utf16
        ? new UnicodeEncoding(bigEndian: false, byteOrderMark: true)
        : new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

    private static async Task AssertEncodedAsync(string path, string encodingName, string expected)
    {
        var encoding = EncodingFor(encodingName);
        var bytes = await File.ReadAllBytesAsync(path);
        var preamble = encoding.GetPreamble();
        CollectionAssert.AreEqual(preamble, bytes.Take(preamble.Length).ToArray(),
            $"'{Path.GetFileName(path)}' lost its {encodingName} byte-order mark.");
        StringAssert.Contains(encoding.GetString(bytes, preamble.Length, bytes.Length - preamble.Length), expected);
    }
}
