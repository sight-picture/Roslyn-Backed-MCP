using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Tests;

[TestClass]
public sealed class MovedDeclarationFileWriterTests
{
    [TestMethod]
    public void RemoveDeclaration_StripsEmptyConditionalPairAroundMovedType()
    {
        const string source = """
            #if true
            public class MovedOnly { }
            #endif
            public class Stays { }
            """;

        var tree = CSharpSyntaxTree.ParseText(source);
        var root = tree.GetCompilationUnitRoot();
        var moved = root.Members.OfType<ClassDeclarationSyntax>().First(member => member.Identifier.ValueText == "MovedOnly");
        var remaining = MovedDeclarationFileWriter.RemoveDeclaration(root, moved);
        var text = remaining.ToFullString();

        Assert.IsFalse(text.Contains("#if", StringComparison.Ordinal));
        Assert.IsFalse(text.Contains("#endif", StringComparison.Ordinal));
        StringAssert.Contains(text, "class Stays");
    }

    [TestMethod]
    [DataRow("#if true\nusing System.Diagnostics;\n#endif\npublic class Moved { }\npublic class Stays { }\n")]
    [DataRow("public class Moved { }\npublic class Stays\n{\n    void M()\n    {\n#if DEBUG\n        System.Console.WriteLine();\n#endif\n    }\n}\n")]
    [DataRow("public class Moved { }\n#if NEVER_DEFINED\npublic class Disabled { }\n#endif\npublic class Stays { }\n")]
    public void RemoveDeclaration_KeepsConditionalsThatStillGuardText(string source)
    {
        var root = CSharpSyntaxTree.ParseText(source).GetCompilationUnitRoot();
        var moved = root.Members.OfType<ClassDeclarationSyntax>().First(member => member.Identifier.ValueText == "Moved");
        var text = MovedDeclarationFileWriter.RemoveDeclaration(root, moved).ToFullString();

        StringAssert.Contains(text, "#if ");
        StringAssert.Contains(text, "#endif");
        Assert.IsFalse(text.Contains("class Moved", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow("#if GUARD\nusing System.Diagnostics;\n#endif\npublic class Moved { }\npublic class Stays { }\n", DisplayName = "file start")]
    [DataRow("namespace N\n{\n#if GUARD\n    using System.Diagnostics;\n#endif\n    /// <summary>Moved doc.</summary>\n    public class Moved { }\n    public class Stays { }\n}\n", DisplayName = "block namespace, before doc comment")]
    [DataRow("namespace N;\n\n#if GUARD\nusing System.Diagnostics;\n#else\n// no imports\n#endif\npublic class Moved { }\npublic class Stays { }\n", DisplayName = "file-scoped namespace with else")]
    public void RemoveDeclaration_KeepsDisabledImportsAboveTheMovedType(string source)
    {
        var root = CSharpSyntaxTree.ParseText(source).GetCompilationUnitRoot();
        var moved = root.DescendantNodes().OfType<ClassDeclarationSyntax>().First(member => member.Identifier.ValueText == "Moved");
        var text = MovedDeclarationFileWriter.RemoveDeclaration(root, moved).ToFullString();

        var retained = CSharpSyntaxTree.ParseText(text, CSharpParseOptions.Default.WithPreprocessorSymbols("GUARD"))
            .GetCompilationUnitRoot();
        Assert.IsEmpty(retained.GetDiagnostics().ToArray(), text);
        Assert.AreEqual("System.Diagnostics",
            retained.DescendantNodes().OfType<UsingDirectiveSyntax>().Single().Name!.ToString(), text);
        Assert.IsFalse(text.Contains("Moved", StringComparison.Ordinal), text);
    }

    private const string IfElseImports = "#if GUARD\nusing A;\n#else\nusing B;\n#endif\n";
    private const string ElifImports = "#if GUARD\nusing A;\n#elif OTHER\nusing B;\n#else\nusing C;\n#endif\n";
    private const string Types = "public class Moved { }\npublic class Stays { }\n";

    [TestMethod]
    [DataRow(IfElseImports + Types, "GUARD", "A", DisplayName = "#if on an earlier token, first branch active")]
    [DataRow("namespace N\n{\n" + IfElseImports + Types + "}\n", "GUARD", "A", DisplayName = "inside a block namespace")]
    [DataRow(ElifImports + Types, "GUARD", "A", DisplayName = "#elif chain, first branch active")]
    [DataRow(ElifImports + Types, "OTHER", "B", DisplayName = "#elif chain, middle branch active")]
    [DataRow("#if GUARD\nusing A;\n#else\npublic class Moved { }\n#endif\npublic class Stays { }\n", "", "", DisplayName = "#endif on a later token")]
    public void RemoveDeclaration_KeepsImportBranchesWhoseBoundariesSitOnOtherTokens(string source, string defined, string active)
    {
        var root = CSharpSyntaxTree.ParseText(source, CSharpParseOptions.Default.WithPreprocessorSymbols(
            defined.Length == 0 ? Array.Empty<string>() : new[] { defined })).GetCompilationUnitRoot();
        var moved = root.DescendantNodes().OfType<ClassDeclarationSyntax>().FirstOrDefault(member => member.Identifier.ValueText == "Moved");
        var text = MovedDeclarationFileWriter.RemoveDeclaration(root, moved!).ToFullString();

        // Every configuration of the retained file imports what the source file imported there.
        foreach (var symbol in new[] { "", "GUARD", "OTHER" })
        {
            var options = CSharpParseOptions.Default.WithPreprocessorSymbols(symbol.Length == 0 ? Array.Empty<string>() : new[] { symbol });
            Assert.AreEqual(Imports(source, options), Imports(text, options), "[" + symbol + "]\n" + text);
        }

        static string Imports(string code, CSharpParseOptions options) => string.Join(",",
            CSharpSyntaxTree.ParseText(code, options).GetCompilationUnitRoot().DescendantNodes()
                .OfType<UsingDirectiveSyntax>().Select(import => import.Name!.ToString()));
    }

    [TestMethod]
    public void RemoveDeclaration_DisabledAttributeAboveTheMovedTypeLeavesWithIt()
    {
        const string source = "#if GUARD\n[System.Obsolete]\n#endif\npublic class Moved { }\npublic class Stays { }\n";
        var root = CSharpSyntaxTree.ParseText(source).GetCompilationUnitRoot();
        var moved = root.Members.OfType<ClassDeclarationSyntax>().First(member => member.Identifier.ValueText == "Moved");
        var text = MovedDeclarationFileWriter.RemoveDeclaration(root, moved).ToFullString();

        Assert.IsFalse(text.Contains("Obsolete", StringComparison.Ordinal), text);
        Assert.IsFalse(text.Contains("#if", StringComparison.Ordinal), text);
    }

    [TestMethod]
    public void RemoveDeclaration_PreservesNonemptyConditionalWrappingRemainingTypes()
    {
        const string source = """
            #if true
            public class Moved { }
            public class Stays { }
            #endif
            """;

        var tree = CSharpSyntaxTree.ParseText(source);
        var root = tree.GetCompilationUnitRoot();
        var moved = root.Members.OfType<ClassDeclarationSyntax>().First(member => member.Identifier.ValueText == "Moved");
        var remaining = MovedDeclarationFileWriter.RemoveDeclaration(root, moved);
        var text = remaining.ToFullString();

        StringAssert.Contains(text, "#if true");
        StringAssert.Contains(text, "#endif");
        StringAssert.Contains(text, "class Stays");
        Assert.IsFalse(text.Contains("class Moved", StringComparison.Ordinal));
    }
}