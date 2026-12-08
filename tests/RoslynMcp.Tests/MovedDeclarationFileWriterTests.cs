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