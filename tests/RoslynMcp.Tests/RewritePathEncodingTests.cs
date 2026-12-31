using System.Text;
using System.Xml.Linq;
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

    // Apply boundary for physical-file reconciliation (parameter-object-physical-diff-reconciliation):
    // one physical file owned by several project documents, previewed, applied and verified.

    [TestMethod]
    [DataRow("#if NET10_0\n public static int Run() => MultiTargetMath.Sum(1, 2);\n#endif", false)]
    [DataRow("", false)]
    [DataRow("#if NET10_0\n public static int Run() => MultiTargetMath.Sum(1, 2);\n#endif", true)]
    public async Task ParameterObject_MultiTarget_ApplyWithVerify_Applies(string callerMember, bool explicitItems)
    {
        var (workspaceId, project) = await LoadMultiTargetAsync(callerMember, explicitItems);
        var directory = Path.GetDirectoryName(project)!;
        var mathPath = Path.Combine(directory, "MultiTargetMath.cs");
        var projectBefore = await File.ReadAllBytesAsync(project);
        var mathBefore = await File.ReadAllTextAsync(mathPath);

        var preview = await PreviewMultiTargetAsync(workspaceId);
        Assert.ContainsSingle(preview.Changes.Where(change => change.FilePath.EndsWith("MultiTargetArgs.cs")));
        var outcome = await Services.ApplyUndoWorkflowService.ApplyWithVerifyAsync(
            preview.PreviewToken, rollbackOnError: true, force: false, CancellationToken.None);

        AssertApplied(outcome);
        var dtoPath = Directory.GetFiles(directory, "MultiTargetArgs.cs", SearchOption.AllDirectories).Single();
        if (explicitItems)
        {
            Assert.ContainsSingle(XDocument.Load(project).Descendants("Compile")
                .Where(item => item.Attribute("Include")!.Value.EndsWith("MultiTargetArgs.cs", StringComparison.Ordinal)),
                "One physical project file gets one item for the new file.");
        }
        else
        {
            CollectionAssert.AreEqual(projectBefore, await File.ReadAllBytesAsync(project),
                "The SDK glob includes the new file, so the project file needs no item.");
        }
        Assert.HasCount(2, Services.WorkspaceManager.GetCurrentSolution(workspaceId).GetDocumentIdsWithFilePath(dtoPath));
        var build = await Services.DotnetCommandRunner.RunAsync(
            directory, project, ["build", project, "--nologo"], CancellationToken.None);
        Assert.IsTrue(build.Succeeded, $"StdOut={build.StdOut} StdErr={build.StdErr}");

        Assert.IsTrue(await Services.UndoService.RevertAsync(workspaceId, CancellationToken.None));
        Assert.IsFalse(File.Exists(dtoPath));
        Assert.AreEqual(mathBefore, await File.ReadAllTextAsync(mathPath));
        CollectionAssert.AreEqual(projectBefore, await File.ReadAllBytesAsync(project), "Revert restores the project file.");
    }

    [TestMethod]
    public async Task ParameterObject_MultiTarget_CallCompiledByBothFrameworks_IsRefused()
    {
        var (workspaceId, projectPath) = await LoadMultiTargetAsync("public static int Run() => MultiTargetMath.Sum(1, 2);", explicitItems: false);

        var refusal = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(
            () => PreviewMultiTargetAsync(workspaceId));

        StringAssert.Contains(refusal.Message, "does not resolve to a direct invocation");
        Assert.IsFalse(
            refusal.Message.Contains(Path.GetDirectoryName(projectPath)!, StringComparison.OrdinalIgnoreCase),
            refusal.Message);
    }

    [TestMethod]
    public async Task ParameterObject_MultiTarget_CompilerChosenUseInTheOtherFramework_IsRefused()
    {
        // The declaring head is net10.0; only the net9.0 head compiles the interpolation that binds the method.
        var solutionPath = CreateSampleSolutionCopy();
        var project = AddProject(solutionPath, "MultiTarget",
            "<TargetFramework></TargetFramework><TargetFrameworks>net10.0;net9.0</TargetFrameworks>", "",
            ("MultiTargetHandler.cs",
                """
                namespace MultiTarget;

                [System.Runtime.CompilerServices.InterpolatedStringHandler]
                public ref struct MultiTargetHandler
                {
                    public MultiTargetHandler(int literalLength, int formattedCount) { }
                    public void AppendLiteral(string text) { }
                    public void AppendFormatted(int value, string? format) { }
                    public void AppendFormatted(object value, int alignment = 0, string? format = null) { }
                }
                """),
            ("MultiTargetHandlerUse.cs",
                """
                namespace MultiTarget;

                public static class MultiTargetHandlerUse
                {
                    private static void Log(MultiTargetHandler handler) { }
                #if NET9_0
                    public static void Run(int x) => Log($"{x:N2}");
                #endif
                }
                """));
        await RestoreAsync(project);
        var workspaceId = (await Services.WorkspaceManager.LoadAsync(solutionPath, CancellationToken.None)).WorkspaceId;

        var refusal = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() =>
            Services.ParameterObjectService.PreviewParameterObjectAsync(
                workspaceId,
                SymbolLocator.BySource(Path.Combine(Path.GetDirectoryName(project)!, "MultiTargetHandler.cs"), 8, 17),
                new ParameterObjectPreviewRequest(["value", "format"], "FormattedArgs"),
                CancellationToken.None));

        StringAssert.Contains(refusal.Message, "without an explicit call (MultiTargetHandlerUse.cs:7)");
    }

    private async Task<(string WorkspaceId, string ProjectPath)> LoadMultiTargetAsync(string callerMember, bool explicitItems)
    {
        var solutionPath = CreateSampleSolutionCopy();
        // The copied Directory.Build.props sets TargetFramework, which would suppress TargetFrameworks.
        var project = AddProject(solutionPath, "MultiTarget",
            "<TargetFramework></TargetFramework><TargetFrameworks>net10.0;net9.0</TargetFrameworks>" +
                (explicitItems ? "<EnableDefaultCompileItems>false</EnableDefaultCompileItems>" : ""),
            explicitItems
                ? """<ItemGroup><Compile Include="MultiTargetMath.cs" /><Compile Include="MultiTargetUse.cs" /></ItemGroup>"""
                : "",
            ("MultiTargetMath.cs",
                "namespace MultiTarget; public static class MultiTargetMath { public static int Sum(int left, int right) => left + right; }"),
            ("MultiTargetUse.cs",
                $"namespace MultiTarget; public static class MultiTargetUse {{\n{callerMember}\n}}"));
        await RestoreAsync(project);
        var workspaceId = (await Services.WorkspaceManager.LoadAsync(solutionPath, CancellationToken.None)).WorkspaceId;

        var usePath = Path.Combine(Path.GetDirectoryName(project)!, "MultiTargetUse.cs");
        Assert.HasCount(2, Services.WorkspaceManager.GetCurrentSolution(workspaceId).GetDocumentIdsWithFilePath(usePath),
            "Each target framework owns its own document of the one file.");
        return (workspaceId, project);
    }

    private Task<RefactoringPreviewDto> PreviewMultiTargetAsync(string workspaceId) =>
        Services.ParameterObjectService.PreviewParameterObjectAsync(
            workspaceId,
            SymbolLocator.ByMetadataName("MultiTarget.MultiTargetMath.Sum"),
            new ParameterObjectPreviewRequest(["left", "right"], "MultiTargetArgs"),
            CancellationToken.None);

    [TestMethod]
    public async Task ParameterObject_LinkedDocument_ApplyWithVerify_WritesOneFileForBothOwners()
    {
        var solutionPath = CreateSampleSolutionCopy();
        var libraryDirectory = Path.Combine(Path.GetDirectoryName(solutionPath)!, "SampleLib");
        await File.WriteAllTextAsync(Path.Combine(libraryDirectory, "LinkedMath.cs"),
            "namespace SampleLib; public static class LinkedMath { public static int Sum(int left, int right) => left + right; }");
        var sharedPath = Path.Combine(Path.GetDirectoryName(solutionPath)!, "Shared", "LinkedUse.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(sharedPath)!);
        await File.WriteAllTextAsync(sharedPath,
            "public static class LinkedUse { public static int Run() => SampleLib.LinkedMath.Sum(1, 2); }");
        const string items =
            """<ItemGroup><ProjectReference Include="..\SampleLib\SampleLib.csproj" /><Compile Include="..\Shared\LinkedUse.cs" /></ItemGroup>""";
        const string framework = "<TargetFramework>net10.0</TargetFramework>";
        await RestoreAsync(AddProject(solutionPath, "LinkedFirst", framework, items));
        await RestoreAsync(AddProject(solutionPath, "LinkedSecond", framework, items));
        var workspaceId = (await Services.WorkspaceManager.LoadAsync(solutionPath, CancellationToken.None)).WorkspaceId;

        var preview = await Services.ParameterObjectService.PreviewParameterObjectAsync(
            workspaceId,
            SymbolLocator.ByMetadataName("SampleLib.LinkedMath.Sum"),
            new ParameterObjectPreviewRequest(["left", "right"], "LinkedArgs"),
            CancellationToken.None);
        Assert.ContainsSingle(preview.Changes.Where(change => change.FilePath == sharedPath));
        var outcome = await Services.ApplyUndoWorkflowService.ApplyWithVerifyAsync(
            preview.PreviewToken, rollbackOnError: true, force: false, CancellationToken.None);

        AssertApplied(outcome);
        var solution = Services.WorkspaceManager.GetCurrentSolution(workspaceId);
        var owners = solution.GetDocumentIdsWithFilePath(sharedPath);
        Assert.HasCount(2, owners);
        foreach (var owner in owners)
            StringAssert.Contains((await solution.GetDocument(owner)!.GetTextAsync()).ToString(), "new ");
    }

    private static void AssertApplied(ApplyVerifyOutcome outcome)
    {
        if (outcome is ApplyVerifyOutcome.RolledBack rolledBack)
            Assert.Fail("Rolled back: " + string.Join("; ", rolledBack.IntroducedErrors.Select(error => $"{error.Id} {error.Message}")));
        Assert.IsInstanceOfType<ApplyVerifyOutcome.Applied>(outcome);
    }

    private static string AddProject(
        string solutionPath, string name, string framework, string items, params (string Name, string Source)[] files)
    {
        var directory = Path.Combine(Path.GetDirectoryName(solutionPath)!, name);
        Directory.CreateDirectory(directory);
        var projectPath = Path.Combine(directory, name + ".csproj");
        File.WriteAllText(projectPath, $"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>{framework}</PropertyGroup>{items}</Project>""");
        foreach (var (fileName, source) in files)
            File.WriteAllText(Path.Combine(directory, fileName), source);

        var solution = XDocument.Load(solutionPath);
        solution.Root!.Add(new XElement("Project", new XAttribute("Path", $"{name}/{name}.csproj")));
        solution.Save(solutionPath);
        return projectPath;
    }

    private async Task RestoreAsync(string projectPath)
    {
        var restore = await Services.DotnetCommandRunner.RunAsync(
            Path.GetDirectoryName(projectPath)!, projectPath, ["restore", projectPath, "--nologo"], CancellationToken.None);
        Assert.IsTrue(restore.Succeeded, $"StdOut={restore.StdOut} StdErr={restore.StdErr}");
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
