using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoslynMcp.Core.Models;

namespace RoslynMcp.Tests;

/// <summary>
/// extract_type_preview keeps the emitted type's namespace, imports and guard in every build configuration
/// of the conditionals around the source type, not only the loaded one.
/// </summary>
[TestClass]
public sealed class ExtractionNamespaceIdentityTests : TypeExtractionTestBase
{
    private const string Symbol = "NEVER_DEFINED_SYMBOL";

    private const string Members =
        "public class Src\n{\n    private object Move() => typeof(Pick);\n    public object Keep() => Move();\n}\n";

    private const string StaticMove = "    private static int Move() => 1;\n";

    private const string FlatLayoutSiblingRefused =
        "#if !" + Symbol + "\nnamespace Lib.Flat;\n#else\nnamespace Lib\n{\n    namespace Nested\n    {\n        public class Extra { }\n#endif\n" +
        "public class Src\n{\n    private static int Move() => 1;\n}\n" +
        "#if " + Symbol + "\n    }\n}\n#endif\n";

    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    /// <summary>
    /// A directive chain switches the namespace layout around a shared type body: the emitted type, its alias
    /// and the retained caller bind as the source did whether or not the symbol is defined.
    /// </summary>
    [TestMethod]
    // Loaded file-scoped, then loaded nested; the alias differs.
    [DataRow("#if !" + Symbol + "\nnamespace Lib.Layout;\nusing Pick = System.Int32;\n#else\nnamespace Lib\n{\n    using Pick = System.String;\n    namespace Layout\n    {\n#endif\n",
        "#if " + Symbol + "\n    }\n}\n#endif\n", "Lib.Layout", "string", "Lib.Layout", "int")]
    [DataRow("#if " + Symbol + "\nnamespace Lib.Layout;\nusing Pick = System.Int32;\n#else\nnamespace Lib\n{\n    using Pick = System.String;\n    namespace Layout\n    {\n#endif\n",
        "#if !" + Symbol + "\n    }\n}\n#endif\n", "Lib.Layout", "int", "Lib.Layout", "string")]
    // Loaded file-scoped, then loaded nested; the names differ.
    [DataRow("#if !" + Symbol + "\nnamespace Lib.Flat;\nusing Pick = System.Int32;\n#else\nnamespace Lib\n{\n    using Pick = System.Int32;\n    namespace Nested\n    {\n#endif\n",
        "#if " + Symbol + "\n    }\n}\n#endif\n", "Lib.Nested", "int", "Lib.Flat", "int")]
    [DataRow("#if " + Symbol + "\nnamespace Lib.Flat;\nusing Pick = System.Int32;\n#else\nnamespace Lib\n{\n    using Pick = System.Int32;\n    namespace Nested\n    {\n#endif\n",
        "#if !" + Symbol + "\n    }\n}\n#endif\n", "Lib.Flat", "int", "Lib.Nested", "int")]
    // Only the inner block namespace name switches.
    [DataRow("namespace SampleLib\n{\n#if " + Symbol + "\n    namespace Wrong\n    {\n        using Pick = System.Int32;\n#else\n    namespace Inner\n    {\n        using Pick = System.String;\n#endif\n",
        "    }\n}\n", "SampleLib.Wrong", "int", "SampleLib.Inner", "string")]
    public async Task ConditionalNamespaceLayout_BindsInEveryConfiguration(
        string opening, string closing, string definedNamespace, string definedPick,
        string undefinedNamespace, string undefinedPick)
    {
        var preview = await PreviewAsync(opening + Members + closing, "Src");

        foreach (var (defined, expectedNamespace, expectedPick) in new[]
        {
            (true, definedNamespace, definedPick),
            (false, undefinedNamespace, undefinedPick),
        })
        {
            var compilation = await CompileAsync(preview, defined);
            var worker = (INamedTypeSymbol)compilation.GetSymbolsWithName("Worker", SymbolFilter.Type).Single();
            Assert.AreEqual(expectedNamespace, worker.ContainingNamespace.ToDisplayString());

            var tree = worker.DeclaringSyntaxReferences.Single().SyntaxTree;
            var typeOf = (await tree.GetRootAsync()).DescendantNodes().OfType<TypeOfExpressionSyntax>().Single();
            Assert.AreEqual(expectedPick,
                compilation.GetSemanticModel(tree).GetTypeInfo(typeOf.Type).Type!.ToDisplayString());

            var source = (INamedTypeSymbol)compilation.GetSymbolsWithName("Src", SymbolFilter.Type).Single();
            var keep = await source.GetMembers("Keep").Single().DeclaringSyntaxReferences.Single().GetSyntaxAsync();
            var call = keep.DescendantNodes().OfType<InvocationExpressionSyntax>().Single();
            var target = compilation.GetSemanticModel(call.SyntaxTree).GetSymbolInfo(call).Symbol!;
            Assert.IsTrue(SymbolEqualityComparer.Default.Equals(worker, target.ContainingType), target.ToDisplayString());
        }
    }

    [TestMethod]
    [DataRow("namespace SampleLib;\n#if !" + Symbol + "\npublic class Src\n{\n" + StaticMove + "}\n#endif\n", "SampleLib")]
    // A same-named type in another namespace is not the guarded type's alternate declaration.
    [DataRow("namespace A\n{\n#if !" + Symbol + "\n    public class Src\n    {\n    " + StaticMove + "    }\n#endif\n}\n" +
        "namespace B\n{\n#if " + Symbol + "\n    public class Src { }\n#endif\n}\n", "A")]
    public async Task GuardedSourceType_NewFileKeepsGuard(string source, string expectedNamespace)
    {
        var preview = await PreviewAsync(source, "Src");

        var loaded = await CompileAsync(preview, defined: false);
        var worker = (INamedTypeSymbol)loaded.GetSymbolsWithName("Worker", SymbolFilter.Type).Single();
        Assert.AreEqual(expectedNamespace, worker.ContainingNamespace.ToDisplayString());
        var excluded = await CompileAsync(preview, defined: true);
        Assert.HasCount(0, excluded.GetSymbolsWithName("Worker", SymbolFilter.Type).ToList());
    }

    /// <summary>
    /// The source declares the type in both configurations, but through a different header or declaration:
    /// the emitted unguarded file already holds, so it is kept.
    /// </summary>
    [TestMethod]
    [DataRow("#if " + Symbol + "\npublic class Src\n#else\ninternal class Src\n#endif\n{\n" + StaticMove + "}\n")]
    [DataRow("#if " + Symbol + "\npublic class Src : System.IDisposable\n{\n    public void Dispose() { }\n#else\npublic class Src\n{\n#endif\n" + StaticMove + "}\n")]
    [DataRow("#if " + Symbol + "\npublic class Src\n{\n" + StaticMove + "}\n#else\npublic class Src\n{\n" + StaticMove + "}\n#endif\n")]
    public async Task SwitchedDeclaration_KeepsTheEmittedFile(string declaration)
    {
        var preview = await PreviewAsync("namespace SampleLib;\n" + declaration, "Src");

        foreach (var defined in new[] { false, true })
        {
            var worker = (INamedTypeSymbol)(await CompileAsync(preview, defined))
                .GetSymbolsWithName("Worker", SymbolFilter.Type).Single();
            Assert.AreEqual("SampleLib", worker.ContainingNamespace.ToDisplayString());
        }

        var text = (await AddedDocument(preview).GetTextAsync()).ToString();
        Assert.IsFalse(text.Contains("#if", StringComparison.Ordinal), text);
    }

    /// <summary>A layout the new file cannot repeat in every configuration yields no token.</summary>
    [TestMethod]
    [DataRow("disabled-sibling")]
    [DataRow("nested-type")]
    [DataRow("symbol-limit")]
    public async Task UnrepeatableLayout_Refuses(string scenario)
    {
        var source = scenario switch
        {
            "disabled-sibling" => FlatLayoutSiblingRefused,
            "nested-type" =>
                "#if !" + Symbol + "\nnamespace Lib.Flat;\n#else\nnamespace Lib.Other;\n#endif\n" +
                "public partial class Outer\n{\n    public class Src\n    {\n        private static int Move() => 1;\n    }\n}\n",
            _ => "namespace SampleLib\n{\n" +
                string.Concat(Enumerable.Range(1, 9).Select(i => $"#if S{i}\n    using System.Text;\n#endif\n")) +
                "    public class Src\n    {\n        private static int Move() => 1;\n    }\n}\n",
        };

        var preview = await PreviewAsync(source, "Src");

        Assert.AreEqual(string.Empty, preview.PreviewToken);
        Assert.HasCount(0, preview.Changes);
        StringAssert.StartsWith(preview.GuidanceMessage!,
            scenario == "symbol-limit" ? "Cannot extract: more than 8" : "Cannot extract: the new file cannot repeat");
    }

    /// <summary>
    /// A replaced file keeps nothing of what left it: no sibling or source comment, and no conditional that
    /// sat wholly inside a sibling, whose symbols also do not count toward the limit.
    /// </summary>
    [TestMethod]
    public async Task ProjectedFile_DropsDepartedCommentsAndSiblingConditionals()
    {
        var guarded = string.Concat(Enumerable.Range(1, 9).Select(i => $"#if S{i}\n    public int M{i};\n#endif\n"));
        var preview = await PreviewAsync(
            "#if !" + Symbol + "\nnamespace Lib.Flat;\nusing Pick = System.Int32;\n#else\nnamespace Lib.Other;\nusing Pick = System.String;\n#endif\n" +
            "/// <summary>Sibling doc.</summary>\npublic class Sibling\n{\n" + guarded + "}\n" +
            "/* Source one */ /* Source two */\n///<summary>Source doc.</summary>\n" + Members,
            "Src");

        Assert.IsFalse(string.IsNullOrEmpty(preview.PreviewToken), preview.GuidanceMessage);
        var text = (await AddedDocument(preview).GetTextAsync()).ToString();
        foreach (var departed in new[] { "Sibling", "Source", "#if S" })
            Assert.IsFalse(text.Contains(departed, StringComparison.Ordinal), text);
        await CompileAsync(preview, defined: false);
        await CompileAsync(preview, defined: true);
    }

    [TestMethod]
    [DataRow("2025-11-25")]
    [DataRow("2026-07-28")]
    public async Task LayoutRefusal_RawWireContract(string version)
    {
        var (raw, result) = await CallExtractTypePreviewOnWireAsync(version, FlatLayoutSiblingRefused, "Move");
        Console.WriteLine("OBSERVED-WIRE:" + version + ":" + raw);

        Assert.IsFalse(result["isError"]?.GetValue<bool>() == true, raw);
        var payload = JsonNode.Parse(result["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
        Assert.AreEqual(string.Empty, payload["previewToken"]!.GetValue<string>(), raw);
        StringAssert.StartsWith(payload["guidanceMessage"]!.GetValue<string>(), "Cannot extract: the new file cannot repeat", raw);
    }

    private async Task<RefactoringPreviewDto> PreviewAsync(string source, string typeName)
    {
        var fixture = await CreateExtractionFixtureAsync("LayoutSrc.cs", source);
        return await TypeExtractionService.PreviewExtractTypeAsync(
            fixture.WorkspaceId, fixture.FilePath, typeName, ["Move"], "Worker", null, CancellationToken.None);
    }

    private static Project ModifiedSampleLib(RefactoringPreviewDto preview)
    {
        Assert.IsFalse(string.IsNullOrEmpty(preview.PreviewToken), preview.GuidanceMessage);
        return PreviewStore.Retrieve(preview.PreviewToken)!.Value.ModifiedSolution.Projects.Single(p => p.Name == "SampleLib");
    }

    private static Document AddedDocument(RefactoringPreviewDto preview) =>
        ModifiedSampleLib(preview).Documents.Single(document => document.Name == "Worker.cs");

    /// <summary>Reparses the previewed project with the symbol on or off and requires a clean compile.</summary>
    private static async Task<Compilation> CompileAsync(RefactoringPreviewDto preview, bool defined)
    {
        var project = ModifiedSampleLib(preview);
        var options = (CSharpParseOptions)project.ParseOptions!;
        var symbols = options.PreprocessorSymbolNames.Where(name => name != Symbol)
            .Concat(defined ? [Symbol] : Array.Empty<string>());
        var compilation = (await project.Solution
            .WithProjectParseOptions(project.Id, options.WithPreprocessorSymbols(symbols))
            .GetProject(project.Id)!.GetCompilationAsync())!;
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.AreEqual(0, errors.Length, string.Join("\n", errors.Select(d => d.ToString())) + "\n" +
            string.Join("\n----\n", compilation.SyntaxTrees.Where(t => t.FilePath.EndsWith("Worker.cs", StringComparison.Ordinal))));
        return compilation;
    }
}
