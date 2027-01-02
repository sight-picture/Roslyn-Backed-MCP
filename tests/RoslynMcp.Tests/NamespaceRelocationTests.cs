using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Services;

namespace RoslynMcp.Tests;

[TestClass]
public sealed class NamespaceRelocationTests : IsolatedWorkspaceTestBase
{
    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    private static NamespaceRelocationService CreateService()
    {
        return new NamespaceRelocationService(
            WorkspaceManager,
            PreviewStore,
            NullLogger<NamespaceRelocationService>.Instance);
    }

    /// <summary>
    /// Validation case from the plan: break a deliberate namespace cycle by moving
    /// <c>DevicePlatform</c> from <c>Child.Sub</c> to <c>Child</c>. Expectations:
    /// <list type="bullet">
    ///   <item><description>Consumers outside the parent namespace (namespace <c>Other</c>) get a new <c>using Child;</c>.</description></item>
    ///   <item><description>Consumers in <c>Child</c> need no change (ambient resolution covers the new location).</description></item>
    ///   <item><description>Consumers in <c>Child.Sub</c> drop <c>using Child.Sub;</c> only when no sibling types remain and ambient resolution covers the new location.</description></item>
    /// </list>
    /// </summary>
    [TestMethod]
    public async Task Preview_Moves_Type_Up_Namespace_Chain_And_Adjusts_Consumers()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        // Synthesize a small fixture on top of the Sample solution so we exercise the
        // ambient-resolution rules exactly as the plan describes, without depending on the
        // shape of the production SampleLib types.
        var libDir = workspace.GetPath("SampleLib");
        var deviceDir = Path.Combine(libDir, "NsFixture");
        Directory.CreateDirectory(deviceDir);
        var devicePath = Path.Combine(deviceDir, "DevicePlatform.cs");
        await File.WriteAllTextAsync(devicePath,
            "namespace Child.Sub;\n\n" +
            "public sealed class DevicePlatform\n" +
            "{\n" +
            "    public string Name { get; set; } = \"\";\n" +
            "}\n",
            CancellationToken.None);

        // Consumer in Other — outside the Child ancestor chain. Must gain `using Child;`.
        var otherPath = Path.Combine(deviceDir, "OtherConsumer.cs");
        await File.WriteAllTextAsync(otherPath,
            "using Child.Sub;\n\n" +
            "namespace Other;\n\n" +
            "public sealed class OtherConsumer\n" +
            "{\n" +
            "    public DevicePlatform? Value { get; set; }\n" +
            "}\n",
            CancellationToken.None);

        // Consumer in Child — ancestor of old namespace, ancestor-equal to new namespace.
        // Needs no change (DevicePlatform resolves ambiently after the move).
        var childPath = Path.Combine(deviceDir, "ChildConsumer.cs");
        await File.WriteAllTextAsync(childPath,
            "namespace Child;\n\n" +
            "public sealed class ChildConsumer\n" +
            "{\n" +
            "    public DevicePlatform? Value { get; set; }\n" +
            "}\n",
            CancellationToken.None);

        // Consumer in Child.Sub — descendant of new namespace. After the move, DevicePlatform is
        // in Child which is an ancestor of Child.Sub — ambient resolution applies so no `using
        // Child.Sub;` is needed. Since DevicePlatform was the only member of Child.Sub, the
        // relocated sibling namespace has no types left and the using can be dropped.
        var subPath = Path.Combine(deviceDir, "SubConsumer.cs");
        await File.WriteAllTextAsync(subPath,
            "namespace Child.Sub;\n\n" +
            "public sealed class SubConsumer\n" +
            "{\n" +
            "    public DevicePlatform? Value { get; set; }\n" +
            "}\n",
            CancellationToken.None);

        var wsId = await workspace.LoadAsync(CancellationToken.None);

        var service = CreateService();
        var preview = await service.PreviewChangeTypeNamespaceAsync(
            wsId,
            typeName: "DevicePlatform",
            fromNamespace: "Child.Sub",
            toNamespace: "Child",
            newFilePath: null,
            CancellationToken.None);

        Assert.IsNotNull(preview);
        Assert.IsFalse(string.IsNullOrWhiteSpace(preview.PreviewToken));

        // The preview must contain the namespace rewrite on DevicePlatform.cs.
        var deviceChange = preview.Changes.FirstOrDefault(c =>
            c.FilePath.EndsWith("DevicePlatform.cs", StringComparison.OrdinalIgnoreCase));
        Assert.IsNotNull(deviceChange, "DevicePlatform.cs should be part of the preview.");
        StringAssert.Contains(deviceChange!.UnifiedDiff, "namespace Child");
        Assert.IsTrue(
            deviceChange.UnifiedDiff.Contains("-namespace Child.Sub", StringComparison.Ordinal) ||
            deviceChange.UnifiedDiff.Contains("-namespace Child.Sub;", StringComparison.Ordinal),
            $"Expected removal of old namespace in diff. Diff:\n{deviceChange.UnifiedDiff}");

        // Consumer in `Other` must gain `using Child;`.
        var otherChange = preview.Changes.FirstOrDefault(c =>
            c.FilePath.EndsWith("OtherConsumer.cs", StringComparison.OrdinalIgnoreCase));
        Assert.IsNotNull(otherChange, "OtherConsumer.cs should appear in the preview.");
        StringAssert.Contains(otherChange!.UnifiedDiff, "+using Child;");

        // Consumer in `Child` must NOT appear in the preview (ambient resolution already covers
        // the new location, and the file had no `using Child.Sub;` to remove).
        var childChange = preview.Changes.FirstOrDefault(c =>
            c.FilePath.EndsWith("ChildConsumer.cs", StringComparison.OrdinalIgnoreCase));
        Assert.IsNull(
            childChange,
            "ChildConsumer.cs should need no changes — ambient-namespace resolution covers the new location.");
    }

    /// <summary>
    /// Regression: a consumer file whose namespace is an <em>ancestor</em> of the destination
    /// namespace (e.g. consumer in <c>A.B</c>, type moved into <c>A.B.Child</c>) is NOT covered
    /// by ambient resolution — C# lookup climbs ancestors, it does not descend. The preview must
    /// add <c>using A.B.Child;</c> on that consumer file. Closes gh #749.
    /// </summary>
    [TestMethod]
    public async Task Preview_Adds_Using_On_Ancestor_Consumer_When_Type_Moves_Into_Descendant_Namespace()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var libDir = workspace.GetPath("SampleLib");
        var fixtureDir = Path.Combine(libDir, "AncestorAmbientFixture");
        Directory.CreateDirectory(fixtureDir);

        // Type lives in A.B.Sub initially and will move to A.B.Child.
        var typePath = Path.Combine(fixtureDir, "TypeX.cs");
        await File.WriteAllTextAsync(typePath,
            "namespace A.B.Sub;\n\n" +
            "public sealed class TypeX\n" +
            "{\n" +
            "    public string Name { get; set; } = \"\";\n" +
            "}\n",
            CancellationToken.None);

        // Consumer file is in A.B — an ANCESTOR of the destination A.B.Child. C# ambient lookup
        // only climbs ancestors, so A.B cannot resolve A.B.Child symbols without a using. The
        // preview must add `using A.B.Child;` here.
        var consumerPath = Path.Combine(fixtureDir, "AncestorConsumer.cs");
        await File.WriteAllTextAsync(consumerPath,
            "using A.B.Sub;\n\n" +
            "namespace A.B;\n\n" +
            "public sealed class AncestorConsumer\n" +
            "{\n" +
            "    public TypeX? Value { get; set; }\n" +
            "}\n",
            CancellationToken.None);

        var wsId = await workspace.LoadAsync(CancellationToken.None);

        var service = CreateService();
        var preview = await service.PreviewChangeTypeNamespaceAsync(
            wsId,
            typeName: "TypeX",
            fromNamespace: "A.B.Sub",
            toNamespace: "A.B.Child",
            newFilePath: null,
            CancellationToken.None);

        Assert.IsNotNull(preview);
        Assert.IsFalse(string.IsNullOrWhiteSpace(preview.PreviewToken));

        var consumerChange = preview.Changes.FirstOrDefault(c =>
            c.FilePath.EndsWith("AncestorConsumer.cs", StringComparison.OrdinalIgnoreCase));
        Assert.IsNotNull(
            consumerChange,
            "AncestorConsumer.cs MUST appear in the preview — the ancestor consumer needs `using A.B.Child;`.");
        StringAssert.Contains(
            consumerChange!.UnifiedDiff,
            "+using A.B.Child;",
            $"Expected `+using A.B.Child;` in consumer diff (regression: ancestor-consumer ambient mis-classification). Diff:\n{consumerChange.UnifiedDiff}");
    }

    /// <summary>
    /// Regression (change-type-namespace-emits-invalid-syntax): when the relocated type stays in a
    /// file that keeps sibling types, the appended namespace declaration was emitted trivia-free
    /// (<c>namespaceShapes.Moved{</c>) and, for a file-scoped source, mixed a block namespace with
    /// the file-scoped one (CS8955). Both source styles must now produce a file that compiles
    /// with the relocated type in the destination namespace.
    /// </summary>
    [TestMethod]
    [DataRow(true, DisplayName = "file-scoped source namespace")]
    [DataRow(false, DisplayName = "block-scoped source namespace")]
    public async Task Preview_Keeps_Siblings_In_Same_File_And_Emits_Compilable_Namespace_Syntax(bool fileScoped)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var fixtureDir = Path.Combine(workspace.GetPath("SampleLib"), "SameFileSiblingFixture");
        Directory.CreateDirectory(fixtureDir);
        var shapesPath = Path.Combine(fixtureDir, "Shapes.cs");
        var source = fileScoped
            ? "namespace Shapes.Source;\n\n" +
              "public sealed class Circle\n" +
              "{\n" +
              "    public double Radius { get; set; }\n" +
              "}\n\n" +
              "/// <summary>Square shape.</summary>\n" +
              "public sealed class Square\n" +
              "{\n" +
              "    public double Side { get; set; }\n" +
              "}\n"
            : "namespace Shapes.Source\n" +
              "{\n" +
              "    public sealed class Circle\n" +
              "    {\n" +
              "        public double Radius { get; set; }\n" +
              "    }\n\n" +
              "    /// <summary>Square shape.</summary>\n" +
              "    public sealed class Square\n" +
              "    {\n" +
              "        public double Side { get; set; }\n" +
              "    }\n" +
              "}\n";
        await File.WriteAllTextAsync(shapesPath, source, CancellationToken.None);

        var wsId = await workspace.LoadAsync(CancellationToken.None);

        var service = CreateService();
        var preview = await service.PreviewChangeTypeNamespaceAsync(
            wsId,
            typeName: "Square",
            fromNamespace: "Shapes.Source",
            toNamespace: "Shapes.Moved",
            newFilePath: null,
            CancellationToken.None);

        var retrieved = PreviewStore.Retrieve(preview.PreviewToken);
        Assert.IsNotNull(retrieved, "the preview token must be redeemable immediately after the preview");
        var document = retrieved.Value.ModifiedSolution.Projects
            .SelectMany(p => p.Documents)
            .Single(d => d.FilePath is not null && d.FilePath.EndsWith(
                Path.Combine("SameFileSiblingFixture", "Shapes.cs"), StringComparison.OrdinalIgnoreCase));
        var text = (await document.GetTextAsync(CancellationToken.None)).ToString();

        Assert.IsFalse(text.Contains("namespaceShapes", StringComparison.Ordinal), $"Keyword glued to name:\n{text}");
        Assert.IsFalse(text.Contains("Moved{", StringComparison.Ordinal), $"Name glued to brace:\n{text}");

        var compilation = await document.Project.GetCompilationAsync(CancellationToken.None);
        Assert.IsNotNull(compilation);
        var tree = await document.GetSyntaxTreeAsync(CancellationToken.None);
        var errors = compilation.GetDiagnostics(CancellationToken.None)
            .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error && d.Location.SourceTree == tree)
            .ToList();
        Assert.AreEqual(0, errors.Count, $"Rewritten file must compile. Errors:\n{string.Join("\n", errors)}\n{text}");

        Assert.IsNotNull(compilation.GetTypeByMetadataName("Shapes.Moved.Square"), $"Square must move to Shapes.Moved:\n{text}");
        Assert.IsNotNull(compilation.GetTypeByMetadataName("Shapes.Source.Circle"), $"Circle must stay in Shapes.Source:\n{text}");
        Assert.IsNull(compilation.GetTypeByMetadataName("Shapes.Source.Square"), $"Square must leave Shapes.Source:\n{text}");
        StringAssert.Contains(text, "        public double Side { get; set; }", $"Relocated member must be indented inside the block namespace:\n{text}");
        StringAssert.Contains(text, "    /// <summary>Square shape.</summary>", $"Relocated type must keep its doc comment:\n{text}");
        Assert.AreEqual(
            text.IndexOf("Square shape.", StringComparison.Ordinal),
            text.LastIndexOf("Square shape.", StringComparison.Ordinal),
            $"The doc comment must move with the type, not be duplicated:\n{text}");
        Assert.IsTrue(text.EndsWith('\n'), $"Rewritten file must end with a newline:\n{text}");
    }

    [TestMethod]
    public async Task Preview_Rejects_Mismatched_Namespaces()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var wsId = await workspace.LoadAsync(CancellationToken.None);

        var service = CreateService();
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            service.PreviewChangeTypeNamespaceAsync(
                wsId,
                typeName: "Dog",
                fromNamespace: "Wrong.Namespace",
                toNamespace: "Some.Other",
                newFilePath: null,
                CancellationToken.None));
    }

    [TestMethod]
    [DataRow("Taken.txt", DisplayName = "file on disk only")]
    [DataRow("Taken.cs", DisplayName = "workspace document")]
    public async Task Preview_Refuses_Occupied_Destination_With_Public_Message(string occupiedName)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var sourcePath = workspace.GetPath("SampleLib", "Selected.cs");
        var occupiedPath = workspace.GetPath("SampleLib", occupiedName);
        const string occupant = "// occupied destination\n";
        await File.WriteAllTextAsync(sourcePath, "namespace Old;\n\npublic class Selected { }\n", CancellationToken.None);
        await File.WriteAllTextAsync(occupiedPath, occupant, CancellationToken.None);
        var wsId = await workspace.LoadAsync(CancellationToken.None);

        var ex = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() =>
            CreateService().PreviewChangeTypeNamespaceAsync(
                wsId, "Selected", "Old", "New", occupiedPath, CancellationToken.None));

        StringAssert.Contains(ex.Message, "Target file already exists");
        Assert.IsFalse(ex.Message.Contains(workspace.RootPath, StringComparison.OrdinalIgnoreCase), ex.Message);
        Assert.AreEqual(occupant, await File.ReadAllTextAsync(occupiedPath, CancellationToken.None));
    }

    private const string EnumDeclaration = "public enum Selected { A, B }";
    private const string DelegateDeclaration = "public delegate int Selected(int x);";

    private const string EnumConsumerBody =
        "public sealed class Consumer\n{\n    public Selected Value = Selected.A;\n\n    public bool IsB() => Value == Selected.B;\n}\n";

    private const string DelegateConsumerBody =
        "public sealed class Consumer\n{\n    public int Run()\n    {\n        Selected h = Twice;\n        return h(2) + new Selected(Twice)(1);\n    }\n\n    private static int Twice(int x) => x * 2;\n}\n";

    private static readonly string[] EnumDelegateShapes =
    [
        "namespace Old\n{\n    @@DECL@@\n}\n",
        "namespace Old;\n\n@@DECL@@\n",
        "namespace Old\n{\n    @@DECL@@\n\n    public class Keep { }\n}\n",
        "namespace Old;\n\n@@DECL@@\n\npublic class Keep { }\n",
    ];

    public static IEnumerable<object[]> EnumDelegateCases()
    {
        foreach (var relocate in new[] { false, true })
        {
            foreach (var shape in EnumDelegateShapes)
            {
                yield return [shape, EnumDeclaration, EnumConsumerBody, "Enum", relocate];
                yield return [shape, DelegateDeclaration, DelegateConsumerBody, "Delegate", relocate];
            }
        }
    }

    /// <summary>
    /// Regression (relocation-support-enum-delegate-types): an enum or delegate selection was refused
    /// with the #2180 kind refusal. It now relocates like any other type (in place, extracted into
    /// a new block in the same file, or written to a new file), its consumers are rewritten, and the
    /// previewed solution compiles.
    /// </summary>
    [TestMethod]
    [DynamicData(nameof(EnumDelegateCases))]
    public async Task Preview_Relocates_An_Enum_Or_Delegate_And_Its_Consumers_Compile(
        string shape, string declaration, string consumerBody, string kind, bool relocate)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var consumer = "using Old;\n\nnamespace Consumers;\n\n" + consumerBody;

        var (modified, _, sourcePath, destinationPath, _) = await PreviewRelocationAsync(
            workspace, shape.Replace("@@DECL@@", declaration, StringComparison.Ordinal), consumer, relocate: relocate);

        var consumerPath = Path.Combine(workspace.GetPath("SampleLib"), RelocationFixtureDirectory, "Consumer.cs");
        var consumerText = (await modified.Projects.SelectMany(p => p.Documents)
            .Single(d => string.Equals(d.FilePath, consumerPath, StringComparison.OrdinalIgnoreCase))
            .GetTextAsync(CancellationToken.None)).ToString();
        StringAssert.Contains(consumerText, "using New;", $"The consumer needs `using New;`:\n{consumerText}");
        var errors = await CompileErrorsInAsync(modified, sourcePath, destinationPath, consumerPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{consumerText}");

        var compilation = await modified.Projects.Single(p => p.Name == "SampleLib").GetCompilationAsync(CancellationToken.None);
        Assert.IsNotNull(compilation);
        Assert.IsNull(compilation.GetTypeByMetadataName("Old.Selected"), "Selected must leave Old.");
        var moved = compilation.GetTypeByMetadataName("New.Selected");
        Assert.IsNotNull(moved, "Selected must arrive in New.");
        Assert.AreEqual(kind == "Enum" ? Microsoft.CodeAnalysis.TypeKind.Enum : Microsoft.CodeAnalysis.TypeKind.Delegate, moved.TypeKind);
    }

    /// <summary>
    /// A moved enum or delegate that is the sole member keeps the old namespace out of its consumers:
    /// nothing remains in <c>Old</c>, so the consumer's <c>using Old;</c> is replaced, not kept.
    /// </summary>
    [TestMethod]
    [DataRow(EnumDeclaration, EnumConsumerBody, DisplayName = "enum")]
    [DataRow(DelegateDeclaration, DelegateConsumerBody, DisplayName = "delegate")]
    public async Task Preview_Replaces_The_Old_Import_When_A_Sole_Enum_Or_Delegate_Moves(string declaration, string consumerBody)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var (modified, _, sourcePath, destinationPath, _) = await PreviewRelocationAsync(
            workspace, "namespace Old\n{\n    " + declaration + "\n}\n", "using Old;\n\nnamespace Consumers;\n\n" + consumerBody);

        var (text, consumerPath) = await ReadConsumerAsync(workspace, modified);
        Assert.AreEqual(0, CountImportLines(text, "Old"), text);
        Assert.AreEqual(1, CountImportLines(text, "New"), text);
        var errors = await CompileErrorsInAsync(modified, sourcePath, destinationPath, consumerPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{text}");
    }

    /// <summary>
    /// A nested enum or delegate is a member of its type: moving it would change the containing
    /// type, so it keeps the nested-type refusal (not the removed kind refusal, not "not found").
    /// </summary>
    [TestMethod]
    [DataRow("public enum Selected { A }", DisplayName = "enum")]
    [DataRow("public delegate void Selected();", DisplayName = "delegate")]
    public async Task Preview_Refuses_A_Nested_Enum_Or_Delegate_As_A_Nested_Type(string declaration)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var fixtureDir = Path.Combine(workspace.GetPath("SampleLib"), RelocationFixtureDirectory);
        Directory.CreateDirectory(fixtureDir);
        await File.WriteAllTextAsync(Path.Combine(fixtureDir, "Source.cs"),
            "namespace Old\n{\n    public class Outer\n    {\n        " + declaration + "\n    }\n}\n", CancellationToken.None);
        var wsId = await workspace.LoadAsync(CancellationToken.None);

        var ex = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() =>
            CreateService().PreviewChangeTypeNamespaceAsync(
                wsId, "Selected", "Old", "New", newFilePath: null, CancellationToken.None));

        Assert.AreEqual("Moving a nested type would change its containing type. Select a top-level type.", ex.Message);
    }

    /// <summary>
    /// A same-name type already in the destination refuses the move for an enum or delegate too: the
    /// collision guard must see the moved declaration, whatever its kind.
    /// </summary>
    [TestMethod]
    [DataRow(EnumDeclaration, "public class Selected { }", DisplayName = "enum onto a class")]
    [DataRow(EnumDeclaration, "public enum Selected { Z }", DisplayName = "enum onto an enum")]
    [DataRow(DelegateDeclaration, "public delegate int Selected(int x);", DisplayName = "delegate onto a delegate")]
    [DataRow(DelegateDeclaration, "public enum Selected { Z }", DisplayName = "delegate onto an enum")]
    public async Task Preview_Refuses_An_Enum_Or_Delegate_Whose_Destination_Already_Declares_The_Name(
        string declaration, string existing)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var ex = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() =>
            PreviewRelocationAsync(workspace, "namespace Old\n{\n    " + declaration + "\n}\n",
                otherFile: ("SampleLib", "namespace New\n{\n    " + existing + "\n}\n")));

        StringAssert.Contains(ex.Message, "The destination already contains a type with the same namespace, name, and arity.");
    }

    /// <summary>
    /// The lookup matches by name and namespace only (the tool takes no arity), so a generic delegate
    /// and a class of the same name in one namespace are ambiguous: refused, never a silent pick of
    /// one of them. The same holds for a class and a generic class (control row).
    /// </summary>
    [TestMethod]
    [DataRow("public delegate T Selected<T>(T x);", DisplayName = "generic delegate + class")]
    [DataRow("public class Selected<T> { }", DisplayName = "generic class + class (control)")]
    public async Task Preview_Reports_A_Same_Named_Generic_Type_As_Ambiguous(string generic)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            PreviewRelocationAsync(workspace, "namespace Old\n{\n    " + generic + "\n\n    public class Selected { }\n}\n"));

        StringAssert.Contains(ex.Message, "matched multiple files");
    }

    private const string SiblingClassDeclaration = "public class Selected { public Keep Field; }";
    private const string SiblingDelegateDeclaration = "public delegate Keep Selected();";
    private const string SiblingEnumDeclaration = "[Keep] public enum Selected { A }";
    private const string SiblingClass = "public class Keep { }";
    private const string SiblingAttribute = "public sealed class KeepAttribute : System.Attribute { }";

    /// <summary>
    /// Regression (relocation-moved-declaration-sibling-import): a moved declaration that uses a type
    /// left in the old namespace lost its implicit scope. The new file (or the same-file block) had no
    /// <c>using Old;</c>, so the previewed solution did not compile (CS0246). Every row must end with the
    /// sibling bound to <c>Old</c> and zero compile errors. Rename in place needs the sibling in another file.
    /// </summary>
    [TestMethod]
    [DataRow(SiblingClassDeclaration, SiblingClass, "Old.Keep", true, false, DisplayName = "class, new file")]
    [DataRow(SiblingDelegateDeclaration, SiblingClass, "Old.Keep", true, false, DisplayName = "delegate, new file")]
    [DataRow(SiblingEnumDeclaration, SiblingAttribute, "Old.KeepAttribute", true, false, DisplayName = "enum attribute, new file")]
    [DataRow(SiblingClassDeclaration, SiblingClass, "Old.Keep", false, false, DisplayName = "class, same-file extraction")]
    [DataRow(SiblingClassDeclaration, SiblingClass, "Old.Keep", false, true, DisplayName = "class, rename in place (sibling in another file)")]
    [DataRow(SiblingDelegateDeclaration, SiblingClass, "Old.Keep", false, true, DisplayName = "delegate, rename in place (sibling in another file)")]
    public async Task Preview_Imports_The_Old_Namespace_For_A_Sibling_Left_Behind(
        string declaration, string sibling, string expectedBinding, bool relocate, bool siblingInOtherFile)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var source = siblingInOtherFile
            ? "namespace Old\n{\n    " + declaration + "\n}\n"
            : "namespace Old\n{\n    " + sibling + "\n\n    " + declaration + "\n}\n";
        (string Project, string Source)? other = siblingInOtherFile
            ? ("SampleLib", "namespace Old\n{\n    " + sibling + "\n}\n")
            : null;

        var (modified, _, sourcePath, destinationPath, _) = await PreviewRelocationAsync(
            workspace, source, otherFile: other, relocate: relocate);

        var movedPath = relocate ? destinationPath : sourcePath;
        var text = await ReadDocumentTextAsync(modified, movedPath);
        // A same-file import sits inside the appended block, so it is indented with the block's members.
        var indent = relocate ? string.Empty : "    ";
        StringAssert.Matches(text, new System.Text.RegularExpressions.Regex($@"(?m)^{indent}using Old;\r?$"),
            $"The moved declaration needs a formatted `using Old;`:\n{text}");
        var errors = await CompileErrorsInAsync(modified, sourcePath, destinationPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{text}");

        var compilation = await modified.Projects.Single(p => p.Name == "SampleLib").GetCompilationAsync(CancellationToken.None);
        Assert.IsNotNull(compilation);
        var moved = compilation.GetTypeByMetadataName("New.Selected");
        Assert.IsNotNull(moved, "Selected must arrive in New.");
        AssertTypeBinding(ReferencedTypeOf(moved), compilation, expectedBinding);
    }

    private static ITypeSymbol? ReferencedTypeOf(INamedTypeSymbol moved) => moved.TypeKind switch
    {
        TypeKind.Delegate => moved.DelegateInvokeMethod!.ReturnType,
        TypeKind.Enum => moved.GetAttributes().Single().AttributeClass,
        _ => moved.GetMembers().OfType<IFieldSymbol>().Single().Type,
    };

    private static async Task<string> ReadDocumentTextAsync(Microsoft.CodeAnalysis.Solution solution, string path) =>
        (await solution.Projects.SelectMany(p => p.Documents)
            .Single(d => string.Equals(d.FilePath, path, StringComparison.OrdinalIgnoreCase))
            .GetTextAsync(CancellationToken.None)).ToString();

    /// <summary>
    /// Regression (relocation-moved-declaration-sibling-import): an enclosing namespace of the old
    /// declaration (<c>A</c> for <c>A.B</c>) is in scope for the moved type only before the move. The
    /// receiving namespace needs <c>using A;</c> to keep binding <c>A.Keep</c>. A second sibling in
    /// <c>A.B</c> makes one declaration need both imports.
    /// </summary>
    [TestMethod]
    [DataRow(true, DisplayName = "new file")]
    [DataRow(false, DisplayName = "same-file extraction")]
    public async Task Preview_Imports_Every_Enclosing_Namespace_The_Moved_Declaration_Uses(bool relocate)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string source =
            "namespace A\n{\n    public class Keep { }\n\n    namespace B\n    {\n        public class Near { }\n\n        public class Selected { public Keep Field; public Near Other; }\n    }\n}\n";

        var (modified, _, sourcePath, destinationPath, _) = await PreviewRelocationAsync(
            workspace, source, relocate: relocate, fromNamespace: "A.B", toNamespace: "C");

        var text = await ReadDocumentTextAsync(modified, relocate ? destinationPath : sourcePath);
        StringAssert.Contains(text, "using A;", $"The moved declaration needs `using A;`:\n{text}");
        StringAssert.Contains(text, "using A.B;", $"The moved declaration needs `using A.B;`:\n{text}");
        var errors = await CompileErrorsInAsync(modified, sourcePath, destinationPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{text}");
        var compilation = await modified.Projects.Single(p => p.Name == "SampleLib").GetCompilationAsync(CancellationToken.None);
        Assert.IsNotNull(compilation);
        var moved = compilation.GetTypeByMetadataName("C.Selected");
        Assert.IsNotNull(moved, "Selected must arrive in C.");
        var fields = moved.GetMembers().OfType<IFieldSymbol>().ToDictionary(field => field.Name);
        AssertTypeBinding(fields["Field"].Type, compilation, "A.Keep");
        AssertTypeBinding(fields["Other"].Type, compilation, "A.B.Near");
    }

    /// <summary>
    /// Regression (relocation-moved-declaration-sibling-import): extension members reached through an
    /// explicit call and through an implicit <c>foreach</c> binding lose their binding when the type
    /// moves unless the old namespace is imported. The explicit call is a recorded lookup; the
    /// foreach is not. Before the fix the preview refused with "could not preserve every consumer
    /// binding".
    /// </summary>
    [TestMethod]
    [DataRow(true, DisplayName = "new file")]
    [DataRow(false, DisplayName = "same-file extraction")]
    public async Task Preview_Imports_The_Old_Namespace_For_Extensions_Used_Explicitly_And_Through_Foreach(bool relocate)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string source = """
            using System.Collections.Generic;

            namespace Old
            {
                public static class Ext
                {
                    public static IEnumerable<int> Doubled(this Selected s) => new[] { 2 };

                    public static IEnumerator<int> GetEnumerator(this Selected s) =>
                        ((IEnumerable<int>)new[] { 1, 2 }).GetEnumerator();
                }

                public class Selected
                {
                    public IEnumerable<int> Explicit() => this.Doubled();

                    public int Total()
                    {
                        var sum = 0;
                        foreach (var n in this) sum += n;
                        return sum;
                    }
                }
            }
            """;

        var (modified, _, sourcePath, destinationPath, _) = await PreviewRelocationAsync(workspace, source, relocate: relocate);

        var movedPath = relocate ? destinationPath : sourcePath;
        var text = await ReadDocumentTextAsync(modified, movedPath);
        StringAssert.Contains(text, "using Old;", $"The moved declaration needs `using Old;`:\n{text}");
        var errors = await CompileErrorsInAsync(modified, sourcePath, destinationPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{text}");
    }

    /// <summary>
    /// Regression (relocation-preserve-ambient-declaration-bindings): a destination type named like the
    /// sibling (<c>New.Keep</c> beside <c>Old.Keep</c>) outranks <c>using Old;</c>, and no import restores
    /// <c>Sub.Thing</c>. Each rebound type name is qualified with its original container, and the
    /// previewed, applied and reloaded solution binds the original types.
    /// </summary>
    [TestMethod]
    [DataRow(true, DisplayName = "new file")]
    [DataRow(false, DisplayName = "same-file extraction")]
    public async Task Preview_Qualifies_Ambient_Type_Names_That_A_Destination_Decoy_Would_Rebind(bool relocate)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string source = """
            namespace Old
            {
                public class Keep { public static int Count; }

                public class Other { public Keep Same; }

                public class Selected
                {
                    public Keep Field;
                    public Keep[] Many;
                    public Keep? Maybe;
                    public Sub.Thing Nested;

                    public int Run()
                    {
                        var local = new Keep();
                        return local is null ? 0 : Keep.Count;
                    }
                }

                namespace Sub
                {
                    public class Thing { }
                }
            }
            """;

        var (modified, _, sourcePath, destinationPath, preview) = await PreviewRelocationAsync(workspace, source,
            otherFile: ("SampleLib", "namespace New\n{\n    public class Keep { public static int Count; }\n}\n"), relocate: relocate);

        var movedPath = relocate ? destinationPath : sourcePath;
        async Task AssertOriginalBindingsAsync(Microsoft.CodeAnalysis.Solution solution)
        {
            var text = await ReadDocumentTextAsync(solution, movedPath);
            StringAssert.Contains(text, "var local = new global::Old.Keep();", text);
            var errors = await CompileErrorsInAsync(solution, sourcePath, destinationPath);
            Assert.AreEqual(0, errors.Count, $"The solution must compile. Errors:\n{string.Join("\n", errors)}\n{text}");
            var compilation = await solution.Projects.Single(p => p.Name == "SampleLib").GetCompilationAsync(CancellationToken.None);
            Assert.IsNotNull(compilation);
            var moved = compilation.GetTypeByMetadataName("New.Selected");
            Assert.IsNotNull(moved, text);
            var fields = moved.GetMembers().OfType<IFieldSymbol>().ToDictionary(field => field.Name);
            AssertTypeBinding(fields["Field"].Type, compilation, "Old.Keep");
            AssertTypeBinding(((IArrayTypeSymbol)fields["Many"].Type).ElementType, compilation, "Old.Keep");
            AssertTypeBinding(fields["Maybe"].Type, compilation, "Old.Keep");
            AssertTypeBinding(fields["Nested"].Type, compilation, "Old.Sub.Thing");
            var tree = moved.DeclaringSyntaxReferences.Single().SyntaxTree;
            var model = compilation.GetSemanticModel(tree);
            var nodes = (await tree.GetRootAsync()).DescendantNodes().ToArray();
            AssertTypeBinding(model.GetSymbolInfo(nodes.OfType<MemberAccessExpressionSyntax>()
                .Single(access => access.Name.Identifier.ValueText == "Count")).Symbol!.ContainingType, compilation, "Old.Keep");
            AssertTypeBinding(((IFieldSymbol)compilation.GetTypeByMetadataName("Old.Other")!.GetMembers("Same").Single()).Type,
                compilation, "Old.Keep");
        }

        await AssertOriginalBindingsAsync(modified);
        var applied = await RefactoringService.ApplyRefactoringAsync(preview.PreviewToken, "ambient_type_names", CancellationToken.None);
        Assert.IsTrue(applied.Success, applied.Error);
        await workspace.ReloadAsync();
        await AssertOriginalBindingsAsync(WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId));
    }

    private const string PlainSource = "public class Source { }";
    private const string AddableSource =
        "public class Source : System.Collections.IEnumerable { public System.Collections.IEnumerator GetEnumerator() => null; }";
    private const string EnumeratorExtension =
        "public static System.Collections.Generic.IEnumerator<int> GetEnumerator(this Source s) => null;";
    private const string DeconstructExtension =
        "public static void Deconstruct(this Source s, out int a, out int b) { a = 1; b = 2; }";
    private const string AddExtension = "public static void Add(this Source s, object value) { }";

    /// <summary>
    /// Regression (relocation-preserve-ambient-declaration-bindings): a destination extension member takes
    /// over a call the compiler makes without a written name. Nothing fails to compile, so the preview
    /// succeeded with the new binding. Each row is a separate compiler lookup; all must refuse.
    /// </summary>
    [TestMethod]
    [DataRow(PlainSource, EnumeratorExtension,
        "public void Run(Source s) { foreach (var x in s) { } }", DisplayName = "foreach")]
    [DataRow(PlainSource, "public static System.Runtime.CompilerServices.TaskAwaiter GetAwaiter(this Source s) => default;",
        "public async System.Threading.Tasks.Task Run(Source s) { await s; }", DisplayName = "await")]
    [DataRow("public class Gate { } public class Source { public Gate DisposeAsync() => null; }",
        "public static System.Runtime.CompilerServices.TaskAwaiter GetAwaiter(this Gate g) => default;",
        "public async System.Threading.Tasks.Task Run(Source s) { await using (s) { } }", DisplayName = "await using")]
    [DataRow(PlainSource, DeconstructExtension,
        "public int Run(Source s) { var (a, b) = s; return a + b; }", DisplayName = "deconstruction")]
    [DataRow(PlainSource, DeconstructExtension,
        "public bool Run(Source s) => s is (1, _);", DisplayName = "positional pattern")]
    [DataRow(PlainSource, "public static int Select(this Source s, System.Func<int, int> f) => 0;",
        "public int Run(Source s) => from x in s select x + 1;", DisplayName = "query clause")]
    [DataRow(AddableSource, AddExtension,
        "public Source Run() => new Source { 1 };", DisplayName = "collection initializer")]
    [DataRow(AddableSource, AddExtension,
        "public Source Run() => [1];", DisplayName = "collection expression")]
    [DataRow(PlainSource, EnumeratorExtension,
        "public int[] Run(Source s) => [.. s];", DisplayName = "spread")]
    [DataRow(PlainSource, "public static ref int GetPinnableReference(this Source s) => throw null;",
        "public unsafe void Run(Source s) { fixed (int* p = s) { } }", DisplayName = "fixed")]
    [DataRow(PlainSource, "extension(Source) { public static Source operator +(Source a, Source b) => a; }",
        "public Source Run(Source s) => s + s;", DisplayName = "extension operator")]
    public async Task Preview_Refuses_A_Destination_Extension_That_Would_Take_An_Unwritten_Call(
        string types, string extension, string use)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var source = "namespace Old\n{\n    " + types + "\n    public static class Ext { " + extension +
            " }\n    public class Selected { " + use + " }\n}\n";

        var ex = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() => PreviewRelocationAsync(workspace, source,
            otherFile: ("SampleLib", "namespace New\n{\n    using Old;\n\n    public static class Decoy { " + extension + " }\n}\n")));

        StringAssert.Contains(ex.Message, "could not preserve every binding in the moved declaration");
    }

    /// <summary>
    /// A collection expression of anonymous objects calls an <c>Add</c> no written code can spell. Only an
    /// instance <c>Add</c> that is certain to apply is accepted; an extension, or a generic instance method whose
    /// constraint rejects the element, leaves the call unverifiable and the preview refuses.
    /// </summary>
    [TestMethod]
    [DataRow("", DisplayName = "extension Add only")]
    [DataRow("public void Add<U>(U item) where U : struct { } ", DisplayName = "inapplicable generic instance Add")]
    public async Task Preview_Refuses_A_Collection_Add_It_Cannot_Verify(string instanceAdd)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string extension = "public static void Add<T>(this Bag<T> bag, T item) { }";
        var source = "namespace Old\n{\n    public class Bag<T> : System.Collections.IEnumerable { " + instanceAdd +
            "System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => null; }\n" +
            "    public static class Ext { " + extension + " }\n" +
            "    public class Selected { static void Take<T>(T item, Bag<T> bag) { } " +
            "public void Run() => Take(new { A = 1 }, [new { A = 2 }]); }\n}\n";

        var ex = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() => PreviewRelocationAsync(workspace, source,
            otherFile: ("SampleLib", "namespace New\n{\n    using Old;\n\n    public static class Decoy { " + extension + " }\n}\n")));

        StringAssert.Contains(ex.Message, "cannot verify a compiler-chosen call");
    }

    /// <summary>
    /// Regression (relocation-preserve-ambient-declaration-bindings): a consumer reaches the moved extension
    /// class only through <c>foreach</c>. The preview left it with <c>using Old;</c> alone, so it no longer
    /// enumerated. An extension block nests the member one type deeper than the moved class.
    /// </summary>
    [TestMethod]
    [DataRow("public static System.Collections.Generic.IEnumerator<int> GetEnumerator(this Source s) => null;",
        DisplayName = "extension method")]
    [DataRow("extension(Source s) { public System.Collections.Generic.IEnumerator<int> GetEnumerator() => null; }",
        DisplayName = "extension block")]
    public async Task Preview_Keeps_A_Consumer_Foreach_Bound_To_The_Moved_Extension_Class(string member)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var (modified, _, sourcePath, destinationPath, _) = await PreviewRelocationAsync(workspace,
            "namespace Old\n{\n    public class Source { }\n    public static class Selected { " + member + " }\n}\n",
            consumerSource: "using Old;\n\nnamespace Consumer\n{\n    public class Use\n    {\n" +
                "        public void Run(Source s) { foreach (var x in s) { } }\n    }\n}\n");

        var model = await RelocationModelAsync(modified, "Consumer.cs");
        Assert.IsEmpty(await CompileErrorsInAsync(modified, sourcePath, destinationPath, model.SyntaxTree.FilePath));
        var loop = (await model.SyntaxTree.GetRootAsync()).DescendantNodes().OfType<ForEachStatementSyntax>().Single();
        var declaring = model.GetForEachStatementInfo(loop).GetEnumeratorMethod!.ContainingType;
        AssertTypeBinding(declaring.IsExtension ? declaring.ContainingType : declaring, model.Compilation, "New.Selected");
    }

    /// <summary>
    /// Control (green before and after the fix): a moved declaration that uses no sibling must keep
    /// previewing with no added <c>using Old;</c>. Covers an anonymous type with a LINQ projection,
    /// a tuple, a nested type, a local function and a type parameter. It also covers the unwritten calls of a query with
    /// <c>let</c>, <c>await</c>, <c>foreach</c> and a deconstruction whose method names the moved type.
    /// A false refusal here means the binding check is too strict.
    /// </summary>
    [TestMethod]
    public async Task Preview_Adds_No_Import_When_The_Moved_Declaration_Uses_No_Sibling()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string source = """
            using System.Collections.Generic;
            using System.Linq;

            namespace Old
            {
                public class Selected<T>
                {
                    public (int Count, string Label) Pair() => (1, "x");

                    public class Nested { public int Value; }

                    public T Identity(T value)
                    {
                        T Local(T x) => x;
                        return Local(value);
                    }

                    public int Projected()
                    {
                        var items = new List<int> { 1, 2 };
                        var projected = items.Select(i => new { Value = i, Doubled = i * 2 }).ToList();
                        return projected[0].Doubled + projected[0].Value;
                    }

                    public void Deconstruct(out Selected<T> item, out int n) { item = this; n = 0; }

                    public async System.Threading.Tasks.Task<int> Unwritten()
                    {
                        await System.Threading.Tasks.Task.Yield();
                        var (item, n) = this;
                        foreach (var x in new List<Selected<T>> { item }) { }
                        var query = from i in new List<int> { n } let doubled = i * 2 select new { i, doubled };
                        return query.Count();
                    }

                    // Collection expressions whose target or element type cannot be written.
                    public static void Take<TItem>(TItem item, List<TItem> list) { }

                    public void Unspeakable(dynamic loose)
                    {
                        Take(new { A = 1 }, [new { A = 2 }]);
                        var items = new[] { new { B = new { C = 3 } } };
                        Take(items[0], [.. items]);
                        var lambda = (int x = 1) => x;
                        Take(lambda, [lambda]);
                        List<object> objects = [loose];
                    }
                }
            }
            """;

        var (modified, _, sourcePath, destinationPath, _) = await PreviewRelocationAsync(workspace, source);

        var text = await ReadDocumentTextAsync(modified, destinationPath);
        Assert.IsFalse(text.Contains("using Old;", StringComparison.Ordinal), $"No `using Old;` expected:\n{text}");
        var errors = await CompileErrorsInAsync(modified, sourcePath, destinationPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{text}");
    }

    /// <summary>
    /// A genuine miss still reads "not found": an enum in a DIFFERENT namespace must not turn the
    /// refusal into an unsupported-kind error.
    /// </summary>
    [TestMethod]
    public async Task Preview_Reports_Not_Found_When_The_Enum_Lives_In_Another_Namespace()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var fixtureDir = Path.Combine(workspace.GetPath("SampleLib"), RelocationFixtureDirectory);
        Directory.CreateDirectory(fixtureDir);
        await File.WriteAllTextAsync(Path.Combine(fixtureDir, "Source.cs"),
            "namespace Elsewhere\n{\n    public enum Selected { A }\n}\n", CancellationToken.None);
        var wsId = await workspace.LoadAsync(CancellationToken.None);

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            CreateService().PreviewChangeTypeNamespaceAsync(
                wsId, "Selected", "Old", "New", newFilePath: null, CancellationToken.None));

        StringAssert.Contains(ex.Message, "was not found in the workspace");
        Assert.IsFalse(ex.Message.Contains("type-kind", StringComparison.Ordinal), ex.Message);
    }

    [TestMethod]
    public async Task Preview_Rejects_Same_Source_And_Destination_Namespace()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var wsId = await workspace.LoadAsync(CancellationToken.None);

        var service = CreateService();
        await Assert.ThrowsExactlyAsync<PublicArgumentException>(() =>
            service.PreviewChangeTypeNamespaceAsync(
                wsId,
                typeName: "Dog",
                fromNamespace: "SampleLib",
                toNamespace: "SampleLib",
                newFilePath: null,
                CancellationToken.None));
    }

    [TestMethod]
    [DataRow("prefix")]
    [DataRow("parent")]
    [DataRow("root")]
    public async Task Preview_Rejects_Destination_Outside_Project_Sandbox(string shape)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        // Set up a type that CAN be located so we reach the sandbox check.
        var libDir = workspace.GetPath("SampleLib", "NsFixture2");
        Directory.CreateDirectory(libDir);
        await File.WriteAllTextAsync(
            Path.Combine(libDir, "Widget.cs"),
            "namespace Widgets.Source;\npublic sealed class Widget {}\n",
            CancellationToken.None);

        var wsId = await workspace.LoadAsync(CancellationToken.None);
        var service = CreateService();

        // An absolute path outside the project directory must be rejected.
        var outsidePath = shape switch
        {
            "prefix" => workspace.GetPath("SampleLib2", "Widget.cs"),
            "parent" => workspace.GetPath("SampleLib", "..", "Widget.cs"),
            _ => workspace.GetPath("SampleLib")
        };
        await Assert.ThrowsExactlyAsync<PublicArgumentException>(() =>
            service.PreviewChangeTypeNamespaceAsync(
                wsId,
                typeName: "Widget",
                fromNamespace: "Widgets.Source",
                toNamespace: "Widgets.Target",
                newFilePath: outsidePath,
                CancellationToken.None));
    }

    /// <summary>
    /// Perf-refactor regression (refactor-services-full-solution-scan-perf): the SymbolFinder-based
    /// <c>FindTypeInNamespaceAsync</c> must stay namespace-scoped. Two types share the short name
    /// <c>Gadget</c> in different namespaces; relocating from one namespace must resolve uniquely to
    /// that one type (the same-named type in the other namespace must NOT count as a duplicate
    /// match), exactly as the previous per-document syntax walk did.
    /// </summary>
    [TestMethod]
    public async Task Preview_Resolves_Uniquely_When_Same_Short_Name_Exists_In_Another_Namespace()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var fixtureDir = Path.Combine(workspace.GetPath("SampleLib"), "ScopedNameFixture");
        Directory.CreateDirectory(fixtureDir);

        // Gadget in Scope.Alpha — the one we relocate.
        await File.WriteAllTextAsync(
            Path.Combine(fixtureDir, "AlphaGadget.cs"),
            "namespace Scope.Alpha;\n\npublic sealed class Gadget\n{\n    public string Name { get; set; } = \"\";\n}\n",
            CancellationToken.None);

        // Gadget in Scope.Beta — a same-named type in a different namespace that must be ignored.
        await File.WriteAllTextAsync(
            Path.Combine(fixtureDir, "BetaGadget.cs"),
            "namespace Scope.Beta;\n\npublic sealed class Gadget\n{\n    public int Value { get; set; }\n}\n",
            CancellationToken.None);

        var wsId = await workspace.LoadAsync(CancellationToken.None);

        var service = CreateService();
        var preview = await service.PreviewChangeTypeNamespaceAsync(
            wsId,
            typeName: "Gadget",
            fromNamespace: "Scope.Alpha",
            toNamespace: "Scope.Relocated",
            newFilePath: null,
            CancellationToken.None);

        Assert.IsNotNull(preview);
        // Only the Scope.Alpha declaration must be rewritten; the Scope.Beta Gadget stays untouched.
        var alphaChange = preview.Changes.FirstOrDefault(c =>
            c.FilePath.EndsWith("AlphaGadget.cs", StringComparison.OrdinalIgnoreCase));
        Assert.IsNotNull(alphaChange, "AlphaGadget.cs should be part of the preview.");
        var betaChange = preview.Changes.FirstOrDefault(c =>
            c.FilePath.EndsWith("BetaGadget.cs", StringComparison.OrdinalIgnoreCase));
        Assert.IsNull(betaChange, "BetaGadget.cs (Scope.Beta.Gadget) must NOT be touched — namespace scoping resolves the match uniquely.");
    }

    /// <summary>
    /// Perf-refactor regression (refactor-services-full-solution-scan-perf): a genuinely ambiguous
    /// match — a <c>partial</c> type split across two files in the same namespace surfaces as one
    /// symbol with multiple declaring references — must still throw the ">1 match" ambiguity error,
    /// preserving the exact behaviour of the previous per-declaration walk.
    /// </summary>
    [TestMethod]
    public async Task Preview_Throws_On_Ambiguous_Match_For_Partial_Type_Split_Across_Files()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var fixtureDir = Path.Combine(workspace.GetPath("SampleLib"), "PartialAmbiguityFixture");
        Directory.CreateDirectory(fixtureDir);

        await File.WriteAllTextAsync(
            Path.Combine(fixtureDir, "TwinPartA.cs"),
            "namespace Dup;\n\npublic partial class Twin\n{\n    public string A { get; set; } = \"\";\n}\n",
            CancellationToken.None);
        await File.WriteAllTextAsync(
            Path.Combine(fixtureDir, "TwinPartB.cs"),
            "namespace Dup;\n\npublic partial class Twin\n{\n    public string B { get; set; } = \"\";\n}\n",
            CancellationToken.None);

        var wsId = await workspace.LoadAsync(CancellationToken.None);

        var service = CreateService();
        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            service.PreviewChangeTypeNamespaceAsync(
                wsId,
                typeName: "Twin",
                fromNamespace: "Dup",
                toNamespace: "Dup.Moved",
                newFilePath: null,
                CancellationToken.None));

        StringAssert.Contains(ex.Message, "matched multiple files");
    }

    /// <summary>
    /// Perf-refactor regression (refactor-services-full-solution-scan-perf): the compilation-symbol
    /// based <c>CountSiblingTypesInNamespaceAsync</c> must still count sibling types that live in a
    /// DIFFERENT project sharing the same namespace. Alpha (SampleLib) moves out of <c>Shared</c>
    /// while Beta (SampleApp) remains in <c>Shared</c>; because a sibling remains, a non-ambient
    /// consumer's <c>using Shared;</c> must be retained and a warning emitted. If the cross-project
    /// sibling were missed, the using would be dropped and no warning would appear.
    /// </summary>
    [TestMethod]
    public async Task Preview_Counts_Cross_Project_Sibling_Types_And_Keeps_Using()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        // Alpha lives in SampleLib under namespace Shared — this is the type we relocate.
        var libFixtureDir = Path.Combine(workspace.GetPath("SampleLib"), "CrossProjectSiblingFixture");
        Directory.CreateDirectory(libFixtureDir);
        await File.WriteAllTextAsync(
            Path.Combine(libFixtureDir, "Alpha.cs"),
            "namespace Shared;\n\npublic sealed class Alpha\n{\n    public string Name { get; set; } = \"\";\n}\n",
            CancellationToken.None);

        // Beta lives in SampleApp under the SAME namespace Shared — a cross-project sibling that
        // must keep `Shared` populated after Alpha moves out.
        var appFixtureDir = Path.Combine(workspace.GetPath("SampleApp"), "CrossProjectSiblingFixture");
        Directory.CreateDirectory(appFixtureDir);
        await File.WriteAllTextAsync(
            Path.Combine(appFixtureDir, "Beta.cs"),
            "namespace Shared;\n\npublic sealed class Beta\n{\n    public int Value { get; set; }\n}\n",
            CancellationToken.None);

        // Consumer (SampleApp, references SampleLib) in a non-ambient namespace with `using Shared;`
        // referencing Alpha.
        await File.WriteAllTextAsync(
            Path.Combine(appFixtureDir, "AlphaConsumer.cs"),
            "using Shared;\n\nnamespace Consumers;\n\npublic sealed class AlphaConsumer\n{\n    public Alpha? Value { get; set; }\n}\n",
            CancellationToken.None);

        var wsId = await workspace.LoadAsync(CancellationToken.None);

        var service = CreateService();
        var preview = await service.PreviewChangeTypeNamespaceAsync(
            wsId,
            typeName: "Alpha",
            fromNamespace: "Shared",
            toNamespace: "Shared.Moved",
            newFilePath: null,
            CancellationToken.None);

        Assert.IsNotNull(preview);
        Assert.IsNotNull(
            preview.Warnings,
            "A warning must be emitted because a cross-project sibling (Beta) remains in `Shared`, so `using Shared;` is kept.");
        Assert.IsTrue(
            preview.Warnings!.Any(w => w.Contains("Kept `using Shared;`", StringComparison.Ordinal)),
            $"Expected a kept-using warning naming `Shared`. Warnings:\n{string.Join("\n", preview.Warnings)}");
    }


    [TestMethod]
    public async Task Preview_Preserves_Original_Consumer_Bindings_ShortNames()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string consumer = """
            using Old;
            namespace Consumer;
            [Selected(1)]
            public class UsesAttribute { }
            """;
        const string other = """
            using Other;
            namespace Consumer {
                using Old;
                public class UsesType {
                    public SelectedAttribute? Value;
                    public System.Type Open = typeof(SelectedAttribute);
                    public System.Type Unrelated = typeof(Other.SelectedAttribute<>);
                    public string Name = nameof(SelectedAttribute);
                }
            }
            namespace Other {
                public class SelectedAttribute { }
                public class SelectedAttribute<T> { }
            }
            """;
        var (modified, _, _, destinationPath, _) = await PreviewRelocationAsync(workspace,
            """
            namespace Old;
            public class SelectedAttribute : System.Attribute
            {
                public SelectedAttribute(int value) { }
                public SelectedAttribute(string value) { }
            }
            """, consumer, otherFile: ("SampleLib", other), typeName: "SelectedAttribute");
        var originals = WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId);
        var originalModel = await RelocationModelAsync(originals, "Consumer.cs");
        var originalAttribute = (await originalModel.SyntaxTree.GetRootAsync()).DescendantNodes().OfType<AttributeSyntax>().Single();
        AssertTypeBinding(originalModel.GetSymbolInfo(originalAttribute).Symbol!.ContainingType, originalModel.Compilation, "Old.SelectedAttribute");

        var model = await RelocationModelAsync(modified, "Consumer.cs");
        var root = (CompilationUnitSyntax)await model.SyntaxTree.GetRootAsync();
        CollectionAssert.Contains(root.Usings.Select(directive => directive.NamespaceOrType.ToString()).ToArray(), "New");
        var attribute = root.DescendantNodes().OfType<AttributeSyntax>().Single();
        Assert.AreEqual("Selected", attribute.Name.ToString());
        var constructor = (IMethodSymbol)model.GetSymbolInfo(attribute).Symbol!;
        Assert.AreEqual(SpecialType.System_Int32, constructor.Parameters.Single().Type.SpecialType);
        AssertTypeBinding(constructor.ContainingType, model.Compilation, "New.SelectedAttribute");

        var otherOriginal = await RelocationModelAsync(originals, "OtherDeclaration.cs");
        var originalTypeof = (await otherOriginal.SyntaxTree.GetRootAsync()).DescendantNodes().OfType<TypeOfExpressionSyntax>().First();
        AssertTypeBinding(otherOriginal.GetTypeInfo(originalTypeof.Type).Type, otherOriginal.Compilation, "Old.SelectedAttribute");
        var otherModel = await RelocationModelAsync(modified, "OtherDeclaration.cs");
        var otherRoot = await otherModel.SyntaxTree.GetRootAsync();
        var uses = otherRoot.DescendantNodes().OfType<TypeOfExpressionSyntax>().ToArray();
        AssertTypeBinding(otherModel.GetTypeInfo(uses[0].Type).Type, model.Compilation, "New.SelectedAttribute");
        AssertTypeBinding(otherModel.GetTypeInfo(uses[1].Type).Type, model.Compilation, "Other.SelectedAttribute`1");
        var nameArgument = otherRoot.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single().ArgumentList.Arguments.Single().Expression;
        AssertTypeBinding(otherModel.GetSymbolInfo(nameArgument).Symbol, model.Compilation, "New.SelectedAttribute");
        var errors = await CompileErrorsInAsync(modified, destinationPath, root.SyntaxTree.FilePath, otherRoot.SyntaxTree.FilePath);
        Assert.IsEmpty(errors, string.Join("\n", errors));
    }

    [TestMethod]
    public async Task Preview_Preserves_Original_Consumer_Bindings_ExplicitForms()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var projectPath = workspace.GetPath("SampleLib", "SampleLib.csproj");
        var projectFile = XDocument.Load(projectPath);
        projectFile.Root!.Element("PropertyGroup")!.Add(new XElement("GenerateDocumentationFile", "true"));
        projectFile.Save(projectPath);
        const string consumer = """
            using static global /* static-root */ :: Old /* static-scope */ . /* static-type */ Selected;
            using W = Old.Selected;
            using A = Old;
            namespace Consumer;
            /// <summary>
            /// <see cref="Old.Selected"/>
            /// <see cref="Selected"/>
            /// <see cref="Old.Selected.Run(Old.Selected)"/>
            /// </summary>
            public class Uses
            {
                public Old /* type-scope */ . /* type-name */ Selected? Qualified;
                public global::Old.Selected? Global;
                public W? Aliased;
                public A.Selected? Dotted;
                public A::Selected? AliasQualified;
                public A.Keep? Control;
                public int Value = global /* receiver-root */ :: Old /* receiver-scope */ . /* receiver-name */ Selected.Number;
                public int Called = Run(new W());
            }
            """;
        var (modified, _, sourcePath, _, _) = await PreviewRelocationAsync(workspace,
            """
            namespace Old;
            using W = global::Old.Selected;
            public class Keep { public W? Relocated; }
            public class Selected
            {
                public const int Number = 1;
                public W? Self;
                public static int Run(Selected value) => 1;
                public static int Run(global::Old.Keep value) => 2;
            }
            """, "using Old;\n" + consumer, relocate: false);
        var original = await RelocationModelAsync(WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId), "Consumer.cs");
        Assert.AreEqual(DocumentationMode.Diagnose, ((CSharpParseOptions)original.SyntaxTree.Options).DocumentationMode);
        var originalCref = (await original.SyntaxTree.GetRootAsync()).DescendantNodes(descendIntoTrivia: true)
            .OfType<QualifiedCrefSyntax>().Single(cref => cref.Member is NameMemberCrefSyntax { Parameters: not null });
        var originalOverload = (IMethodSymbol)original.GetSymbolInfo(originalCref).Symbol!;
        AssertTypeBinding(originalOverload.Parameters.Single().Type, original.Compilation, "Old.Selected");

        var projected = await RelocationModelAsync(modified, "Consumer.cs");
        var model = projected.Compilation;
        var type = model.GetTypeByMetadataName("Consumer.Uses")!;
        foreach (var name in new[] { "Qualified", "Global", "Aliased", "Dotted", "AliasQualified" })
            AssertTypeBinding(((IFieldSymbol)type.GetMembers(name).Single()).Type, model, "New.Selected");
        AssertTypeBinding(((IFieldSymbol)type.GetMembers("Control").Single()).Type, model, "Old.Keep");
        var projectedRoot = await projected.SyntaxTree.GetRootAsync();
        var actualComments = projectedRoot.DescendantTrivia().Where(trivia => trivia.IsKind(SyntaxKind.MultiLineCommentTrivia))
            .Select(trivia => trivia.ToString()).ToArray();
        CollectionAssert.AreEqual(new[]
        {
            "/* static-root */", "/* static-scope */", "/* static-type */", "/* type-scope */", "/* type-name */",
            "/* receiver-root */", "/* receiver-scope */", "/* receiver-name */",
        }, actualComments);
        var crefNodes = projectedRoot.DescendantNodes(descendIntoTrivia: true).OfType<XmlCrefAttributeSyntax>().Select(attribute => attribute.Cref).ToArray();
        Assert.HasCount(3, crefNodes);
        foreach (var cref in crefNodes.Take(2))
            AssertTypeBinding(projected.GetSymbolInfo(cref).Symbol, model, "New.Selected");
        var newOverload = (IMethodSymbol)projected.GetSymbolInfo(crefNodes[2]).Symbol!;
        AssertTypeBinding(newOverload.ContainingType, model, "New.Selected");
        AssertTypeBinding(newOverload.Parameters.Single().Type, model, "New.Selected");
        var invocation = projectedRoot.DescendantNodes().OfType<InvocationExpressionSyntax>().Single();
        Assert.IsTrue(SymbolEqualityComparer.Default.Equals(newOverload, projected.GetSymbolInfo(invocation).Symbol));
        AssertTypeBinding(((IFieldSymbol)model.GetTypeByMetadataName("New.Selected")!.GetMembers("Self").Single()).Type, model, "New.Selected");
        AssertTypeBinding(((IFieldSymbol)model.GetTypeByMetadataName("Old.Keep")!.GetMembers("Relocated").Single()).Type, model, "New.Selected");
        Assert.IsFalse(projected.GetDiagnostics().Any(diagnostic => diagnostic.Id is "CS0419" or "CS1574" or "CS1584"));
        Assert.IsEmpty(await CompileErrorsInAsync(modified, sourcePath, projected.SyntaxTree.FilePath));
    }

    [TestMethod]
    public async Task Preview_Preserves_Original_Consumer_Bindings_OldImportsRespectBoundScope()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var (modified, _, _, _, preview) = await PreviewRelocationAsync(workspace,
            "namespace Old; public class Selected { }",
            """
            using Old;
            using Sub = global::Old.Sub;
            public class ConsumerOne { public Selected? Value; public Sub.Keep? Control; }
            """, otherFile: ("SampleLib", """
            namespace Old.Sub { public class Keep { } }
            namespace Consumer.Old { public class Keep { } }
            namespace Consumer
            {
                using Old;
                public class ConsumerTwo { public global::Old.Selected? Value; public Keep? Control; }
            }
            """));
        var model = await RelocationModelAsync(modified, "Consumer.cs");
        var oneRoot = (CompilationUnitSyntax)await model.SyntaxTree.GetRootAsync();
        // A namespace import brings in only the types declared directly in that namespace. Once
        // the selected type leaves, Old holds only the child namespace Old.Sub, so the import is
        // inert and goes, as it did before the binding-based pass; the alias still reaches Old.Sub.
        Assert.IsFalse(oneRoot.Usings.Any(usingDirective => usingDirective.Alias is null && usingDirective.Name?.ToString() == "Old"),
            oneRoot.ToFullString());
        Assert.IsNull(preview.Warnings, string.Join("\n", preview.Warnings ?? []));
        var one = model.Compilation.GetTypeByMetadataName("ConsumerOne")!;
        AssertTypeBinding(((IFieldSymbol)one.GetMembers("Value").Single()).Type, model.Compilation, "New.Selected");
        AssertTypeBinding(((IFieldSymbol)one.GetMembers("Control").Single()).Type, model.Compilation, "Old.Sub.Keep");
        var modelTwo = await RelocationModelAsync(modified, "OtherDeclaration.cs");
        var twoRoot = await modelTwo.SyntaxTree.GetRootAsync();
        var relative = twoRoot.DescendantNodes().OfType<UsingDirectiveSyntax>().Single(usingDirective => usingDirective.Name?.ToString() == "Old");
        Assert.AreEqual("Consumer.Old", modelTwo.GetSymbolInfo(relative.NamespaceOrType).Symbol!.ToDisplayString());
        var two = modelTwo.Compilation.GetTypeByMetadataName("Consumer.ConsumerTwo")!;
        AssertTypeBinding(((IFieldSymbol)two.GetMembers("Value").Single()).Type, modelTwo.Compilation, "New.Selected");
        AssertTypeBinding(((IFieldSymbol)two.GetMembers("Control").Single()).Type, modelTwo.Compilation, "Consumer.Old.Keep");
        Assert.IsEmpty(await CompileErrorsInAsync(modified, model.SyntaxTree.FilePath, modelTwo.SyntaxTree.FilePath));
    }

    [TestMethod]
    public async Task Preview_Preserves_Original_Consumer_Bindings_DestinationImportDoesNotCaptureUnrelatedLookup()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var (modified, _, _, _, _) = await PreviewRelocationAsync(workspace,
            "namespace Old; public class Selected { }",
            """
            using Old;
            using Other;
            namespace UsesSelected { public class A { public Selected? Value; } }
            namespace UsesUnrelated {
                public class B { public Decoy? Value; }
            }
            """,
            otherFile: ("SampleLib", "namespace Other { public class Decoy { } } namespace New { public class Decoy { } }"));
        var original = await RelocationModelAsync(WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId), "Consumer.cs");
        var originalType = original.Compilation.GetTypeByMetadataName("UsesUnrelated.B")!;
        AssertTypeBinding(((IFieldSymbol)originalType.GetMembers("Value").Single()).Type, original.Compilation, "Other.Decoy");

        var model = await RelocationModelAsync(modified, "Consumer.cs");
        var root = (CompilationUnitSyntax)await model.SyntaxTree.GetRootAsync();
        Assert.IsFalse(root.Usings.Any(usingDirective => usingDirective.NamespaceOrType.ToString() == "New"));
        StringAssert.Contains(root.ToFullString(), "global::New.Selected");
        var a = model.Compilation.GetTypeByMetadataName("UsesSelected.A")!;
        var b = model.Compilation.GetTypeByMetadataName("UsesUnrelated.B")!;
        AssertTypeBinding(((IFieldSymbol)a.GetMembers("Value").Single()).Type, model.Compilation, "New.Selected");
        AssertTypeBinding(((IFieldSymbol)b.GetMembers("Value").Single()).Type, model.Compilation, "Other.Decoy");
        Assert.IsEmpty(await CompileErrorsInAsync(modified, model.SyntaxTree.FilePath));
    }


    [TestMethod]
    public async Task Preview_Preserves_Original_Consumer_Bindings_OnlySelectedAliasOperandChanges()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var appProjectPath = workspace.GetPath("SampleApp", "SampleApp.csproj");
        var app = XDocument.Load(appProjectPath);
        app.Descendants("ProjectReference").Single().SetAttributeValue("Aliases", "Dep");
        app.Save(appProjectPath);
        await File.WriteAllTextAsync(workspace.GetPath("SampleApp", "Program.cs"), "System.Console.WriteLine();\n");
        await WriteFixtureFileAsync(workspace, "SampleLib", "Wrapper.cs", "namespace P; public class Wrapper<T> { }");
        await WriteFixtureFileAsync(workspace, "SampleApp", "AppSource.cs", """
            extern alias Dep;

            namespace Old;
            using W = Dep::P.Wrapper<global::Old.Selected>;
            using Pair = (global::Old.Selected, int);

            public class Selected { public W? Wrapped; public Pair Tuple; }
            public class Retained { public W? Wrapped; public Pair Tuple; }
            """);

        var id = await workspace.LoadAsync();
        var original = WorkspaceManager.GetCurrentSolution(id);
        await AssertAliasesAsync(original, "Old", ["Selected", "Retained"]);
        var preview = await CreateService().PreviewChangeTypeNamespaceAsync(id, "Selected", "Old", "New", null, CancellationToken.None);
        var retrieved = PreviewStore.Retrieve(preview.PreviewToken);
        Assert.IsNotNull(retrieved);
        var modified = retrieved.Value.ModifiedSolution;
        await AssertAliasesAsync(modified, "New", ["Selected"]);
        await AssertAliasesAsync(modified, "Old", ["Retained"]);

        async Task AssertAliasesAsync(Solution solution, string typeNamespace, string[] declarations)
        {
            var model = await RelocationModelAsync(solution, "AppSource.cs", "SampleApp");
            var source = await model.SyntaxTree.GetRootAsync();
            foreach (var name in declarations)
            {
                var declaration = model.Compilation.GetTypeByMetadataName(typeNamespace + "." + name)!;
                var wrapped = (INamedTypeSymbol)((IFieldSymbol)declaration.GetMembers("Wrapped").Single()).Type;
                Assert.AreEqual(TypeKind.Class, wrapped.TypeKind);
                Assert.AreEqual("Wrapper`1", wrapped.MetadataName);
                Assert.AreEqual("P", wrapped.ContainingNamespace.Name);
                Assert.AreEqual(solution.Projects.Single(project => project.Name == "SampleLib").AssemblyName,
                    wrapped.ContainingAssembly.Name);
                var expected = solution == original ? "Old.Selected" : "New.Selected";
                AssertTypeBinding(wrapped.TypeArguments.Single(), model.Compilation, expected);
                var tuple = (INamedTypeSymbol)((IFieldSymbol)declaration.GetMembers("Tuple").Single()).Type;
                Assert.IsTrue(tuple.IsTupleType);
                AssertTypeBinding(tuple.TupleElements[0].Type, model.Compilation, expected);
                Assert.AreEqual(SpecialType.System_Int32, tuple.TupleElements[1].Type.SpecialType);
            }

            var scopes = source.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>().Where(scope => scope.Name.ToString() == typeNamespace);
            var scopeAlias = scopes.Single().Usings.Single(directive => directive.Alias?.Name.Identifier.ValueText == "W");
            StringAssert.StartsWith(scopeAlias.NamespaceOrType.ToString(), "Dep::P.Wrapper<");
            Assert.IsEmpty(await CompileErrorsInAsync(solution, model.SyntaxTree.FilePath));
        }
    }


    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Preview_Preserves_Original_Consumer_Bindings_UsesAliasOnlyReference(bool namespaceAlias)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var appProjectPath = workspace.GetPath("SampleApp", "SampleApp.csproj");
        var app = XDocument.Load(appProjectPath);
        app.Descendants("ProjectReference").Single().SetAttributeValue("Aliases", "Dep");
        app.Save(appProjectPath);
        await File.WriteAllTextAsync(workspace.GetPath("SampleApp", "Program.cs"), "System.Console.WriteLine();\n");
        var selectedReferences = namespaceAlias
            ? "public A.Selected? Value; public A::Selected? ColonValue; public int Number = A.Selected.Number;"
            : "public Selected? Value;";
        var consumer = $$"""
            extern alias Dep;
            using Dep::Old;
            using A = Dep::Old;

            public class Consumer
            {
                {{selectedReferences}}
                public A.Keep? Control;
            }
            """;
        var (modified, _, _, _, _) = await PreviewRelocationAsync(workspace,
            "namespace Old; public class Selected { public const int Number = 7; } public class Keep { }",
            consumer, consumerProject: "SampleApp", relocate: false);
        await VerifyAsync(WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId), "Old.Selected");
        var model = await VerifyAsync(modified, "New.Selected");
        var root = await model.SyntaxTree.GetRootAsync();
        var text = root.ToFullString();
        StringAssert.Contains(text, "using Dep::Old;");
        StringAssert.Contains(text, "using A = Dep::Old;");
        StringAssert.Contains(text, "A.Keep");
        StringAssert.Contains(text, "Dep::New");
        var errors = await CompileErrorsInAsync(modified, model.SyntaxTree.FilePath);
        Assert.IsEmpty(errors, string.Join("\n", errors));

        async Task<SemanticModel> VerifyAsync(Solution solution, string selectedMetadataName)
        {
            var semanticModel = await RelocationModelAsync(solution, "Consumer.cs", "SampleApp");
            var compilation = semanticModel.Compilation;
            var dependency = compilation.References.Single(reference => reference.Properties.Aliases.Contains("Dep"));
            var aliasAssembly = (IAssemblySymbol)compilation.GetAssemblyOrModuleSymbol(dependency)!;
            var owner = compilation.GetTypeByMetadataName("Consumer")!;
            var selected = ((IFieldSymbol)owner.GetMembers("Value").Single()).Type;
            var sibling = ((IFieldSymbol)owner.GetMembers("Control").Single()).Type;
            var expected = aliasAssembly.GetTypeByMetadataName(selectedMetadataName);
            Assert.IsNotNull(expected);
            Assert.IsTrue(SymbolEqualityComparer.Default.Equals(expected, selected));
            if (namespaceAlias)
            {
                var qualified = ((IFieldSymbol)owner.GetMembers("ColonValue").Single()).Type;
                Assert.IsTrue(SymbolEqualityComparer.Default.Equals(expected, qualified));
                var tokens = (await semanticModel.SyntaxTree.GetRootAsync()).DescendantNodes().OfType<MemberAccessExpressionSyntax>();
                var staticMember = tokens.Single(access => access.Name.Identifier.ValueText == "Number");
                Assert.IsTrue(SymbolEqualityComparer.Default.Equals(expected.GetMembers("Number").Single(),
                    semanticModel.GetSymbolInfo(staticMember).Symbol));
            }
            Assert.IsTrue(SymbolEqualityComparer.Default.Equals(aliasAssembly.GetTypeByMetadataName("Old.Keep"), sibling));
            return semanticModel;
        }
    }

    /// <summary>
    /// A document that never spells the moved type or the old namespace can still depend on it
    /// through a global import in another file. Here an extension method of the moved class is
    /// reached only through <c>global using Old;</c>, which goes away with the old namespace, so
    /// the extension's caller must be repaired too.
    /// </summary>
    [TestMethod]
    public async Task Preview_Preserves_Original_Consumer_Bindings_ThroughAnotherFilesGlobalImport()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var (modified, _, _, destinationPath, _) = await PreviewRelocationAsync(workspace,
            "namespace Old; public static class Selected { public static int Twice(this int value) => value * 2; }",
            "global using Old;\n",
            otherFile: ("SampleLib", "public class UsesExtension { public int Value = 1.Twice(); }\n"));

        var model = await RelocationModelAsync(modified, "OtherDeclaration.cs");
        var root = (CompilationUnitSyntax)await model.SyntaxTree.GetRootAsync();
        CollectionAssert.Contains(root.Usings.Select(directive => directive.NamespaceOrType.ToString()).ToArray(), "New");
        var call = root.DescendantNodes().OfType<InvocationExpressionSyntax>().Single();
        var method = (IMethodSymbol)model.GetSymbolInfo(call).Symbol!;
        AssertTypeBinding(method.ReducedFrom!.ContainingType, model.Compilation, "New.Selected");
        var consumer = await RelocationModelAsync(modified, "Consumer.cs");
        var errors = await CompileErrorsInAsync(modified, destinationPath, model.SyntaxTree.FilePath, consumer.SyntaxTree.FilePath);
        Assert.IsEmpty(errors, string.Join("\n", errors));
    }

    /// <summary>
    /// A consumer that sees the old namespace only through another file's
    /// <c>global using Dep::Old;</c> has no <c>extern alias Dep</c> of its own, so a
    /// <c>Dep::New.Selected</c> qualifier cannot bind there. The repair belongs to the owning
    /// global import: it is retargeted when the old namespace empties, and gains a
    /// <c>global using Dep::New;</c> sibling while other types still need the old one.
    /// </summary>
    [TestMethod]
    [DataRow(false, DisplayName = "old namespace empties")]
    [DataRow(true, DisplayName = "old namespace keeps a sibling")]
    public async Task Preview_Preserves_Original_Consumer_Bindings_GlobalExternImportFromAnotherFile(bool keepSibling)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var appProjectPath = workspace.GetPath("SampleApp", "SampleApp.csproj");
        var app = XDocument.Load(appProjectPath);
        app.Descendants("ProjectReference").Single().SetAttributeValue("Aliases", "Dep");
        app.Save(appProjectPath);
        await File.WriteAllTextAsync(workspace.GetPath("SampleApp", "Program.cs"), "System.Console.WriteLine();\n");
        await WriteFixtureFileAsync(workspace, "SampleApp", "Imports.cs", "extern alias Dep;\nglobal using Dep::Old;\n");
        var consumer = "public class Consumer\n{\n    public Selected? Value;\n" +
            (keepSibling ? "    public Keep? Control;\n" : "") + "}\n";
        var (modified, _, _, _, _) = await PreviewRelocationAsync(workspace,
            "namespace Old; public class Selected { }" + (keepSibling ? " public class Keep { }" : ""),
            consumer, consumerProject: "SampleApp", relocate: false);

        var model = await RelocationModelAsync(modified, "Consumer.cs", "SampleApp");
        Assert.AreEqual(consumer, (await model.SyntaxTree.GetTextAsync()).ToString(),
            "The consumer has no extern alias in scope, so its own text must not change.");
        var compilation = model.Compilation;
        var dependency = compilation.References.Single(reference => reference.Properties.Aliases.Contains("Dep"));
        var aliasAssembly = (IAssemblySymbol)compilation.GetAssemblyOrModuleSymbol(dependency)!;
        var owner = compilation.GetTypeByMetadataName("Consumer")!;
        Assert.IsTrue(SymbolEqualityComparer.Default.Equals(aliasAssembly.GetTypeByMetadataName("New.Selected"),
            ((IFieldSymbol)owner.GetMembers("Value").Single()).Type));
        if (keepSibling)
        {
            Assert.IsTrue(SymbolEqualityComparer.Default.Equals(aliasAssembly.GetTypeByMetadataName("Old.Keep"),
                ((IFieldSymbol)owner.GetMembers("Control").Single()).Type));
        }

        var imports = await RelocationModelAsync(modified, "Imports.cs", "SampleApp");
        var importsText = (await imports.SyntaxTree.GetTextAsync()).ToString();
        var expected = keepSibling
            ? "extern alias Dep;\nglobal using Dep::Old;\nglobal using Dep::New;\n"
            : "extern alias Dep;\nglobal using Dep::New;\n";
        Assert.AreEqual(expected, importsText);
        var errors = await CompileErrorsInAsync(modified, model.SyntaxTree.FilePath, imports.SyntaxTree.FilePath);
        Assert.IsEmpty(errors, string.Join("\n", errors));
    }

    /// <summary>
    /// The global alias keeps its source file, so the file stays its single owner whether or not
    /// another declaration remains there, and the relocated file never repeats it.
    /// </summary>
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task Preview_Preserves_Original_Consumer_Bindings_GlobalAliasHasOneOwner(bool keepSibling, bool conditional)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string alias = "global using W = global::Old.Selected;\n";
        var aliasSource = conditional
            ? "#if NET\n" + alias + (keepSibling ? "#else\n// inactive global alias\n" : "") + "#endif\n"
            : alias;
        var source = aliasSource +
            "using System.Text;\nnamespace Old;\npublic class Selected { public StringBuilder Builder = new(); }\n" +
            (keepSibling ? "public class Retained { public W? Value; }\n" : "");
        var (modified, retained, sourcePath, destinationPath, _) = await PreviewRelocationAsync(
            workspace, source, "public class Consumer { public W? Value; }");
        Assert.IsNotNull(retained, "the global alias applies to the whole project, so its file must survive");
        var project = modified.Projects.Single(item => item.Name == "SampleLib");
        var globalAliasPaths = new List<string>();
        foreach (var document in project.Documents)
        {
            var root = (CompilationUnitSyntax)(await document.GetSyntaxRootAsync())!;
            globalAliasPaths.AddRange(root.Usings
                .Where(directive => directive.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword) && directive.Alias?.Name.Identifier.ValueText == "W")
                .Select(_ => document.FilePath!));
        }
        CollectionAssert.AreEqual(new[] { sourcePath }, globalAliasPaths);
        var destination = project.Documents.Single(document => document.FilePath == destinationPath);
        var destinationRoot = (CompilationUnitSyntax)(await destination.GetSyntaxRootAsync())!;
        Assert.IsTrue(destinationRoot.Usings.Any(directive => directive.Name?.ToString() == "System.Text"));
        var parseErrors = destinationRoot.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.IsEmpty(parseErrors, string.Join("\n", parseErrors.Select(diagnostic => diagnostic.ToString())));
        if (conditional)
        {
            var directives = destinationRoot.DescendantTrivia().Select(trivia => trivia.GetStructure()).OfType<DirectiveTriviaSyntax>().ToArray();
            var start = directives.OfType<IfDirectiveTriviaSyntax>().Single();
            Assert.IsInstanceOfType<EndIfDirectiveTriviaSyntax>(start.GetRelatedDirectives().Last());
            if (keepSibling)
                StringAssert.Contains(destinationRoot.ToFullString(), "// inactive global alias");
        }
        var model = await RelocationModelAsync(modified, "Consumer.cs");
        var consumer = model.Compilation.GetTypeByMetadataName("Consumer")!;
        AssertTypeBinding(((IFieldSymbol)consumer.GetMembers("Value").Single()).Type, model.Compilation, "New.Selected");
        if (keepSibling)
        {
            var sibling = model.Compilation.GetTypeByMetadataName("Old.Retained")!;
            AssertTypeBinding(((IFieldSymbol)sibling.GetMembers("Value").Single()).Type, model.Compilation, "New.Selected");
        }
        Assert.IsEmpty(await CompileErrorsInAsync(modified, sourcePath, destinationPath, model.SyntaxTree.FilePath));
    }

    [TestMethod]
    public async Task Preview_Preserves_Original_Consumer_Bindings_LinkedViewsAgree()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var (linkedPath, id, original) = await SetUpLinkedConsumersAsync(workspace, conflict: false);
        await AssertLinkedConsumerBindingAsync(original, "SampleApp", "Old.Selected");
        await AssertLinkedConsumerBindingAsync(original, "SampleAlternate", "Old.Selected");
        var preview = await CreateService().PreviewChangeTypeNamespaceAsync(id, "Selected", "Old", "New", null, CancellationToken.None);
        var retrieved = PreviewStore.Retrieve(preview.PreviewToken);
        Assert.IsNotNull(retrieved);
        var modified = retrieved.Value.ModifiedSolution;
        var firstText = await AssertLinkedConsumerBindingAsync(modified, "SampleApp", "New.Selected");
        var secondText = await AssertLinkedConsumerBindingAsync(modified, "SampleAlternate", "New.Selected");
        Assert.AreEqual(firstText, secondText);
        Assert.HasCount(1, preview.Changes.Where(change => change.FilePath == linkedPath).ToArray());
        AssertProjectGraph(original, modified);
    }

    [TestMethod]
    public async Task Preview_Preserves_Original_Consumer_Bindings_LinkedConflict()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var (linkedPath, id, original) = await SetUpLinkedConsumersAsync(workspace, conflict: true);
        var text = await AssertLinkedConsumerBindingAsync(original, "SampleApp", "Old.Selected");
        Assert.AreEqual(text, await AssertLinkedConsumerBindingAsync(original, "SampleAlternate", "Decoy.Selected"));
        var error = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() =>
            CreateService().PreviewChangeTypeNamespaceAsync(id, "Selected", "Old", "New", null, CancellationToken.None));
        StringAssert.Contains(error.Message, "linked");
        Assert.IsFalse(error.Message.Contains(workspace.RootPath, StringComparison.OrdinalIgnoreCase));
        Assert.AreEqual(text, await File.ReadAllTextAsync(linkedPath));
        var after = WorkspaceManager.GetCurrentSolution(id);
        Assert.AreEqual(text, await AssertLinkedConsumerBindingAsync(after, "SampleApp", "Old.Selected"));
        Assert.AreEqual(text, await AssertLinkedConsumerBindingAsync(after, "SampleAlternate", "Decoy.Selected"));
        AssertProjectGraph(original, after);
    }

    private static async Task<(string LinkedPath, string WorkspaceId, Solution Original)> SetUpLinkedConsumersAsync(
        IsolatedWorkspaceScope workspace, bool conflict)
    {
        const string alternate = "SampleAlternate";
        AddProjectToCopiedSolution(workspace.RootPath, alternate, "net10.0");
        var alternatePath = workspace.GetPath(alternate, alternate + ".csproj");
        var project = XDocument.Load(alternatePath);
        var items = new XElement("ItemGroup",
            new XElement("Compile", new XAttribute("Include", "../SampleApp/SharedConsumer.cs"), new XAttribute("Link", "SharedConsumer.cs")));
        project.Root!.Add(items);
        if (conflict)
        {
            await File.WriteAllTextAsync(workspace.GetPath(alternate, "Alternate.cs"), """
                global using Old = global::Decoy;
                namespace Decoy;
                public class Selected { }
                """);
        }
        else
        {
            items.Add(new XElement("ProjectReference", new XAttribute("Include", "../SampleLib/SampleLib.csproj")));
        }
        project.Save(alternatePath);
        var linkedPath = workspace.GetPath("SampleApp", "SharedConsumer.cs");
        await File.WriteAllTextAsync(linkedPath, "public class LinkedUse { public Old.Selected? Value; }\n");
        await WriteFixtureFileAsync(workspace, "SampleLib", "Source.cs", "namespace Old; public class Selected { }");
        var id = await workspace.LoadAsync();
        var solution = WorkspaceManager.GetCurrentSolution(id);
        var linked = solution.GetDocumentIdsWithFilePath(linkedPath);
        Assert.HasCount(2, linked);
        return (linkedPath, id, solution);
    }

    private static async Task<string> AssertLinkedConsumerBindingAsync(Solution solution, string project, string expected)
    {
        var model = await RelocationModelAsync(solution, "SharedConsumer.cs", project);
        var owner = model.Compilation.GetTypeByMetadataName("LinkedUse")!;
        var field = (IFieldSymbol)owner.GetMembers("Value").Single();
        AssertTypeBinding(field.Type, model.Compilation, expected);
        Assert.IsFalse(model.GetDiagnostics().Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var root = await model.SyntaxTree.GetRootAsync();
        return root.ToFullString();
    }

    [TestMethod]
    [DataRow(false, DisplayName = "in place")]
    [DataRow(true, DisplayName = "new file")]
    public async Task Preview_Refuses_Malformed_Destination_Namespace(bool relocate)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var sourcePath = workspace.GetPath("SampleLib", "MalformedDestination.cs");
        await File.WriteAllTextAsync(sourcePath, "namespace Old; public class Selected { }\n");
        var id = await workspace.LoadAsync();
        var destinationPath = relocate ? workspace.GetPath("SampleLib", "MalformedDestinationMoved.cs") : null;

        var failures = new List<string>();
        foreach (var input in new[] { "New.", "New..B", "New<T>", "global::New", "1New", "a b", "New//c", "New{", "New;class Z{}" })
        {
            try
            {
                await CreateService().PreviewChangeTypeNamespaceAsync(id, "Selected", "Old", input, destinationPath, CancellationToken.None);
                failures.Add($"'{input}': accepted");
            }
            catch (PublicArgumentException error)
            {
                if (error.ParamName != "toNamespace" || error.Message.Contains(input, StringComparison.Ordinal))
                    failures.Add($"'{input}': {error.ParamName}: {error.Message}");
            }
            catch (PublicInvalidOperationException error)
            {
                failures.Add($"'{input}': unrelated refusal: {error.Message}");
            }
        }

        Assert.IsEmpty(failures, string.Join("\n", failures));
    }

    [TestMethod]
    [DataRow("class", "class")]
    [DataRow("N\\u0065w", "New")]
    [DataRow(" New . @class ", "New.class")]
    public async Task Preview_Normalizes_Escaped_Destination_Namespace(string input, string metadataNamespace)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var (modified, _, sourcePath, _, _) = await PreviewRelocationAsync(workspace,
            "namespace Old; public class Selected { }",
            "using Old;\npublic class Consumer { public Selected? Value; }\n",
            relocate: false, toNamespace: input);

        var model = await RelocationModelAsync(modified, "Consumer.cs");
        var consumer = model.Compilation.GetTypeByMetadataName("Consumer")!;
        AssertTypeBinding(((IFieldSymbol)consumer.GetMembers("Value").Single()).Type, model.Compilation, metadataNamespace + ".Selected");
        var errors = await CompileErrorsInAsync(modified, sourcePath, model.SyntaxTree.FilePath);
        Assert.IsEmpty(errors, string.Join("\n", errors));
    }

    [TestMethod]
    [DataRow(false, DisplayName = "same file")]
    [DataRow(true, DisplayName = "new file")]
    public async Task Preview_Keeps_Disabled_Import_In_Both_Declarations(bool relocate)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string guardedField = "#if GUARD\n    public Stopwatch? Watch;\n#endif\n";
        var (modified, _, sourcePath, destinationPath, _) = await PreviewRelocationAsync(workspace,
            "namespace Old;\n\n#if GUARD\nusing System.Diagnostics;\n#endif\n" +
            "public class Selected\n{\n" + guardedField + "}\n" +
            "public class Retained\n{\n" + guardedField + "}\n",
            relocate: relocate);

        foreach (var defines in new[] { Array.Empty<string>(), ["GUARD"] })
        {
            var compilation = await CompileSampleLibUnderDefinesAsync(modified, defines);
            var errors = compilation.GetDiagnostics()
                .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error &&
                    (diagnostic.Location.SourceTree?.FilePath == sourcePath || diagnostic.Location.SourceTree?.FilePath == destinationPath))
                .ToArray();
            Assert.IsEmpty(errors, string.Join("\n", errors.Select(error => error.ToString())));
        }
    }

    public static IEnumerable<object[]> ExternImportCases()
    {
        (string Import, string Member, string Kept)[] shapes =
        [
            ("using Q = Dep::P.Wrapper<int>;", "public Q? Value;", "Dep::P.Wrapper<int>"),
            ("using Q = Dep::P;", "public Q.Item? Value;", "Dep::P"),
            ("using Dep::P;", "public Item? Value;", "using Dep::P;"),
            ("using static Dep::P.Holder;", "public int Value = Number;", "Dep::P.Holder"),
            ("using Q = System.Collections.Generic.List<Dep::P.Item>;", "public Q? Value;", "<Dep::P.Item>"),
            ("using Q = Sib[];", "public Q? Value;", "Sib[]"),
        ];
        foreach (var shape in shapes)
            foreach (var route in new[] { "in place", "same file", "new file" })
                yield return [shape.Import, shape.Member, shape.Kept, route];
    }

    [TestMethod]
    [DynamicData(nameof(ExternImportCases))]
    public async Task Preview_Preserves_Extern_Qualified_Namespace_Imports(string import, string member, string kept, string route)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var (modified, sourcePath, destinationPath) = await PreviewAliasedImportAsync(workspace, "", import, member, route);

        var model = await RelocationModelAsync(modified, Path.GetFileName(destinationPath), "SampleApp");
        Assert.IsNotNull(model.Compilation.GetTypeByMetadataName("New.Selected"));
        var text = (await model.SyntaxTree.GetRootAsync()).ToFullString();
        StringAssert.Contains(text, kept);
        var errors = await CompileErrorsInAsync(modified, sourcePath, destinationPath);
        Assert.IsEmpty(errors, string.Join("\n", errors) + "\n" + text);
    }

    public static IEnumerable<object[]> KeywordImportCases()
    {
        (string FileImport, string Import, string Member)[] shapes =
        [
            ("using Q = System.Text;\n", "using R = Q::StringBuilder;", "public R? Value;"),
            ("", "using A = nint;", "public A Value;"),
            ("using System.Collections.Generic;\n", "using B = List<dynamic>;", "public B? Value;"),
        ];
        foreach (var shape in shapes)
            foreach (var route in new[] { "same file", "new file" })
                yield return [shape.FileImport, shape.Import, shape.Member, route];
    }

    [TestMethod]
    [DynamicData(nameof(KeywordImportCases))]
    public async Task Preview_Keeps_Namespace_Import_Keywords_And_Alias_Qualifiers(
        string fileImport, string import, string member, string route)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var (modified, sourcePath, destinationPath) =
            await PreviewAliasedImportAsync(workspace, fileImport, import, member, route);
        var errors = await CompileErrorsInAsync(modified, sourcePath, destinationPath);
        Assert.IsEmpty(errors, string.Join("\n", errors));
    }

    private async Task<(Solution Modified, string SourcePath, string DestinationPath)> PreviewAliasedImportAsync(
        IsolatedWorkspaceScope workspace, string fileImport, string import, string member, string route)
    {
        var appProjectPath = workspace.GetPath("SampleApp", "SampleApp.csproj");
        var app = XDocument.Load(appProjectPath);
        app.Descendants("ProjectReference").Single().SetAttributeValue("Aliases", "Dep");
        app.Save(appProjectPath);
        await File.WriteAllTextAsync(workspace.GetPath("SampleApp", "Program.cs"), "System.Console.WriteLine();\n");
        await WriteFixtureFileAsync(workspace, "SampleLib", "Targets.cs",
            "namespace P; public class Wrapper<T> { } public class Item { } public static class Holder { public static int Number = 1; }");
        await WriteFixtureFileAsync(workspace, "SampleApp", "Sib.cs", "namespace Old; public class Sib { }");
        await WriteFixtureFileAsync(workspace, "SampleApp", "AppSource.cs",
            "extern alias Dep;\n" + fileImport + "\nnamespace Old;\n" + import + "\n\npublic class Selected { " + member + " }\n" +
            (route == "same file" ? "public class Retained { }\n" : ""));
        var sourcePath = workspace.GetPath("SampleApp", RelocationFixtureDirectory, "AppSource.cs");
        var destinationPath = route == "new file"
            ? workspace.GetPath("SampleApp", RelocationFixtureDirectory, "Moved.cs")
            : sourcePath;

        var id = await workspace.LoadAsync();
        var preview = await CreateService().PreviewChangeTypeNamespaceAsync(
            id, "Selected", "Old", "New", route == "new file" ? destinationPath : null, CancellationToken.None);
        return (PreviewStore.Retrieve(preview.PreviewToken)!.Value.ModifiedSolution, sourcePath, destinationPath);
    }

    public static IEnumerable<object[]> GlobalAliasCases()
    {
        const string header = "// Consumer header\n#nullable enable\n\n";
        (string Import, string Prefix, string Alias)[] shapes =
        [
            ("extern alias Dep;\nglobal using A = Dep::Old;\n", "", "A"),
            ("global using A = Old;\n", "", "A"),
            ("extern alias Dep;\nglobal using A = Dep::Old;\n", "namespace Consumers;\nusing B = A;\n", "B"),
            ("extern alias Dep;\nglobal using A = Dep::Old;\n", "namespace Consumers;\nusing B = A;\n", "A"),
            ("extern alias Dep;\nglobal using A = Dep::Old;\n", header, "A"),
        ];
        foreach (var shape in shapes)
            foreach (var keepSibling in new[] { false, true })
                yield return [shape.Import, shape.Prefix, shape.Alias, keepSibling];
    }

    [TestMethod]
    [DynamicData(nameof(GlobalAliasCases))]
    public async Task Preview_Preserves_Original_Consumer_Bindings_GlobalAliasQualifiedFromAnotherFile(
        string imports, string prefix, string alias, bool keepSibling)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        if (imports.StartsWith("extern", StringComparison.Ordinal))
        {
            var appProjectPath = workspace.GetPath("SampleApp", "SampleApp.csproj");
            var app = XDocument.Load(appProjectPath);
            app.Descendants("ProjectReference").Single().SetAttributeValue("Aliases", "Dep");
            app.Save(appProjectPath);
            await File.WriteAllTextAsync(workspace.GetPath("SampleApp", "Program.cs"), "System.Console.WriteLine();\n");
        }
        await WriteFixtureFileAsync(workspace, "SampleApp", "Imports.cs", imports);
        var consumer = prefix + "public class Consumer\n{\n    public " + alias + ".Selected? Value;\n" +
            (keepSibling ? "    public " + alias + ".Keep? Control;\n" : "") + "}\n";
        var (modified, _, _, _, _) = await PreviewRelocationAsync(workspace,
            "namespace Old; public class Selected { }" + (keepSibling ? " public class Keep { }" : ""),
            consumer, consumerProject: "SampleApp", relocate: false);

        var model = await RelocationModelAsync(modified, "Consumer.cs", "SampleApp");
        var text = (await model.SyntaxTree.GetTextAsync()).ToString();
        var originalErrors = await CompileErrorsInAsync(WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId), model.SyntaxTree.FilePath);
        Assert.IsEmpty(originalErrors, string.Join("\n", originalErrors));
        var owner = model.Compilation.GetTypeByMetadataName(prefix.StartsWith("namespace", StringComparison.Ordinal) ? "Consumers.Consumer" : "Consumer")!;
        var selected = ((IFieldSymbol)owner.GetMembers("Value").Single()).Type;
        Assert.AreEqual("New", selected.ContainingNamespace.Name, text);
        Assert.AreEqual("SampleLib", selected.ContainingAssembly.Name, text);
        if (keepSibling)
            Assert.AreEqual("Old", ((IFieldSymbol)owner.GetMembers("Control").Single()).Type.ContainingNamespace?.Name, text);
        if (prefix.StartsWith("//", StringComparison.Ordinal))
            StringAssert.StartsWith(text, "// Consumer header\n#nullable enable\n");
        var shared = await RelocationModelAsync(modified, "Imports.cs", "SampleApp");
        var errors = await CompileErrorsInAsync(modified, model.SyntaxTree.FilePath, shared.SyntaxTree.FilePath);
        Assert.IsEmpty(errors, string.Join("\n", errors) + "\n" + text);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "a using alias already takes the name")]
    [DataRow(true, DisplayName = "the consumer is linked into a project without the alias")]
    public async Task Preview_Refuses_When_A_Consumer_Cannot_Declare_The_Extern_Alias(bool linked)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var appProjectPath = workspace.GetPath("SampleApp", "SampleApp.csproj");
        var app = XDocument.Load(appProjectPath);
        app.Descendants("ProjectReference").Single().SetAttributeValue("Aliases", "Dep");
        app.Save(appProjectPath);
        await File.WriteAllTextAsync(workspace.GetPath("SampleApp", "Program.cs"), "System.Console.WriteLine();\n");
        await WriteFixtureFileAsync(workspace, "SampleApp", "Imports.cs", "extern alias Dep;\nglobal using A = Dep::Old;\n");
        var consumer = (linked ? "" : "using Dep = System.Text.StringBuilder;\n") +
            "public class Consumer\n{\n    public A.Selected? Value;\n    public A.Keep? Control;\n}\n";
        var consumerPath = workspace.GetPath("SampleApp", RelocationFixtureDirectory, "Consumer.cs");
        if (linked)
        {
            const string alternate = "SampleAlternate";
            AddProjectToCopiedSolution(workspace.RootPath, alternate, "net10.0");
            var alternatePath = workspace.GetPath(alternate, alternate + ".csproj");
            var project = XDocument.Load(alternatePath);
            project.Root!.Add(new XElement("ItemGroup",
                new XElement("Compile", new XAttribute("Include", "../SampleApp/" + RelocationFixtureDirectory + "/Consumer.cs"),
                    new XAttribute("Link", "Consumer.cs")),
                new XElement("ProjectReference", new XAttribute("Include", "../SampleLib/SampleLib.csproj"))));
            project.Save(alternatePath);
            await File.WriteAllTextAsync(workspace.GetPath(alternate, "Imports.cs"), "global using A = Old;\n");
        }

        await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() => PreviewRelocationAsync(workspace,
            "namespace Old; public class Selected { } public class Keep { }", consumer, consumerProject: "SampleApp", relocate: false));
        Assert.AreEqual(consumer, await File.ReadAllTextAsync(consumerPath));
    }

    [TestMethod]
    [DataRow(false, false, DisplayName = "if/else, same file")]
    [DataRow(true, false, DisplayName = "if/else, new file")]
    [DataRow(false, true, DisplayName = "elif, same file")]
    [DataRow(true, true, DisplayName = "elif, new file")]
    public async Task Preview_Keeps_Conditional_Import_Branches_In_Both_Declarations(bool relocate, bool elif)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        // GUARD is undefined in the workspace, so the first branch is the active one and the
        // branches that follow it sit, disabled, on the selected type.
        const string elifImport = "#elif OTHER\nusing System.Text.RegularExpressions;\n";
        var field = "#if !GUARD\n    public StringBuilder? Builder;\n" +
            (elif ? "#elif OTHER\n    public Regex? Pattern;\n" : "") + "#else\n    public Stopwatch? Watch;\n#endif\n";
        var (modified, _, sourcePath, destinationPath, _) = await PreviewRelocationAsync(workspace,
            "namespace Old;\n\n#if !GUARD\nusing System.Text;\n" + (elif ? elifImport : "") +
            "#else\nusing System.Diagnostics;\n#endif\n" +
            "public class Selected\n{\n" + field + "}\n" +
            "public class Retained\n{\n" + field + "}\n",
            relocate: relocate);

        foreach (var defines in new[] { Array.Empty<string>(), ["GUARD"], ["GUARD", "OTHER"] })
        {
            var compilation = await CompileSampleLibUnderDefinesAsync(modified, defines);
            var errors = compilation.GetDiagnostics()
                .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error &&
                    (diagnostic.Location.SourceTree?.FilePath == sourcePath || diagnostic.Location.SourceTree?.FilePath == destinationPath))
                .ToArray();
            Assert.IsEmpty(errors, string.Join(",", defines) + ": " + string.Join("\n", errors.Select(error => error.ToString())));
        }
    }

    private static void AssertProjectGraph(Solution original, Solution modified)
    {
        foreach (var project in original.Projects)
            CollectionAssert.AreEquivalent(project.ProjectReferences.ToArray(), modified.GetProject(project.Id)!.ProjectReferences.ToArray());
    }

    private static async Task<SemanticModel> RelocationModelAsync(Solution solution, string fileName, string project = "SampleLib")
    {
        var document = solution.Projects.Single(item => item.Name == project).Documents.Single(item => item.Name == fileName);
        return (await document.GetSemanticModelAsync(CancellationToken.None))!;
    }

    private static void AssertTypeBinding(ISymbol? symbol, Compilation compilation, string metadataName)
    {
        var type = symbol as INamedTypeSymbol;
        Assert.IsNotNull(type, $"Expected a binding to {metadataName}.");
        var expected = compilation.GetTypeByMetadataName(metadataName);
        Assert.IsNotNull(expected, $"Expected {metadataName} in the compilation.");
        Assert.IsTrue(SymbolEqualityComparer.Default.Equals(expected, type.OriginalDefinition),
            $"Expected {expected} ({expected.ContainingAssembly.Name}); actual {type} ({type.ContainingAssembly.Name}).");
    }

    private const string RelocationFixtureDirectory = "RelocationKeepFixture";

    private async Task<(Microsoft.CodeAnalysis.Solution Modified, Microsoft.CodeAnalysis.Document? SourceDocument, string SourcePath, string DestinationPath, RoslynMcp.Core.Models.RefactoringPreviewDto Preview)>
        PreviewRelocationAsync(
            IsolatedWorkspaceScope workspace,
            string source,
            string? consumerSource = null,
            string consumerProject = "SampleLib",
            (string Project, string Source)? otherFile = null,
            bool relocate = true,
            string typeName = "Selected",
            string fromNamespace = "Old",
            string toNamespace = "New")
    {
        var fixtureDir = Path.Combine(workspace.GetPath("SampleLib"), RelocationFixtureDirectory);
        Directory.CreateDirectory(fixtureDir);
        var sourcePath = Path.Combine(fixtureDir, "Source.cs");
        var destinationPath = Path.Combine(fixtureDir, "Moved.cs");
        await File.WriteAllTextAsync(sourcePath, source, CancellationToken.None);
        if (consumerSource is not null)
            await WriteFixtureFileAsync(workspace, consumerProject, "Consumer.cs", consumerSource);
        if (otherFile is { } other)
            await WriteFixtureFileAsync(workspace, other.Project, "OtherDeclaration.cs", other.Source);

        var wsId = await workspace.LoadAsync(CancellationToken.None);
        var preview = await CreateService().PreviewChangeTypeNamespaceAsync(
            wsId, typeName, fromNamespace, toNamespace, relocate ? destinationPath : null, CancellationToken.None);

        var retrieved = PreviewStore.Retrieve(preview.PreviewToken);
        Assert.IsNotNull(retrieved, "the preview token must be redeemable immediately after the preview");
        var modified = retrieved.Value.ModifiedSolution;
        var sourceDocument = modified.Projects.SelectMany(p => p.Documents)
            .SingleOrDefault(d => string.Equals(d.FilePath, sourcePath, StringComparison.OrdinalIgnoreCase));
        return (modified, sourceDocument, sourcePath, destinationPath, preview);
    }

    private static async Task WriteFixtureFileAsync(
        IsolatedWorkspaceScope workspace, string project, string fileName, string content)
    {
        var dir = Path.Combine(workspace.GetPath(project), RelocationFixtureDirectory);
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, fileName), content, CancellationToken.None);
    }

    private static async Task<IReadOnlyList<string>> CompileErrorsInAsync(
        Microsoft.CodeAnalysis.Solution solution, params string[] filePaths)
    {
        var errors = new List<string>();
        foreach (var project in solution.Projects.Where(p => p.Name is "SampleLib" or "SampleApp"))
        {
            var compilation = await project.GetCompilationAsync(CancellationToken.None);
            Assert.IsNotNull(compilation);
            foreach (var diagnostic in compilation.GetDiagnostics(CancellationToken.None))
            {
                if (diagnostic.Severity != Microsoft.CodeAnalysis.DiagnosticSeverity.Error) continue;
                var path = diagnostic.Location.SourceTree?.FilePath;
                if (path is not null && filePaths.Any(f => string.Equals(f, path, StringComparison.OrdinalIgnoreCase)))
                    errors.Add(diagnostic.ToString());
            }
        }
        return errors;
    }

    /// <summary>
    /// Regression (relocation-source-delete-preserves-other-members): the old delete predicate
    /// counted only <c>TypeDeclarationSyntax</c> members, so an enum, a delegate, a declaration in
    /// another or nested namespace block, a global-namespace type, an assembly attribute or
    /// <c>#if</c>-disabled text left behind in the source file was deleted with it. Each shape keeps
    /// exactly one extra declaration (<c>Keep</c>); <c>expectedMetadataName</c> is null where the
    /// declaration is disabled text and therefore not part of the compilation.
    /// </summary>
    [TestMethod]
    [DataRow("namespace Old\n{\n    public class Selected { }\n\n    public enum Keep { A }\n}\n", "Old.Keep", "enum Keep",
        DisplayName = "block namespace + enum")]
    [DataRow("namespace Old\n{\n    public class Selected { }\n\n    public delegate void Keep();\n}\n", "Old.Keep", "delegate void Keep",
        DisplayName = "block namespace + delegate")]
    [DataRow("namespace Old;\n\npublic class Selected { }\n\npublic enum Keep { A }\n", "Old.Keep", "enum Keep",
        DisplayName = "file-scoped namespace + enum")]
    [DataRow("namespace Old;\n\npublic class Selected { }\n\npublic delegate void Keep();\n", "Old.Keep", "delegate void Keep",
        DisplayName = "file-scoped namespace + delegate")]
    [DataRow("namespace Old\n{\n    public class Selected { }\n}\n\nnamespace Elsewhere\n{\n    public enum Keep { A }\n}\n", "Elsewhere.Keep", "enum Keep",
        DisplayName = "enum in a sibling namespace block")]
    [DataRow("namespace Old\n{\n    public class Selected { }\n\n    namespace Inner\n    {\n        public enum Keep { A }\n    }\n}\n", "Old.Inner.Keep", "enum Keep",
        DisplayName = "enum in a nested namespace")]
    [DataRow("namespace Old\n{\n    public class Selected { }\n}\n\npublic enum Keep { A }\n", "Keep", "enum Keep",
        DisplayName = "enum in the global namespace")]
    [DataRow("[assembly: System.Reflection.AssemblyMetadata(\"keep\", \"1\")]\n\nnamespace Old\n{\n    public class Selected { }\n}\n", null, "AssemblyMetadata",
        DisplayName = "assembly attribute")]
    [DataRow("namespace Old\n{\n    public class Selected { }\n\n#if NEVER\n    public enum Keep { A }\n#endif\n}\n", null, "enum Keep",
        DisplayName = "disabled declaration after the selected type")]
    public async Task Preview_Relocation_Keeps_Source_File_When_Other_Declarations_Remain(
        string source, string? expectedMetadataName, string expectedText)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var (modified, sourceDocument, sourcePath, destinationPath, _) = await PreviewRelocationAsync(workspace, source);

        Assert.IsNotNull(sourceDocument, "the source file still declares 'Keep' and must survive the relocation");
        var text = (await sourceDocument.GetTextAsync(CancellationToken.None)).ToString();
        StringAssert.Contains(text, expectedText, $"The retained source file lost its other declaration:\n{text}");
        Assert.IsFalse(text.Contains("Selected", StringComparison.Ordinal), $"The relocated type must leave the source file:\n{text}");

        var errors = await CompileErrorsInAsync(modified, sourcePath, destinationPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{text}");

        var compilation = await sourceDocument.Project.GetCompilationAsync(CancellationToken.None);
        Assert.IsNotNull(compilation);
        Assert.IsNotNull(compilation.GetTypeByMetadataName("New.Selected"), "Selected must arrive in New.");
        Assert.IsNull(compilation.GetTypeByMetadataName("Old.Selected"), "Selected must leave Old.");
        if (expectedMetadataName is not null)
            Assert.IsNotNull(compilation.GetTypeByMetadataName(expectedMetadataName), $"'{expectedMetadataName}' must still exist:\n{text}");
    }

    /// <summary>
    /// A global using applies to the whole project, so it keeps its file when the only type leaves,
    /// and the relocated file does not repeat it.
    /// </summary>
    [TestMethod]
    public async Task Preview_Relocation_Keeps_Source_File_That_Declares_A_Global_Using()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var (modified, sourceDocument, sourcePath, destinationPath, _) = await PreviewRelocationAsync(workspace,
            "global using System.Text;\n\nnamespace Old;\n\npublic class Selected { }\n",
            "public class Consumer { public StringBuilder? Builder; }\n");

        Assert.IsNotNull(sourceDocument, "the global using still applies to other files, so the source file must survive");
        var retained = (await sourceDocument.GetTextAsync(CancellationToken.None)).ToString();
        StringAssert.Contains(retained, "global using System.Text;");
        var moved = (await modified.Projects.SelectMany(p => p.Documents)
            .Single(d => string.Equals(d.FilePath, destinationPath, StringComparison.OrdinalIgnoreCase))
            .GetTextAsync(CancellationToken.None)).ToString();
        Assert.IsFalse(moved.Contains("global using", StringComparison.Ordinal), $"The directive must not be duplicated:\n{moved}");
        var consumerPath = Path.Combine(workspace.GetPath("SampleLib"), RelocationFixtureDirectory, "Consumer.cs");
        var errors = await CompileErrorsInAsync(modified, sourcePath, destinationPath, consumerPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{moved}");
    }

    /// <summary>
    /// Controls for the keep test: when nothing but namespace shells, usings and trivia is left,
    /// the source file is still removed. The second row guards against over-retention: a
    /// <c>#if</c>-disabled region inside the removed type's own body leaves no content behind.
    /// </summary>
    [TestMethod]
    [DataRow("namespace Old\n{\n    public class Selected { }\n}\n", DisplayName = "sole type, block namespace")]
    [DataRow("using System;\n\nnamespace Old;\n\npublic class Selected { }\n", DisplayName = "sole type, file-scoped namespace with a using")]
    [DataRow("namespace Old\n{\n    public class Selected\n    {\n#if NEVER\n        public int Hidden;\n#endif\n    }\n}\n", DisplayName = "sole type with a disabled region inside its body")]
    public async Task Preview_Relocation_Deletes_Source_File_When_Nothing_Remains(string source)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var (modified, sourceDocument, _, destinationPath, _) = await PreviewRelocationAsync(workspace, source);

        Assert.IsNull(sourceDocument, "the source file has no remaining declaration and must be removed");
        var errors = await CompileErrorsInAsync(modified, destinationPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}");
    }

    /// <summary>
    /// Disabled text directly above the selected type is that type's leading trivia, so it travels
    /// with the declaration into the new file (nothing is lost) and nothing remains in the source
    /// file. Pins the placement half of the disabled-declaration shape that the keep test covers
    /// for text after the selected type.
    /// </summary>
    [TestMethod]
    [DataRow("namespace Old\n{\n#if NEVER\n    public enum Keep { A }\n#endif\n    public class Selected { }\n}\n", DisplayName = "block namespace")]
    [DataRow("namespace Old;\n\n#if NEVER\npublic enum Keep { A }\n#endif\npublic class Selected { }\n", DisplayName = "file-scoped namespace")]
    public async Task Preview_Relocation_Moves_Disabled_Text_Above_The_Selected_Type_With_It(string source)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var (modified, sourceDocument, _, destinationPath, _) = await PreviewRelocationAsync(workspace, source);

        Assert.IsNull(sourceDocument, "the disabled text left the source file with the selected type, so nothing remains");
        var destination = modified.Projects.SelectMany(p => p.Documents)
            .Single(d => string.Equals(d.FilePath, destinationPath, StringComparison.OrdinalIgnoreCase));
        var destinationText = (await destination.GetTextAsync(CancellationToken.None)).ToString();
        StringAssert.Contains(destinationText, "enum Keep", $"The disabled declaration must not be lost:\n{destinationText}");
    }

    /// <summary>
    /// The retained source file and the consumer rewrite must agree: while <c>Keep</c> still lives in
    /// <c>Old</c>, a consumer that imports <c>Old</c> keeps <c>using Old;</c> (with the kept-using
    /// warning) so the previewed solution compiles. Counting declarations in OTHER documents and
    /// projects stays with <c>relocation-consumer-using-counts-enum-delegate-members</c>.
    /// </summary>
    [TestMethod]
    [DataRow("namespace Old\n{\n    public class Selected { }\n\n    public enum Keep { A }\n}\n", DisplayName = "enum in the same namespace block")]
    [DataRow("namespace Old\n{\n    public class Selected { }\n}\n\nnamespace Old\n{\n    public delegate void Keep();\n}\n", DisplayName = "delegate in a second block of the same namespace")]
    [DataRow("namespace Old\n{\n    public class Selected { }\n}\n\nnamespace Old\n{\n    public class Keep { }\n}\n", DisplayName = "class in a second block of the same namespace")]
    public async Task Preview_Relocation_Keeps_Old_Using_In_Consumers_While_The_Source_File_Still_Declares_Old_Members(string source)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string consumer =
            "using Old;\n\nnamespace Consumers;\n\npublic sealed class Consumer\n{\n    public Selected? Value { get; set; }\n\n    public Keep? Other { get; set; }\n}\n";

        var (modified, sourceDocument, sourcePath, destinationPath, preview) =
            await PreviewRelocationAsync(workspace, source, consumer);

        Assert.IsNotNull(sourceDocument, "the source file still declares 'Keep' and must survive");
        var consumerPath = Path.Combine(Path.GetDirectoryName(sourcePath)!, "Consumer.cs");
        var consumerDocument = modified.Projects.SelectMany(p => p.Documents)
            .Single(d => string.Equals(d.FilePath, consumerPath, StringComparison.OrdinalIgnoreCase));
        var consumerText = (await consumerDocument.GetTextAsync(CancellationToken.None)).ToString();
        StringAssert.Contains(consumerText, "using Old;", $"The consumer still needs `using Old;` for Keep:\n{consumerText}");
        StringAssert.Contains(consumerText, "using New;", $"The consumer needs `using New;` for Selected:\n{consumerText}");
        Assert.IsNotNull(preview.Warnings);
        Assert.IsTrue(
            preview.Warnings!.Any(w => w.Contains("Kept `using Old;`", StringComparison.Ordinal)),
            $"Expected a kept-using warning naming `Old`. Warnings:\n{string.Join("\n", preview.Warnings)}");

        var errors = await CompileErrorsInAsync(modified, sourcePath, destinationPath, consumerPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}");
    }

    /// <summary>
    /// Regression (relocation-consumer-using-counts-enum-delegate-members): the cross-document count
    /// only recognized <c>TypeDeclarationSyntax</c>, so an enum or delegate left in <c>Old</c> by
    /// ANOTHER file or project was invisible and consumers lost the <c>using Old;</c> they still
    /// need. The source file is deleted by the relocation, so only the cross-document count can see
    /// <c>Keep</c>.
    /// </summary>
    [TestMethod]
    [DataRow("SampleLib", "public enum Keep { A }", DisplayName = "enum in another file of the same project")]
    [DataRow("SampleLib", "public delegate void Keep();", DisplayName = "delegate in another file of the same project")]
    [DataRow("SampleApp", "public enum Keep { A }", DisplayName = "enum in another project")]
    [DataRow("SampleApp", "public delegate void Keep();", DisplayName = "delegate in another project")]
    public async Task Preview_Relocation_Keeps_Old_Using_When_Enum_Or_Delegate_Remains_In_Another_Document(
        string otherProject, string keepDeclaration)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string source = "namespace Old\n{\n    public class Selected { }\n}\n";
        var other = $"namespace Old\n{{\n    {keepDeclaration}\n}}\n";
        // SampleApp references SampleLib, so a consumer there sees both projects' declarations.
        const string consumer =
            "using Old;\n\nnamespace Consumers;\n\npublic sealed class Consumer\n{\n    public Selected? Value { get; set; }\n\n    public Keep? Other { get; set; }\n}\n";
        var consumerProject = otherProject == "SampleApp" ? "SampleApp" : "SampleLib";

        var (modified, _, sourcePath, destinationPath, preview) = await PreviewRelocationAsync(
            workspace, source, consumer, consumerProject, (otherProject, other));

        var consumerPath = Path.Combine(workspace.GetPath(consumerProject), RelocationFixtureDirectory, "Consumer.cs");
        await AssertConsumerKeepsOldAndGainsNewAsync(modified, consumerPath, preview);
        var errors = await CompileErrorsInAsync(modified, sourcePath, destinationPath, consumerPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}");
    }

    /// <summary>
    /// Non-relocating change (no <c>newFilePath</c>): another <c>namespace Old</c> block of the
    /// SOURCE file keeps <c>Old</c> populated, but the source document is excluded from the
    /// cross-document count and only the containing block was inspected, so the consumer lost
    /// <c>using Old;</c>.
    /// </summary>
    [TestMethod]
    [DataRow("public class Keep { }", DisplayName = "class in a second block")]
    [DataRow("public enum Keep { A }", DisplayName = "enum in a second block")]
    [DataRow("public delegate void Keep();", DisplayName = "delegate in a second block")]
    public async Task Preview_InPlace_Namespace_Change_Keeps_Old_Using_When_A_Second_Block_Remains(string keepDeclaration)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var source = $"namespace Old\n{{\n    public class Selected {{ }}\n}}\n\nnamespace Old\n{{\n    {keepDeclaration}\n}}\n";
        const string consumer =
            "using Old;\n\nnamespace Consumers;\n\npublic sealed class Consumer\n{\n    public Selected? Value { get; set; }\n\n    public Keep? Other { get; set; }\n}\n";

        var (modified, _, sourcePath, _, preview) = await PreviewRelocationAsync(
            workspace, source, consumer, relocate: false);

        var consumerPath = Path.Combine(workspace.GetPath("SampleLib"), RelocationFixtureDirectory, "Consumer.cs");
        await AssertConsumerKeepsOldAndGainsNewAsync(modified, consumerPath, preview);
        var errors = await CompileErrorsInAsync(modified, sourcePath, consumerPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}");
    }

    /// <summary>
    /// Regression (relocation-same-file-rewrite-preserves-other-members): the in-place decision
    /// counted only <c>TypeDeclarationSyntax</c> siblings, so a same-block enum, delegate or nested
    /// namespace was renamed along with the whole containing declaration and moved to <c>New</c>.
    /// Only <c>Selected</c> may move; the sibling stays in <c>Old</c> (nested: <c>Old.Inner</c>).
    /// </summary>
    [TestMethod]
    [DataRow("namespace Old\n{\n    public class Selected { }\n\n    public enum Keep { A }\n}\n", "Old.Keep", "enum Keep",
        DisplayName = "block namespace + enum")]
    [DataRow("namespace Old\n{\n    public class Selected { }\n\n    public delegate void Keep();\n}\n", "Old.Keep", "delegate void Keep",
        DisplayName = "block namespace + delegate")]
    [DataRow("namespace Old;\n\npublic class Selected { }\n\npublic enum Keep { A }\n", "Old.Keep", "enum Keep",
        DisplayName = "file-scoped namespace + enum")]
    [DataRow("namespace Old;\n\npublic class Selected { }\n\npublic delegate void Keep();\n", "Old.Keep", "delegate void Keep",
        DisplayName = "file-scoped namespace + delegate")]
    [DataRow("namespace Old\n{\n    public class Selected { }\n\n    namespace Inner\n    {\n        public enum Keep { A }\n    }\n}\n", "Old.Inner.Keep", "enum Keep",
        DisplayName = "block namespace + nested namespace with an enum")]
    [DataRow("namespace Old\n{\n    using System;\n\n    public class Selected { }\n\n    public enum Keep { A }\n}\n", "Old.Keep", "enum Keep",
        DisplayName = "block namespace with a using + enum")]
    public async Task Preview_InPlace_Namespace_Change_Keeps_NonClass_Members_In_Old(
        string source, string keepMetadataName, string expectedText)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var (modified, sourceDocument, sourcePath, _, _) = await PreviewRelocationAsync(workspace, source, relocate: false);

        Assert.IsNotNull(sourceDocument, "an in-place namespace change keeps the source file");
        var text = (await sourceDocument.GetTextAsync(CancellationToken.None)).ToString();
        StringAssert.Contains(text, expectedText, $"The sibling declaration was lost:\n{text}");

        var compilation = await sourceDocument.Project.GetCompilationAsync(CancellationToken.None);
        Assert.IsNotNull(compilation);
        Assert.IsNotNull(compilation.GetTypeByMetadataName("New.Selected"), $"Selected must arrive in New:\n{text}");
        Assert.IsNull(compilation.GetTypeByMetadataName("Old.Selected"), $"Selected must leave Old:\n{text}");
        Assert.IsNotNull(compilation.GetTypeByMetadataName(keepMetadataName),
            $"'{keepMetadataName}' must stay in Old (it was dragged along with the namespace rename):\n{text}");
        Assert.IsNull(compilation.GetTypeByMetadataName(keepMetadataName.Replace("Old", "New", StringComparison.Ordinal)),
            $"The sibling must not appear in New:\n{text}");

        if (source.Contains("using System;", StringComparison.Ordinal))
        {
            // The using sits inside the namespace block, which stays behind with the sibling.
            var namespaceIndex = text.IndexOf("namespace Old", StringComparison.Ordinal);
            var usingIndex = text.IndexOf("using System;", StringComparison.Ordinal);
            var keepIndex = text.IndexOf("enum Keep", StringComparison.Ordinal);
            Assert.IsTrue(namespaceIndex >= 0 && namespaceIndex < usingIndex && usingIndex < keepIndex,
                $"The block-level using must stay with the retained block:\n{text}");
        }

        var errors = await CompileErrorsInAsync(modified, sourcePath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{text}");
    }

    /// <summary>
    /// Controls for the keep test: a sole type still renames its declaration in place, including a
    /// block-level <c>using</c> (namespace usings are not members, so they never force extraction).
    /// </summary>
    [TestMethod]
    [DataRow("namespace Old\n{\n    public class Selected { }\n}\n", DisplayName = "sole type, block namespace")]
    [DataRow("namespace Old;\n\npublic class Selected { }\n", DisplayName = "sole type, file-scoped namespace")]
    [DataRow("namespace Old\n{\n    using System;\n\n    public class Selected { }\n}\n", DisplayName = "sole type, block namespace with a using")]
    public async Task Preview_InPlace_Namespace_Change_Renames_Declaration_When_Type_Is_Sole_Member(string source)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var (modified, sourceDocument, sourcePath, _, _) = await PreviewRelocationAsync(workspace, source, relocate: false);

        Assert.IsNotNull(sourceDocument);
        var text = (await sourceDocument.GetTextAsync(CancellationToken.None)).ToString();
        Assert.IsFalse(text.Contains("namespace Old", StringComparison.Ordinal), $"The declaration must be renamed in place:\n{text}");
        Assert.AreEqual(1, System.Text.RegularExpressions.Regex.Matches(text, "namespace ").Count,
            $"Exactly one namespace declaration must remain:\n{text}");
        var compilation = await sourceDocument.Project.GetCompilationAsync(CancellationToken.None);
        Assert.IsNotNull(compilation);
        Assert.IsNotNull(compilation.GetTypeByMetadataName("New.Selected"));
        Assert.IsNull(compilation.GetTypeByMetadataName("Old.Selected"));
        var errors = await CompileErrorsInAsync(modified, sourcePath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}");
    }

    /// <summary>
    /// A consumer that references only the kept enum must keep compiling: the enum stays in
    /// <c>Old</c>, so the consumer is untouched (it does not reference <c>Selected</c>).
    /// </summary>
    [TestMethod]
    [DataRow("namespace Old\n{\n    public class Selected { }\n\n    public enum Keep { A }\n}\n", DisplayName = "block namespace + enum")]
    [DataRow("namespace Old;\n\npublic class Selected { }\n\npublic enum Keep { A }\n", DisplayName = "file-scoped namespace + enum")]
    public async Task Preview_InPlace_Namespace_Change_Consumer_Referencing_Only_The_Kept_Enum_Still_Compiles(string source)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string consumer =
            "using Old;\n\nnamespace Consumers;\n\npublic sealed class Consumer\n{\n    public Keep? Value { get; set; }\n}\n";

        var (modified, _, sourcePath, _, _) = await PreviewRelocationAsync(workspace, source, consumer, relocate: false);

        var consumerPath = Path.Combine(workspace.GetPath("SampleLib"), RelocationFixtureDirectory, "Consumer.cs");
        var consumerDocument = modified.Projects.SelectMany(p => p.Documents)
            .Single(d => string.Equals(d.FilePath, consumerPath, StringComparison.OrdinalIgnoreCase));
        var consumerText = (await consumerDocument.GetTextAsync(CancellationToken.None)).ToString();
        Assert.IsFalse(consumerText.Contains("using New;", StringComparison.Ordinal),
            $"A consumer that does not reference Selected must not gain `using New;`:\n{consumerText}");
        var errors = await CompileErrorsInAsync(modified, sourcePath, consumerPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}");
    }

    /// <summary>
    /// A consumer that references both the moved type and the kept enum needs both usings.
    /// </summary>
    [TestMethod]
    [DataRow("namespace Old\n{\n    public class Selected { }\n\n    public enum Keep { A }\n}\n", DisplayName = "block namespace + enum")]
    [DataRow("namespace Old;\n\npublic class Selected { }\n\npublic delegate void Keep();\n", DisplayName = "file-scoped namespace + delegate")]
    public async Task Preview_InPlace_Namespace_Change_Consumer_Referencing_Both_Keeps_Old_And_Gains_New(string source)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string consumer =
            "using Old;\n\nnamespace Consumers;\n\npublic sealed class Consumer\n{\n    public Selected? Value { get; set; }\n\n    public Keep? Other { get; set; }\n}\n";

        var (modified, _, sourcePath, _, preview) = await PreviewRelocationAsync(workspace, source, consumer, relocate: false);

        var consumerPath = Path.Combine(workspace.GetPath("SampleLib"), RelocationFixtureDirectory, "Consumer.cs");
        await AssertConsumerKeepsOldAndGainsNewAsync(modified, consumerPath, preview);
        var errors = await CompileErrorsInAsync(modified, sourcePath, consumerPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}");
    }

    private static async Task AssertConsumerKeepsOldAndGainsNewAsync(
        Microsoft.CodeAnalysis.Solution modified, string consumerPath, RoslynMcp.Core.Models.RefactoringPreviewDto preview)
    {
        var consumerDocument = modified.Projects.SelectMany(p => p.Documents)
            .Single(d => string.Equals(d.FilePath, consumerPath, StringComparison.OrdinalIgnoreCase));
        var consumerText = (await consumerDocument.GetTextAsync(CancellationToken.None)).ToString();
        StringAssert.Contains(consumerText, "using Old;", $"The consumer still needs `using Old;` for Keep:\n{consumerText}");
        StringAssert.Contains(consumerText, "using New;", $"The consumer needs `using New;` for Selected:\n{consumerText}");
        Assert.IsNotNull(preview.Warnings);
        Assert.IsTrue(
            preview.Warnings!.Any(w => w.Contains("Kept `using Old;`", StringComparison.Ordinal)),
            $"Expected a kept-using warning naming `Old`. Warnings:\n{string.Join("\n", preview.Warnings)}");
    }

    /// <summary>
    /// Regression (relocation-same-file-nested-destination-namespace): the in-place branch renamed
    /// only the innermost declaration, so relocating <c>Outer.Inner.Worker</c> to <c>Target</c>
    /// produced <c>Outer.Target.Worker</c>. The destination is the FULL namespace; unrelated
    /// members of the enclosing declaration stay, and the consumer binds to the new location.
    /// </summary>
    [TestMethod]
    public async Task Preview_InPlace_Honors_The_Full_Destination_Namespace_When_The_Type_Is_In_A_Nested_Namespace()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string source =
            "namespace Outer\n{\n    public class Unrelated { }\n\n    namespace Inner\n    {\n        public class Worker { }\n    }\n}\n";
        const string consumer =
            "using Outer.Inner;\n\nnamespace Consumers;\n\npublic sealed class Consumer\n{\n    public Worker? Value { get; set; }\n}\n";

        var (modified, sourceDocument, sourcePath, _, _) = await PreviewRelocationAsync(
            workspace, source, consumer, relocate: false, typeName: "Worker", fromNamespace: "Outer.Inner", toNamespace: "Target");
        var consumerPath = Path.Combine(workspace.GetPath("SampleLib"), RelocationFixtureDirectory, "Consumer.cs");

        Assert.IsNotNull(sourceDocument);
        var text = (await sourceDocument.GetTextAsync(CancellationToken.None)).ToString();
        var compilation = await sourceDocument.Project.GetCompilationAsync(CancellationToken.None);
        Assert.IsNotNull(compilation);
        Assert.IsNotNull(compilation.GetTypeByMetadataName("Target.Worker"), $"Worker must arrive in Target:\n{text}");
        Assert.IsNull(compilation.GetTypeByMetadataName("Outer.Target.Worker"), $"The destination must not stay under Outer:\n{text}");
        Assert.IsNull(compilation.GetTypeByMetadataName("Outer.Inner.Worker"), $"Worker must leave Outer.Inner:\n{text}");
        Assert.IsNotNull(compilation.GetTypeByMetadataName("Outer.Unrelated"), $"The unrelated enclosing member must stay:\n{text}");
        var consumerDocument = modified.Projects.SelectMany(p => p.Documents)
            .Single(d => string.Equals(d.FilePath, consumerPath, StringComparison.OrdinalIgnoreCase));
        StringAssert.Contains((await consumerDocument.GetTextAsync(CancellationToken.None)).ToString(), "using Target;");
        var errors = await CompileErrorsInAsync(modified, sourcePath, consumerPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{text}");
    }

    /// <summary>
    /// Regression (relocation-same-file-directive-ownership): the selected declaration was removed
    /// with the conditional directive that opens in its own trivia (stranding the <c>#else</c> /
    /// <c>#endif</c> that close it), and the new block was appended before the EOF trivia, so a
    /// conditional closing at EOF cut across the artificial namespace boundary. The previewed AND
    /// the applied source must parse and compile under both define sets, every retained
    /// declaration must stay under its own condition, and only the selected type moves.
    /// </summary>
    [TestMethod]
    [DataRow(true, false, DisplayName = "file-scoped, conditional wraps the selected type and closes at EOF")]
    [DataRow(true, true, DisplayName = "file-scoped, conditional wraps the selected type, active sibling after it")]
    [DataRow(false, false, DisplayName = "block, conditional wraps the selected type and closes before the brace")]
    [DataRow(false, true, DisplayName = "block, conditional wraps the selected type, active sibling after it")]
    public async Task Preview_SameFile_Keeps_Conditional_Directive_Pairs_Whole_Under_Both_Defines(bool fileScoped, bool tailSibling)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var indent = fileScoped ? "" : "    ";
        var body =
            $"{indent}public class Keep {{ }}\n\n" +
            "#if !ALT\n" +
            $"{indent}public class Selected {{ }}\n" +
            "#else\n" +
            $"{indent}public class AltKeep {{ }}\n" +
            "#endif\n" +
            (tailSibling ? $"{indent}public class Tail {{ }}\n" : "");
        var source = fileScoped ? "namespace Old;\n\n" + body : "namespace Old\n{\n" + body + "}\n";

        var (modified, sourceDocument, sourcePath, _, preview) = await PreviewRelocationAsync(workspace, source, relocate: false);
        Assert.IsNotNull(sourceDocument);
        var previewText = (await sourceDocument.GetTextAsync(CancellationToken.None)).ToString();
        await AssertDirectiveConfigurationsAsync(modified, sourcePath, tailSibling, previewText);

        var applied = await RefactoringService.ApplyRefactoringAsync(preview.PreviewToken, "same_file_directive_pairs", CancellationToken.None);
        Assert.IsTrue(applied.Success, applied.Error);
        await workspace.ReloadAsync();
        var reloaded = WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId);
        var appliedText = await File.ReadAllTextAsync(sourcePath);
        Assert.AreEqual(previewText, appliedText, "the applied file must equal the previewed text");
        await AssertDirectiveConfigurationsAsync(reloaded, sourcePath, tailSibling, appliedText);
    }

    private static async Task AssertDirectiveConfigurationsAsync(
        Microsoft.CodeAnalysis.Solution solution, string sourcePath, bool tailSibling, string text)
    {
        foreach (var defines in new[] { Array.Empty<string>(), new[] { "ALT" } })
        {
            var alt = defines.Length > 0;
            var label = alt ? "ALT defined" : "ALT undefined";
            var compilation = await CompileSampleLibUnderDefinesAsync(solution, defines);
            var errors = compilation.GetDiagnostics(CancellationToken.None)
                .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error &&
                            string.Equals(d.Location.SourceTree?.FilePath, sourcePath, StringComparison.OrdinalIgnoreCase))
                .Select(d => d.ToString()).ToList();
            Assert.AreEqual(0, errors.Count, $"[{label}] The source must parse and compile. Errors:\n{string.Join("\n", errors)}\n{text}");
            Assert.IsNotNull(compilation.GetTypeByMetadataName("Old.Keep"), $"[{label}] Keep must stay in Old:\n{text}");
            Assert.AreEqual(alt, compilation.GetTypeByMetadataName("Old.AltKeep") is not null, $"[{label}] AltKeep must stay under its own condition:\n{text}");
            Assert.AreEqual(!alt, compilation.GetTypeByMetadataName("New.Selected") is not null, $"[{label}] Selected must move to New, under its own condition:\n{text}");
            Assert.IsNull(compilation.GetTypeByMetadataName("Old.Selected"), $"[{label}] Selected must leave Old:\n{text}");
            if (tailSibling)
                Assert.IsNotNull(compilation.GetTypeByMetadataName("Old.Tail"), $"[{label}] The active sibling after the conditional must stay in Old:\n{text}");
        }
    }

    /// <summary>Reparses every SampleLib document from its text with the given extra defines and compiles it.</summary>
    private static async Task<Microsoft.CodeAnalysis.Compilation> CompileSampleLibUnderDefinesAsync(
        Microsoft.CodeAnalysis.Solution solution, string[] defines)
    {
        var project = solution.Projects.Single(p => p.Name == "SampleLib");
        var options = ((Microsoft.CodeAnalysis.CSharp.CSharpParseOptions)project.ParseOptions!)
            .WithPreprocessorSymbols(project.ParseOptions!.PreprocessorSymbolNames.Concat(defines));
        var trees = new List<Microsoft.CodeAnalysis.SyntaxTree>();
        foreach (var document in project.Documents)
        {
            var text = await document.GetTextAsync(CancellationToken.None);
            trees.Add(Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(text, options, document.FilePath ?? document.Name));
        }
        var compilation = await project.GetCompilationAsync(CancellationToken.None);
        Assert.IsNotNull(compilation);
        return compilation.RemoveAllSyntaxTrees().AddSyntaxTrees(trees);
    }

    /// <summary>
    /// Regression (relocation-same-file-preserve-declaration-imports): the sibling-preserving
    /// branch moved only the selected type into a new namespace block; the namespace-scoped
    /// imports (aliases included) stayed behind, so the moved type lost its bindings. The retained
    /// sibling keeps its own binding.
    /// </summary>
    [TestMethod]
    [DataRow("namespace Old\n{\n    using Alias = System.Text.StringBuilder;\n    using System.Globalization;\n\n    public class Keep { public Alias Builder = new Alias(); }\n\n    public class Selected\n    {\n        public Alias Builder = new Alias();\n        public CultureInfo Culture = CultureInfo.InvariantCulture;\n    }\n}\n",
        "Old", DisplayName = "block namespace")]
    [DataRow("namespace Old;\n\nusing Alias = System.Text.StringBuilder;\nusing System.Globalization;\n\npublic class Keep { public Alias Builder = new Alias(); }\n\npublic class Selected\n{\n    public Alias Builder = new Alias();\n    public CultureInfo Culture = CultureInfo.InvariantCulture;\n}\n",
        "Old", DisplayName = "file-scoped namespace")]
    [DataRow("namespace Outer\n{\n    using Alias = System.Text.StringBuilder;\n\n    namespace Inner\n    {\n        using System.Globalization;\n\n        public class Keep { public Alias Builder = new Alias(); }\n\n        public class Selected\n        {\n            public Alias Builder = new Alias();\n            public CultureInfo Culture = CultureInfo.InvariantCulture;\n        }\n    }\n}\n",
        "Outer.Inner", DisplayName = "imports on two nested scopes")]
    public async Task Preview_SameFile_Moved_Type_Keeps_Its_Namespace_Scoped_Imports_And_Siblings_Keep_Theirs(
        string source, string fromNamespace)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var (modified, sourceDocument, sourcePath, _, preview) = await PreviewRelocationAsync(
            workspace, source, relocate: false, fromNamespace: fromNamespace);

        Assert.IsNotNull(sourceDocument);
        var text = (await sourceDocument.GetTextAsync(CancellationToken.None)).ToString();
        var errors = await CompileErrorsInAsync(modified, sourcePath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{text}");
        var compilation = await sourceDocument.Project.GetCompilationAsync(CancellationToken.None);
        Assert.IsNotNull(compilation);
        Assert.IsNotNull(compilation.GetTypeByMetadataName("New.Selected"), $"Selected must arrive in New:\n{text}");
        Assert.IsNotNull(compilation.GetTypeByMetadataName(fromNamespace + ".Keep"), $"Keep must stay:\n{text}");
        Assert.AreEqual(2, System.Text.RegularExpressions.Regex.Matches(text, "Alias =").Count,
            $"The retained block keeps its alias and the moved declaration gets its own:\n{text}");

        var applied = await RefactoringService.ApplyRefactoringAsync(preview.PreviewToken, "same_file_imports", CancellationToken.None);
        Assert.IsTrue(applied.Success, applied.Error);
        await workspace.ReloadAsync();
        var reloaded = WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId);
        Assert.AreEqual(text, await File.ReadAllTextAsync(sourcePath), "the applied file must equal the previewed text");
        var reloadedErrors = await CompileErrorsInAsync(reloaded, sourcePath);
        Assert.AreEqual(0, reloadedErrors.Count, $"The applied solution must compile. Errors:\n{string.Join("\n", reloadedErrors)}");
    }

    /// <summary>
    /// Same mechanism as the sibling branch: renaming the declaration in place changes what a
    /// namespace-scoped import written relative to the old namespace (<c>using Sub;</c> meaning
    /// <c>Old.Sub</c>) binds to.
    /// </summary>
    [TestMethod]
    public async Task Preview_InPlace_Rename_Keeps_Relative_Namespace_Scoped_Imports_Bound()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string source = "namespace Old\n{\n    using Sub;\n\n    public class Selected { public Marker Value = new Marker(); }\n}\n";
        const string other = "namespace Old.Sub\n{\n    public class Marker { }\n}\n";

        var (modified, sourceDocument, sourcePath, _, _) = await PreviewRelocationAsync(
            workspace, source, otherFile: ("SampleLib", other), relocate: false);

        Assert.IsNotNull(sourceDocument);
        var text = (await sourceDocument.GetTextAsync(CancellationToken.None)).ToString();
        var errors = await CompileErrorsInAsync(modified, sourcePath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{text}");
        var compilation = await sourceDocument.Project.GetCompilationAsync(CancellationToken.None);
        Assert.IsNotNull(compilation);
        Assert.IsNotNull(compilation.GetTypeByMetadataName("New.Selected"), text);
    }

    /// <summary>
    /// The same-file paths built the destination name with an unescaped parse, so a keyword
    /// segment produced a missing-identifier namespace; the new-file path already escapes it.
    /// </summary>
    [TestMethod]
    [DataRow("namespace Old\n{\n    public class Selected { }\n}\n", DisplayName = "sole member renamed in place")]
    [DataRow("namespace Old\n{\n    public class Selected { }\n\n    public class Keep { }\n}\n", DisplayName = "extracted next to a sibling")]
    public async Task Preview_SameFile_Escapes_Keyword_Segments_In_The_Destination_Namespace(string source)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var (modified, sourceDocument, sourcePath, _, _) = await PreviewRelocationAsync(
            workspace, source, relocate: false, toNamespace: "Target.class");

        Assert.IsNotNull(sourceDocument);
        var text = (await sourceDocument.GetTextAsync(CancellationToken.None)).ToString();
        StringAssert.Contains(text, "@class", text);
        var errors = await CompileErrorsInAsync(modified, sourcePath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{text}");
        var compilation = await sourceDocument.Project.GetCompilationAsync(CancellationToken.None);
        Assert.IsNotNull(compilation);
        Assert.IsNotNull(compilation.GetTypeByMetadataName("Target.class.Selected"), text);
    }

    [TestMethod]
    public async Task ArgumentRefusals_NamespaceMalformedDestinationIsNamedAndRedacted()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync();
        var error = await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
            CreateService().PreviewChangeTypeNamespaceAsync(workspace.WorkspaceId,
                "Dog", "SampleLib", "Other", "PRIVATE-EXTRACTION-SENTINEL\0.cs", CancellationToken.None));
        Assert.AreEqual("newFilePath", error.ParamName);
        Assert.IsInstanceOfType<ArgumentException>(error.InnerException);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("  ")]
    public async Task ArgumentRefusals_NamespaceDefaultDestinationRemainsValid(string? destination)
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync();
        var preview = await CreateService().PreviewChangeTypeNamespaceAsync(workspace.WorkspaceId,
            "Dog", "SampleLib", "Other", destination, CancellationToken.None);
        Assert.IsNotNull(preview.PreviewToken);
    }

    [TestMethod]
    public async Task ArgumentRefusals_NamespaceWindowsLongDestinationIsNamedAndRedacted()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Inconclusive("Windows path normalization enforces the maximum path length before the project-boundary check.");

        await using var workspace = await CreateIsolatedWorkspaceAsync();
        var error = await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
            CreateService().PreviewChangeTypeNamespaceAsync(workspace.WorkspaceId,
                "Dog", "SampleLib", "Other", new string('x', 32768), CancellationToken.None));
        Assert.AreEqual("newFilePath", error.ParamName);
        Assert.IsInstanceOfType<PathTooLongException>(error.InnerException);
    }

    private static async Task<(string Text, string ConsumerPath)> ReadConsumerAsync(
        IsolatedWorkspaceScope workspace, Microsoft.CodeAnalysis.Solution modified)
    {
        var consumerPath = Path.Combine(workspace.GetPath("SampleLib"), RelocationFixtureDirectory, "Consumer.cs");
        var document = modified.Projects.SelectMany(p => p.Documents)
            .Single(d => string.Equals(d.FilePath, consumerPath, StringComparison.OrdinalIgnoreCase));
        return ((await document.GetTextAsync(CancellationToken.None)).ToString(), consumerPath);
    }

    private static int CountImportLines(string text, string namespaceSpelling) =>
        text.Split('\n').Count(line => line.Trim() == "using " + namespaceSpelling + ";");

    private const string ConsumerOfSelected =
        "\nnamespace Consumers;\n\npublic sealed class Consumer\n{\n    public Selected? Value { get; set; }\n}\n";

    /// <summary>
    /// Regression (relocation-using-semantic-identity): the consumer pass compared the syntax
    /// <c>Name.ToString()</c> of each import with the namespace string, so an escaped or
    /// interior-trivia spelling of the emptied old namespace was never found and stayed behind
    /// as a dangling import.
    /// </summary>
    [TestMethod]
    [DataRow("using @Old.Sub;\n", DisplayName = "escaped first segment")]
    [DataRow("using Old . Sub ;\n", DisplayName = "dotted name with interior trivia")]
    [DataRow("using global::Old.Sub;\n", DisplayName = "global-qualified")]
    public async Task Preview_Removes_Obsolete_Import_Written_In_An_Equivalent_Spelling(string oldImport)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var (modified, _, sourcePath, _, _) = await PreviewRelocationAsync(workspace,
            "namespace Old.Sub\n{\n    public class Selected { }\n}\n", oldImport + ConsumerOfSelected,
            relocate: false, fromNamespace: "Old.Sub");

        var (text, consumerPath) = await ReadConsumerAsync(workspace, modified);
        Assert.AreEqual(1, CountImportLines(text, "New"), text);
        Assert.IsFalse(text.Contains("Sub", StringComparison.Ordinal), $"The obsolete import must be removed:\n{text}");
        var errors = await CompileErrorsInAsync(modified, sourcePath, consumerPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{text}");
    }

    /// <summary>
    /// Regression (relocation-using-semantic-identity): an existing destination import in another
    /// spelling was not recognised, so the preview added a second import of the same namespace.
    /// A duplicate import is only warning CS0105, so the import count is the red check.
    /// </summary>
    [TestMethod]
    [DataRow("New", "using @New;\n", "@New", DisplayName = "escaped destination import")]
    [DataRow("New", "using global::New;\n", "global::New", DisplayName = "global-qualified destination import")]
    [DataRow("Target.Sub", "using Target . Sub ;\n", "Target . Sub ", DisplayName = "destination import with interior trivia")]
    public async Task Preview_Does_Not_Duplicate_A_Destination_Import_Written_In_An_Equivalent_Spelling(
        string destination, string existingImport, string existingSpelling)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var (modified, _, sourcePath, _, _) = await PreviewRelocationAsync(workspace,
            "namespace Old\n{\n    public class Selected { }\n}\n", "using Old;\n" + existingImport + ConsumerOfSelected,
            otherFile: ("SampleLib", "namespace " + destination + "\n{\n    public class Other { }\n}\n"),
            relocate: false, toNamespace: destination);

        var (text, consumerPath) = await ReadConsumerAsync(workspace, modified);
        var imports = CountImportLines(text, existingSpelling) + CountImportLines(text, destination);
        Assert.AreEqual(1, imports, $"The destination must be imported exactly once:\n{text}");
        var errors = await CompileErrorsInAsync(modified, sourcePath, consumerPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{text}");
    }

    /// <summary>
    /// Regression (relocation-using-semantic-identity): an alias import of the destination
    /// (<c>using N = New;</c>) was counted as the destination import, so no plain import was added.
    /// </summary>
    [TestMethod]
    public async Task Preview_Adds_A_Plain_Import_When_The_Destination_Is_Only_Aliased()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var (modified, _, sourcePath, _, _) = await PreviewRelocationAsync(workspace,
            "namespace Old\n{\n    public class Selected { }\n}\n", "using Old;\nusing N = New;\n" + ConsumerOfSelected,
            otherFile: ("SampleLib", "namespace New\n{\n    public class Other { }\n}\n"), relocate: false);

        var (text, consumerPath) = await ReadConsumerAsync(workspace, modified);
        Assert.AreEqual(1, CountImportLines(text, "New"), text);
        StringAssert.Contains(text, "using N = New;");
        var errors = await CompileErrorsInAsync(modified, sourcePath, consumerPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{text}");
    }

    /// <summary>
    /// Regression (relocation-alias-static-imports-of-emptied-namespace): an alias of the emptied
    /// namespace is not a plain import, so the plain import is removed, but the alias was left
    /// pointing at a namespace that no longer exists (CS0246). It now follows the type to the
    /// destination.
    /// </summary>
    [TestMethod]
    public async Task Preview_Removes_The_Plain_Old_Import_And_Retargets_An_Alias_Of_The_Emptied_Namespace()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var (modified, _, sourcePath, _, _) = await PreviewRelocationAsync(workspace,
            "namespace Old\n{\n    public class Selected { }\n}\n", "using A = Old;\nusing Old;\n" + ConsumerOfSelected,
            relocate: false);

        var (text, consumerPath) = await ReadConsumerAsync(workspace, modified);
        Assert.AreEqual(0, CountImportLines(text, "Old"), $"The plain obsolete import must be removed:\n{text}");
        Assert.IsFalse(text.Contains("= Old;", StringComparison.Ordinal), $"The alias must not keep naming Old:\n{text}");
        StringAssert.Contains(text, "using A = New;");
        Assert.AreEqual(1, CountImportLines(text, "New"), text);
        var errors = await CompileErrorsInAsync(modified, sourcePath, consumerPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{text}");
    }

    /// <summary>
    /// Regression (relocation-alias-static-imports-of-emptied-namespace): the alias is retargeted
    /// in a file that never mentions the moved type, and for an alias declared inside a namespace.
    /// </summary>
    [TestMethod]
    [DataRow("using A = Old;\n\nnamespace Consumers;\n\npublic sealed class Consumer { }\n", DisplayName = "compilation-unit alias")]
    [DataRow("namespace Consumers\n{\n    using A = Old;\n\n    public sealed class Consumer { }\n}\n", DisplayName = "namespace-scoped alias")]
    public async Task Preview_Retargets_An_Alias_Of_The_Emptied_Namespace_In_A_File_That_Does_Not_Mention_The_Type(string consumer)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var (modified, _, sourcePath, _, _) = await PreviewRelocationAsync(workspace,
            "namespace Old\n{\n    public class Selected { }\n}\n", consumer, relocate: false);

        var (text, consumerPath) = await ReadConsumerAsync(workspace, modified);
        StringAssert.Contains(text, "using A = New;");
        Assert.IsFalse(text.Contains("= Old;", StringComparison.Ordinal), text);
        var errors = await CompileErrorsInAsync(modified, sourcePath, consumerPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{text}");
    }

    /// <summary>
    /// A child namespace keeps <c>Old</c> alive after its last type leaves, so an alias of it still
    /// binds and must be left alone (guard: passes before and after the fix).
    /// </summary>
    [TestMethod]
    public async Task Preview_Leaves_An_Alias_Of_A_Namespace_That_Still_Exists()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var (modified, _, sourcePath, _, _) = await PreviewRelocationAsync(workspace,
            "namespace Old\n{\n    public class Selected { }\n}\n",
            "using A = Old;\n\nnamespace Consumers;\n\npublic sealed class Consumer { public A.Sub.Keep? Other { get; set; } }\n",
            otherFile: ("SampleLib", "namespace Old.Sub\n{\n    public class Keep { }\n}\n"), relocate: false);

        var (text, consumerPath) = await ReadConsumerAsync(workspace, modified);
        StringAssert.Contains(text, "using A = Old;");
        var errors = await CompileErrorsInAsync(modified, sourcePath, consumerPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{text}");
    }

    /// <summary>
    /// Regression (relocation-using-semantic-identity): the synthesized import parsed the
    /// destination without escaping, so a keyword segment produced a missing identifier.
    /// </summary>
    [TestMethod]
    public async Task Preview_Escapes_Keyword_Segments_In_The_Synthesized_Consumer_Import()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var (modified, _, sourcePath, _, _) = await PreviewRelocationAsync(workspace,
            "namespace Old\n{\n    public class Selected { }\n}\n", "using Old;\n" + ConsumerOfSelected,
            relocate: false, toNamespace: "Target.class");

        var (text, consumerPath) = await ReadConsumerAsync(workspace, modified);
        StringAssert.Contains(text, "using Target.@class;");
        var errors = await CompileErrorsInAsync(modified, sourcePath, consumerPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{text}");
    }

    /// <summary>
    /// Regression (relocation-using-semantic-identity): the source namespace was matched against the
    /// symbol display string, which escapes keywords, so an unescaped caller spelling never matched.
    /// </summary>
    [TestMethod]
    [DataRow("Source.class")]
    [DataRow("Source.@class")]
    public async Task Preview_Finds_The_Type_Whatever_Spelling_The_Source_Namespace_Uses(string fromNamespace)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var (modified, _, sourcePath, _, _) = await PreviewRelocationAsync(workspace,
            "namespace Source.@class\n{\n    public class Selected { }\n}\n", "using Source.@class;\n" + ConsumerOfSelected,
            relocate: false, fromNamespace: fromNamespace);

        var (text, consumerPath) = await ReadConsumerAsync(workspace, modified);
        Assert.AreEqual(1, CountImportLines(text, "New"), text);
        var errors = await CompileErrorsInAsync(modified, sourcePath, consumerPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{text}");
    }

    /// <summary>
    /// Regression (relocation-using-semantic-identity): the same-namespace check compared raw text,
    /// so <c>Old</c> to <c>@Old</c> passed it. It is caller input, so it is an argument refusal.
    /// </summary>
    [TestMethod]
    [DataRow("Old", "Old")]
    [DataRow("Old", "@Old")]
    [DataRow("@Old", "Old")]
    public async Task Preview_Refuses_A_Destination_That_Is_The_Same_Namespace_In_Any_Spelling(string from, string to)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var error = await Assert.ThrowsExactlyAsync<PublicArgumentException>(() => PreviewRelocationAsync(workspace,
            "namespace Old\n{\n    public class Selected { }\n}\n", relocate: false, fromNamespace: from, toNamespace: to));
        Assert.AreEqual("toNamespace", error.ParamName);
    }

    /// <summary>
    /// Regression (relocation-using-semantic-identity): the consumer's own namespace was compared as
    /// raw text, so a consumer declared as <c>namespace @Target.Sub;</c> was not seen as a descendant
    /// of the destination <c>Target</c> and received a redundant import.
    /// </summary>
    [TestMethod]
    [DataRow("namespace @Target.Sub;\n")]
    [DataRow("namespace Target . Sub;\n")]
    public async Task Preview_Leaves_A_Consumer_Alone_When_Its_Declared_Namespace_Is_Under_The_Destination(string declaration)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var (modified, _, sourcePath, _, _) = await PreviewRelocationAsync(workspace,
            "namespace Old\n{\n    public class Selected { }\n}\n",
            "using Old;\n\n" + declaration + "\npublic sealed class Consumer\n{\n    public Selected? Value { get; set; }\n}\n",
            otherFile: ("SampleLib", "namespace Target\n{\n    public class Other { }\n}\n"),
            relocate: false, toNamespace: "Target");

        var (text, consumerPath) = await ReadConsumerAsync(workspace, modified);
        Assert.AreEqual(0, CountImportLines(text, "Target"), $"Ambient resolution already covers the destination:\n{text}");
        var errors = await CompileErrorsInAsync(modified, sourcePath, consumerPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{text}");
    }

    /// <summary>
    /// Regression (relocation-using-semantic-identity): sibling counting split the caller's
    /// spelling into segments and compared them to symbol names, so an escaped segment found no
    /// namespace, no sibling was counted, and an import that is still needed was removed.
    /// </summary>
    [TestMethod]
    public async Task Preview_Counts_A_Sibling_Whatever_Spelling_The_Source_Namespace_Uses()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var (modified, _, sourcePath, _, preview) = await PreviewRelocationAsync(workspace,
            "namespace Source.@class\n{\n    public class Selected { }\n}\n",
            "using Source.@class;\n\nnamespace Consumers;\n\npublic sealed class Consumer\n{\n    public Selected? Value { get; set; }\n\n    public Keep? Other { get; set; }\n}\n",
            otherFile: ("SampleLib", "namespace Source.@class\n{\n    public class Keep { }\n}\n"),
            relocate: false, fromNamespace: "Source.@class");

        var (text, consumerPath) = await ReadConsumerAsync(workspace, modified);
        StringAssert.Contains(text, "using Source.@class;");
        StringAssert.Contains(text, "using New;");
        Assert.IsNotNull(preview.Warnings);
        var errors = await CompileErrorsInAsync(modified, sourcePath, consumerPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{text}");
    }

    private const string SelectedInOld = "namespace Old\n{\n    public class Selected { }\n}\n";

    /// <summary>
    /// Regression (namespace-relocation-consumer-scope-identity): the pass judged every reference
    /// by the FIRST namespace declaration of the consumer file. Here that scope (<c>New.Inner</c>)
    /// already sees <c>New</c>, so no import was added, while <c>using Old;</c> was dropped and the
    /// second scope (<c>Consumers.A</c>) lost its binding.
    /// </summary>
    [TestMethod]
    public async Task Preview_Resolves_Imports_Per_Namespace_Scope_In_A_Multi_Namespace_Consumer()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string consumer =
            "using Old;\n\nnamespace New.Inner\n{\n    public sealed class Y { public Selected? V { get; set; } }\n}\n\n" +
            "namespace Consumers.A\n{\n    public sealed class X { public Selected? V { get; set; } }\n}\n";

        var (modified, _, sourcePath, _, _) = await PreviewRelocationAsync(workspace, SelectedInOld, consumer, relocate: false);

        var (text, consumerPath) = await ReadConsumerAsync(workspace, modified);
        Assert.AreEqual(1, CountImportLines(text, "New"), text);
        Assert.AreEqual(0, CountImportLines(text, "Old"), $"The obsolete import must be removed:\n{text}");
        var errors = await CompileErrorsInAsync(modified, sourcePath, consumerPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{text}");
    }

    /// <summary>
    /// Regression (namespace-relocation-consumer-scope-identity): the pass was gated by the
    /// spelling of an unbound identifier, so a file that binds <c>Selected</c> to an unrelated
    /// type got <c>using New;</c> and an ambiguity (CS0104).
    /// </summary>
    [TestMethod]
    public async Task Preview_Leaves_A_Consumer_Of_An_Unrelated_Same_Named_Type_Alone()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string consumer =
            "using Other;\n\nnamespace Consumers;\n\npublic sealed class Consumer\n{\n    public Selected? Value { get; set; }\n}\n";

        var (modified, _, sourcePath, _, _) = await PreviewRelocationAsync(workspace, SelectedInOld, consumer,
            otherFile: ("SampleLib", "namespace Other\n{\n    public class Selected { }\n}\n"), relocate: false);

        var (text, consumerPath) = await ReadConsumerAsync(workspace, modified);
        Assert.AreEqual(0, CountImportLines(text, "New"), $"An unrelated binding needs no import of the destination:\n{text}");
        StringAssert.Contains(text, "using Other;");
        var errors = await CompileErrorsInAsync(modified, sourcePath, consumerPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{text}");
    }

    /// <summary>
    /// Regression (namespace-relocation-consumer-scope-identity): imports declared inside a
    /// namespace were never read, so a scoped <c>using Old;</c> dangled once Old was emptied.
    /// </summary>
    [TestMethod]
    public async Task Preview_Rewrites_An_Import_Declared_Inside_The_Consumer_Namespace()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string consumer =
            "namespace Consumers\n{\n    using Old;\n\n    public sealed class Consumer { public Selected? Value { get; set; } }\n}\n";

        var (modified, _, sourcePath, _, _) = await PreviewRelocationAsync(workspace, SelectedInOld, consumer, relocate: false);

        var (text, consumerPath) = await ReadConsumerAsync(workspace, modified);
        Assert.AreEqual(0, CountImportLines(text, "Old"), $"The obsolete scoped import must be removed:\n{text}");
        Assert.AreEqual(1, CountImportLines(text, "New"), text);
        var errors = await CompileErrorsInAsync(modified, sourcePath, consumerPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{text}");
    }

    /// <summary>
    /// Regression (namespace-relocation-consumer-scope-identity): a file that imports the emptied
    /// namespace without referencing the moved type was skipped, leaving a dangling import.
    /// </summary>
    [TestMethod]
    public async Task Preview_Removes_A_Dangling_Old_Import_From_A_File_That_Does_Not_Reference_The_Type()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string consumer = "using Old;\n\nnamespace Consumers;\n\npublic sealed class Consumer { }\n";

        var (modified, _, sourcePath, _, _) = await PreviewRelocationAsync(workspace, SelectedInOld, consumer, relocate: false);

        var (text, consumerPath) = await ReadConsumerAsync(workspace, modified);
        Assert.AreEqual(0, CountImportLines(text, "Old"), $"The obsolete import must be removed:\n{text}");
        var errors = await CompileErrorsInAsync(modified, sourcePath, consumerPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{text}");
    }

    /// <summary>
    /// A project-wide <c>global using Old;</c> is a plain import of the emptied namespace: it is
    /// removed (not left dangling) and the consumers that relied on it gain their own import.
    /// </summary>
    [TestMethod]
    public async Task Preview_Handles_A_Global_Using_Of_The_Emptied_Namespace()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var (modified, _, sourcePath, _, _) = await PreviewRelocationAsync(workspace, SelectedInOld, ConsumerOfSelected,
            otherFile: ("SampleLib", "global using Old;\n"), relocate: false);

        var (text, consumerPath) = await ReadConsumerAsync(workspace, modified);
        var globalsPath = Path.Combine(workspace.GetPath("SampleLib"), RelocationFixtureDirectory, "OtherDeclaration.cs");
        var globals = (await modified.Projects.SelectMany(p => p.Documents)
            .Single(d => string.Equals(d.FilePath, globalsPath, StringComparison.OrdinalIgnoreCase))
            .GetTextAsync(CancellationToken.None)).ToString();
        Assert.IsFalse(globals.Contains("Old", StringComparison.Ordinal), $"The dangling global import must be removed:\n{globals}");
        Assert.AreEqual(1, CountImportLines(text, "New"), text);
        var errors = await CompileErrorsInAsync(modified, sourcePath, consumerPath, globalsPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{text}");
    }

    /// <summary>
    /// Regression (namespace-relocation-consumer-scope-identity): a generic moved type is used as a
    /// <c>GenericNameSyntax</c>, which the reference-site detector did not recognise, so the old
    /// import was dropped and no import of the destination was added (CS0246).
    /// </summary>
    [TestMethod]
    [DataRow("public Selected<int>? Value { get; set; }", DisplayName = "generic use only")]
    [DataRow("public Selected<int>? Value { get; set; }\n    public System.Type Open => typeof(Selected<>);", DisplayName = "closed and open generic uses")]
    public async Task Preview_Resolves_Imports_For_A_Generic_Moved_Type(string members)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var consumer = "using Old;\n\nnamespace Consumers;\n\npublic sealed class Consumer\n{\n    " + members + "\n}\n";

        var (modified, _, sourcePath, _, _) = await PreviewRelocationAsync(workspace,
            "namespace Old\n{\n    public class Selected<T> { }\n}\n", consumer, relocate: false);

        var (text, consumerPath) = await ReadConsumerAsync(workspace, modified);
        Assert.AreEqual(0, CountImportLines(text, "Old"), $"The obsolete import must be removed:\n{text}");
        Assert.AreEqual(1, CountImportLines(text, "New"), text);
        var errors = await CompileErrorsInAsync(modified, sourcePath, consumerPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{text}");
    }

    /// <summary>
    /// A name that is ambiguous between two other types has candidate symbols: it is not an
    /// unbound use of the moved type, so no import of the destination is added for it.
    /// </summary>
    [TestMethod]
    public async Task Preview_Does_Not_Treat_An_Ambiguous_Name_As_A_Use_Of_The_Moved_Type()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string consumer =
            "using Other;\nusing Third;\n\nnamespace Consumers;\n\npublic sealed class Consumer\n{\n    public Selected? Value { get; set; }\n}\n";
        await WriteFixtureFileAsync(workspace, "SampleLib", "Third.cs", "namespace Third\n{\n    public class Selected { }\n}\n");

        var (modified, _, _, _, _) = await PreviewRelocationAsync(workspace, SelectedInOld, consumer,
            otherFile: ("SampleLib", "namespace Other\n{\n    public class Selected { }\n}\n"), relocate: false);

        var (text, _) = await ReadConsumerAsync(workspace, modified);
        Assert.AreEqual(0, CountImportLines(text, "New"), $"An ambiguous name is not a use of the moved type:\n{text}");
    }

    /// <summary>
    /// A <c>using New;</c> declared inside the consumer's namespace already binds the reference: no
    /// second import is added at the compilation unit.
    /// </summary>
    [TestMethod]
    public async Task Preview_Adds_No_Import_When_An_Enclosing_Scope_Already_Imports_The_Destination()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string consumer =
            "using Old;\n\nnamespace Consumers\n{\n    using New;\n\n    public sealed class Consumer { public Selected? Value { get; set; } }\n}\n";

        var (modified, _, sourcePath, _, _) = await PreviewRelocationAsync(workspace, SelectedInOld, consumer,
            otherFile: ("SampleLib", "namespace New\n{\n    public class Other { }\n}\n"), relocate: false);

        var (text, consumerPath) = await ReadConsumerAsync(workspace, modified);
        Assert.AreEqual(1, CountImportLines(text, "New"), $"Only the scoped import must remain:\n{text}");
        Assert.AreEqual(0, CountImportLines(text, "Old"), text);
        var errors = await CompileErrorsInAsync(modified, sourcePath, consumerPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{text}");
    }

    /// <summary>
    /// A project-wide <c>global using New;</c> in another file already binds the reference, so the
    /// consumer needs no import of its own (the pass judged only the file's own scopes).
    /// </summary>
    [TestMethod]
    public async Task Preview_Adds_No_Import_When_The_Destination_Is_Imported_Globally_Elsewhere()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string consumer = "using Old;\n" + ConsumerOfSelected;

        var (modified, _, sourcePath, _, _) = await PreviewRelocationAsync(workspace, SelectedInOld, consumer,
            otherFile: ("SampleLib", "global using New;\n"), relocate: false);

        var (text, consumerPath) = await ReadConsumerAsync(workspace, modified);
        Assert.AreEqual(0, CountImportLines(text, "New"), $"The global import already binds the reference:\n{text}");
        var errors = await CompileErrorsInAsync(modified, sourcePath, consumerPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{text}");
    }

    /// <summary>
    /// The enclosing namespace is measured by its FULL nested name: <c>Outer.Old</c> is not the old
    /// namespace (its import is dropped), while <c>Old.Sub</c> is inside it (its import is kept).
    /// </summary>
    [TestMethod]
    [DataRow("namespace Outer\n{\n    namespace Old\n    {\n        public sealed class Consumer { public Selected? Value { get; set; } }\n    }\n}\n", false,
        DisplayName = "Outer.Old is a different namespace")]
    [DataRow("namespace Old\n{\n    namespace Sub\n    {\n        public sealed class Consumer { public Selected? Value { get; set; } }\n    }\n}\n", true,
        DisplayName = "Old.Sub is inside the old namespace")]
    public async Task Preview_Measures_A_Nested_Consumer_Namespace_By_Its_Full_Name(string body, bool keepsOldImport)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var (modified, _, sourcePath, _, _) = await PreviewRelocationAsync(workspace, SelectedInOld, "using Old;\n\n" + body, relocate: false);

        var (text, consumerPath) = await ReadConsumerAsync(workspace, modified);
        Assert.AreEqual(keepsOldImport ? 1 : 0, CountImportLines(text, "Old"), text);
        Assert.AreEqual(1, CountImportLines(text, "New"), text);
        var errors = await CompileErrorsInAsync(modified, sourcePath, consumerPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{text}");
    }

}
