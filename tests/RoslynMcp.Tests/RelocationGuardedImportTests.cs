using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Services;

namespace RoslynMcp.Tests;

/// <summary>
/// relocation-disabled-using-above-namespace-not-copied: a directive chain around <c>using</c>
/// directives ends on the token AFTER the imports. Every route that writes a new declaration from a
/// file's imports must carry a complete chain and never half of one.
/// </summary>
[TestClass]
public sealed class RelocationGuardedImportTests : IsolatedWorkspaceTestBase
{
    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    private const string AboveNamespace = "using System;\n#if FOO\nusing System.Text;\n#endif\n\n";
    private const string EndIfOnNamespace = "using System.Text;\n#if !FOO\nusing System.IO;\n#endif\n\n";
    private const string ElseOnNamespace = "#if !FOO\nusing System.IO;\n#else\nusing System.Text;\n#endif\n\n";
    private const string Region = "#region Usings\nusing System.Text;\n#endregion\n\n";
    private const string ClosedAfterType = "#if !NEVER\nusing System.Text;\n\n";
    private const string GuardedOuterAlias = "using System.Text;\n#if !NEVER\nusing Chosen = System.Int32;\n#endif\n";

    /// <summary>
    /// The guard is dead only because the file defines FOO. No enabled import follows the definition,
    /// so no copied node carries it.
    /// </summary>
    private const string DefinedGuard = "#define FOO\n#if !FOO\nusing Missing.Ns;\n#endif\n\n";
    private const string ConditionallyDefinedGuard = "#if !NEVER\n#define FOO\n#endif\n" + "#if !FOO\nusing Missing.Ns;\n#endif\n\n";

    /// <summary>A chain that starts on an extern alias the moved type does not need, so it is not emitted.</summary>
    private const string ExternOwnedChain = "#if !NEVER\nextern alias Unused;\nusing System.Text;\n#endif\n\n";
    private const string GuardedExtern = "#if !NEVER\nextern alias Unused;\n#endif\nusing System.Text;\n\n";

    /// <summary>A rejected chain (it disables a declaration) and an open region precede the carried chain.</summary>
    private const string MixedPrefix =
        "#if !NEVER\nusing System;\n#else\npublic class Alternative { }\n#endif\n#region Body\n#if FOO\nusing System.Text;\n#endif\n\n";

    /// <summary>Needs <c>System.Text</c> only under FOO, inside a member every route can move.</summary>
    private const string Member =
        "\n    public object? Value()\n    {\n#if FOO\n        return new StringBuilder();\n#else\n        return null;\n#endif\n    }\n";

    [TestMethod]
    [DataRow("move-to-project", AboveNamespace, "")]
    [DataRow("move-to-project", EndIfOnNamespace, "")]
    [DataRow("move-to-project", ElseOnNamespace, "")]
    [DataRow("move-to-project-global", AboveNamespace, "")]
    [DataRow("move-to-project-shadowed-alias", GuardedOuterAlias, "")]
    [DataRow("change-namespace-new-file", AboveNamespace, "")]
    [DataRow("change-namespace-same-file", AboveNamespace, "")]
    [DataRow("extract-type", AboveNamespace, "")]
    [DataRow("extract-type", ElseOnNamespace, "")]
    [DataRow("split-class", AboveNamespace, "")]
    [DataRow("split-class", Region, "")]
    [DataRow("split-class", ClosedAfterType, "#endif\n")]
    [DataRow("split-class", MixedPrefix, "#endregion\n")]
    [DataRow("split-service", AboveNamespace, "")]
    [DataRow("split-service", Region, "")]
    [DataRow("split-service", ClosedAfterType, "#endif\n")]
    [DataRow("split-class", DefinedGuard, "")]
    [DataRow("split-service", DefinedGuard, "")]
    [DataRow("extract-type", DefinedGuard, "")]
    [DataRow("move-to-project", ConditionallyDefinedGuard, "")]
    [DataRow("change-namespace-scoped", ExternOwnedChain, "")]
    [DataRow("change-namespace-same-file", ExternOwnedChain, "")]
    [DataRow("move-to-project", GuardedExtern, "")]
    public async Task NewDeclaration_KeepsGuardedImports(string route, string header, string footer)
    {
        await using var workspace = CreateIsolatedSampleLibrarySolutionCopy();
        var sourcePath = workspace.GetPath("SampleLib", "Worker.cs");
        // A header without the import leaves the member to name the type in full.
        var member = header.Contains("using System.Text;", StringComparison.Ordinal)
            ? Member
            : Member.Replace("new StringBuilder()", "new System.Text.StringBuilder()");
        var members = "public class Worker\n{" + member + "    public int Stay() => 2;\n}\n";
        var source = route switch
        {
            "move-to-project-global" => header + "public class Stays { }\n" + members,
            // An inner alias replaces a guarded outer one of the same name.
            "move-to-project-shadowed-alias" => "namespace Sample\n{\n" + header
                + "namespace Inner\n{\nusing Chosen = System.String;\n" + members + "}\n}\n",
            // The imports are scoped to the namespace, and a sibling precedes the moved type.
            "change-namespace-same-file" => "namespace Sample\n{\n" + header + "public class Stays { }\n" + members + "}\n",
            "change-namespace-scoped" => "namespace Sample\n{\n" + header + members + "}\n",
            "split-class" or "split-service" or "extract-type" => header + "namespace Sample\n{\n" + members + "}\n" + footer,
            _ => header + "namespace Sample\n{\npublic class Stays { }\n" + members + "}\n" + footer,
        };
        foreach (var symbols in new[] { Array.Empty<string>(), ["FOO"] })
            AssertCompiles(source, route switch
            {
                "move-to-project-global" => "Worker",
                "move-to-project-shadowed-alias" => "Sample.Inner.Worker",
                _ => "Sample.Worker",
            }, symbols);
        await File.WriteAllTextAsync(sourcePath, source);
        if (source.Contains("extern alias Unused;", StringComparison.Ordinal))
            AddUnusedExternReference(workspace);
        if (route.StartsWith("move-to-project", StringComparison.Ordinal))
            AddProjectToCopiedSolution(workspace.RootPath, "Contracts", "net10.0");
        await workspace.LoadAsync();

        var (generated, expectedType) = await PreviewAsync(route, workspace, sourcePath);

        foreach (var symbols in new[] { Array.Empty<string>(), ["FOO"] })
            AssertCompiles(generated, expectedType, symbols);
    }

    private static async Task<(string Text, string TypeName)> PreviewAsync(
        string route, IsolatedWorkspaceScope workspace, string sourcePath)
    {
        var id = workspace.WorkspaceId;
        switch (route)
        {
            case "move-to-project":
            case "move-to-project-global":
            case "move-to-project-shadowed-alias":
                var moved = await CrossProjectRefactoringService.PreviewMoveTypeToProjectAsync(
                    id, sourcePath, "Worker", "Contracts", "Dest", CancellationToken.None);
                return (await DocumentTextAsync(moved, document =>
                    document.Project.Name == "Contracts" && document.Name == "Worker.cs"), "Dest.Worker");

            case "change-namespace-new-file":
            case "change-namespace-same-file":
            case "change-namespace-scoped":
                var newPath = route != "change-namespace-same-file"
                    ? workspace.GetPath("SampleLib", "Moved.cs")
                    : null;
                var relocated = await new NamespaceRelocationService(
                        WorkspaceManager, PreviewStore, NullLogger<NamespaceRelocationService>.Instance)
                    .PreviewChangeTypeNamespaceAsync(id, "Worker", "Sample", "Dest", newPath, CancellationToken.None);
                return (await DocumentTextAsync(relocated, document =>
                    string.Equals(document.FilePath, newPath ?? sourcePath, StringComparison.OrdinalIgnoreCase)), "Dest.Worker");

            case "extract-type":
                var extracted = await TypeExtractionService.PreviewExtractTypeAsync(
                    id, sourcePath, "Worker", ["Value"], "Extracted", null, CancellationToken.None);
                return (await DocumentTextAsync(extracted, document => document.Name == "Extracted.cs"), "Sample.Extracted");

            case "split-class":
                var classStore = new CompositePreviewStore();
                var split = await new ClassSplitOrchestrator(WorkspaceManager, classStore, Helpers.ForkStorageFixtureBoundary.ValidateAsync)
                    .PreviewSplitClassAsync(id, sourcePath, "Worker", ["Value"], "Worker.Part.cs", CancellationToken.None);
                return (CompositeText(classStore, split, "Worker.Part.cs"), "Sample.Worker");

            default:
                var serviceStore = new CompositePreviewStore();
                var service = new SymbolRefactorService(WorkspaceManager, RefactoringService, EditService,
                    new RestructureService(WorkspaceManager, PreviewStore), serviceStore, DiRegistrationService,
                    Helpers.ForkStorageFixtureBoundary.ValidateAsync);
                var partitioned = await service.PreviewSplitServiceWithDiAsync(id, sourcePath, "Worker",
                    [new SplitServicePartition("Part", ["Value"])], null, CancellationToken.None);
                return (CompositeText(serviceStore, partitioned, "Part.cs"), "Sample.Part");
        }
    }

    private static async Task<string> DocumentTextAsync(RefactoringPreviewDto preview, Func<Document, bool> predicate)
    {
        var solution = PreviewStore.Retrieve(preview.PreviewToken)!.Value.ModifiedSolution;
        var document = solution.Projects.SelectMany(project => project.Documents).Single(predicate);
        return (await document.GetTextAsync()).ToString();
    }

    private static string CompositeText(CompositePreviewStore store, RefactoringPreviewDto preview, string fileName) =>
        store.Retrieve(preview.PreviewToken, null)!.Value.Mutations
            .Single(mutation => Path.GetFileName(mutation.FilePath) == fileName).UpdatedContent!;

    private static void AddUnusedExternReference(IsolatedWorkspaceScope workspace)
    {
        var projectPath = workspace.GetPath("SampleLib", "SampleLib.csproj");
        var project = System.Xml.Linq.XDocument.Load(projectPath);
        project.Root!.Add(new System.Xml.Linq.XElement("ItemGroup",
            new System.Xml.Linq.XElement("Reference", new System.Xml.Linq.XAttribute("Include", "Microsoft.CodeAnalysis"),
                new System.Xml.Linq.XElement("HintPath", typeof(SyntaxNode).Assembly.Location),
                new System.Xml.Linq.XElement("Aliases", "Unused"))));
        project.Save(projectPath);
    }

    private static void AssertCompiles(string text, string typeName, string[] symbols)
    {
        var tree = CSharpSyntaxTree.ParseText(text, new CSharpParseOptions(preprocessorSymbols: symbols));
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path))
            .Append(MetadataReference.CreateFromFile(typeof(SyntaxNode).Assembly.Location).WithAliases(["Unused"]));
        var compilation = CSharpCompilation.Create("Generated", [tree], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var label = symbols.Length == 0 ? "FOO undefined" : "FOO defined";
        var errors = compilation.GetDiagnostics().Where(item => item.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.IsEmpty(errors, $"[{label}] {string.Join("\n", errors.Select(item => item.ToString()))}\n{text}");
        Assert.IsNotNull(compilation.GetTypeByMetadataName(typeName), $"[{label}] {typeName} is missing:\n{text}");
    }
}
