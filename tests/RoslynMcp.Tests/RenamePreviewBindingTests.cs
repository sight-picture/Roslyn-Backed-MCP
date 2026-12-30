using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Services;

namespace RoslynMcp.Tests;

[TestClass]
public sealed class RenamePreviewBindingTests : ChangeSignatureTestBase
{
    private const string InheritedScore =
        "public class Base { public int Score => 100; } public class Target : Base { public int Own => 199; public int Read() => Score + 1; }";

    private const string MergedRead =
        "namespace A { public class Helper { public static int V => 1; } } "
        + "namespace A.Old { public class Helper { public static int V => 2; } } "
        + "namespace A.New { public class Reader { public static int Read() => Helper.V; } }";

    private const string MergedConstraint =
        "namespace A { public class Helper { } } namespace A.Old { public class Helper { } } "
        + "namespace A.New { public class Holder<T> where T : Helper { } }";

    private const string CallerExpression =
        "public static class Target { static int Length(bool value, "
        + "[System.Runtime.CompilerServices.CallerArgumentExpression(\"value\")] string text = null!) => text is null ? 0 : text.Length; "
        + "public static int Make() => Length(true); }";

    /// <summary>
    /// Guards rename_preview against handing out a token for a rename that changes what the program does: it must
    /// refuse, and a rename that keeps behavior must still preview.
    /// </summary>
    [TestMethod]
    // A derived member renamed onto an inherited name takes over the inherited member's readers.
    [DataRow(InheritedScore, "new Target().Score", "Own =>", "Score", true)]
    // A record member renamed onto a positional parameter replaces the synthesized property.
    [DataRow("public record Target(int Value) { public int Other { get; } = 99; }",
        "new Target(19).Value", "Other {", "Value", true)]
    // Renaming the member away makes the record synthesize the positional property that patterns then read.
    [DataRow("public record Target(int Value) { public int Value { get; } = 99; }",
        "new Target(19) is Target(var read) ? read : 0", "Value { get", "Other", true)]
    // A method renamed onto a default interface member starts implementing it, also when the method is virtual.
    [DataRow("public interface IShape { int Get() => 1; } public class Target : IShape { public int Other() => 2; }",
        "((IShape)new Target()).Get()", "Other()", "Get", true)]
    [DataRow("public interface IShape { int Get() => 1; } public class Target : IShape { public virtual int Other() => 2; }",
        "((IShape)new Target()).Get()", "Other()", "Get", true)]
    // A merged namespace rebinds an unqualified name in a body and in a constraint.
    [DataRow(MergedRead, "A.New.Reader.Read()", "Old {", "New", true)]
    [DataRow(MergedConstraint, "typeof(A.New.Holder<>).GetGenericArguments()[0].BaseType!.FullName", "Old {", "New", true)]
    // The renamed parameter is named by a literal the rename engine does not update.
    [DataRow(CallerExpression, "Target.Make()", "value,", "flag", true)]
    // The rename engine qualifies these reads, so behavior is kept.
    [DataRow("public class Target { private int count = 100; public int Read(int value) => count + value; }",
        "new Target().Read(1)", "count =", "value", false)]
    [DataRow(InheritedScore, "new Target().Read()", "Own =>", "Score", false)]
    [DataRow("public record Target(int Value) { public string Show() => ToString(); }",
        "new Target(19).Value", "Value)", "Amount", false)]
    [DataRow("public interface IShape { int Get(); } public class Target : IShape { public int Get() => 2; }",
        "((IShape)new Target()).Get()", "Get();", "Read", false)]
    [DataRow("public class Target { public Target() { } public static int Make() { Target made = new(); return made is null ? 0 : 1; } }",
        "Target.Make()", "Target {", "Renamed", false)]
    [DataRow("public class Target { public Target() { } public static int Make() { Target made = new(); return made is null ? 0 : 1; } }",
        "Target.Make()", "Target() {", "Renamed", false)]
    [DataRow("public class FooAttribute : System.Attribute { } [Foo] public class Target { }",
        "typeof(Target).Name.Length", "FooAttribute :", "Marker", false)]
    [DataRow("public class Target { public int A() => 1; public int B() => A(); }",
        "new Target().B()", "A() =>", "@event", false)]
    [DataRow("namespace Z.B { public class Target { public static int Value => 1; } }",
        "Z.B.Target.Value", "Z.B {", "Y", false)]
    [DataRow("public class Target { public int Read() { var sum = 0; foreach (var x in new[] { 1 }) sum += x; return sum; } }",
        "new Target().Read()", "x in", "item", false)]
    [DataRow("using System.Linq; public class Target { public int Read() => (from x in new[] { 1 } let y = x + 1 select y).Sum(); }",
        "new Target().Read()", "x in", "item", false)]
    [DataRow("public class Target { static string Who([System.Runtime.CompilerServices.CallerMemberName] string name = null!) => name; public string M() => Who() + nameof(M); }",
        "new Target().M().Length > 0", "M() =>", "Renamed", false)]
    [DataRow("namespace A.Old { public class X { public static int V => 1; } } namespace A.New { public class Y { public static int W => 2; } }",
        "A.Old.X.V + A.New.Y.W", "Old {", "New", false)]
    // Compiler-supplied text that spells the renamed name follows the rename.
    [DataRow("public static class Target { public static string Check(int id) => nameof(id) + \".valid\"; }",
        "Target.Check(1).Length > 0", "id)", "key", false)]
    [DataRow("public static class Target { static int Need(bool value, [System.Runtime.CompilerServices.CallerArgumentExpression(\"value\")] string text = null!) => value ? 1 : 0; "
        + "public static int Count() { var items = new[] { 1 }; var sum = 0; for (var i = 0; i < items.Length; i++) sum += Need(i < items.Length); return sum; } }",
        "Target.Count()", "i = 0", "index", false)]
    [DataRow("public class Target { public int A1, A2, A3, A4, A5, A6, A7, A8; public static int Pick(string name) { switch (name) { "
        + "case nameof(A1): return 1; case nameof(A2): return 2; case nameof(A3): return 3; case nameof(A4): return 4; "
        + "case nameof(A5): return 5; case nameof(A6): return 6; case nameof(A7): return 7; case nameof(A8): return 8; default: return 0; } } }",
        "Target.Pick(\"A3\")", "A1,", "Z9", false)]
    public async Task RenamePreview_RefusesOnlyBehaviorChanges(
        string declarations, string expression, string caret, string newName, bool refused)
    {
        await using var workspace = CreateSingleProjectWorkspace();
        var path = workspace.GetPath("SampleLib", "SignatureProof.cs");
        await File.WriteAllTextAsync(path, ProofSource(declarations, expression));
        await workspace.LoadAsync(CancellationToken.None);
        var original = await RunSignatureFixtureAsync(
            Services.WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId), "SampleLib.SignatureProof");

        var preview = await PreviewAsync(workspace.WorkspaceId, path, declarations, caret, newName);

        if (refused)
        {
            AssertRefused(preview);
            return;
        }

        var stored = Services.PreviewStore.Retrieve(preview.PreviewToken);
        Assert.IsNotNull(stored, preview.GuidanceMessage);
        Assert.IsNull(preview.Warnings, string.Join(" ", preview.Warnings ?? []));
        Assert.AreEqual(original, await RunSignatureFixtureAsync(stored.Value.ModifiedSolution, "SampleLib.SignatureProof"));
    }

    /// <summary>Guards the comparison against projects that raise warnings to errors, which still compile to the same code.</summary>
    [TestMethod]
    [DataRow("TreatWarningsAsErrors", "public class Target { private int own; public Target() { own = 1; } public string Name() => nameof(own); }",
        "own;", "count", false)]
    [DataRow("editorconfig", "public class Target { private int own; public Target() { own = 1; } public string Name() => nameof(own); }",
        "own;", "count", false)]
    [DataRow("TreatWarningsAsErrors", "public class Base { public int Score => 100; } public class Target : Base { private int own; public Target() { own = 1; } "
        + "public string Name() => nameof(own); public int Other => 199; }",
        "Other =>", "Score", true)]
    [DataRow("TreatWarningsAsErrors", "public static class Target { public static void Need(bool value, "
        + "[System.Runtime.CompilerServices.CallerArgumentExpression(nameof(value))] string text = null!) { } }",
        "value,", "flag", false)]
    public async Task RenamePreview_ComparesCodeWhenWarningsAreErrors(
        string severity, string declarations, string caret, string newName, bool refused)
    {
        await using var workspace = CreateSingleProjectWorkspace();
        var path = workspace.GetPath("SampleLib", "SignatureProof.cs");
        var reader = refused ? "public static class Reader { public static int Read() => new Target().Score; }" : string.Empty;
        await File.WriteAllTextAsync(path, "namespace SampleLib;\n" + declarations + "\n" + reader);
        if (severity == "editorconfig")
        {
            await File.WriteAllTextAsync(workspace.GetPath("SampleLib", ".editorconfig"),
                "[*.cs]\ndotnet_diagnostic.CS0414.severity = error\n");
        }
        else
        {
            EditLibraryProject(workspace, project => project.Add(new XElement("PropertyGroup",
                new XElement("TreatWarningsAsErrors", "true"))));
        }
        await workspace.LoadAsync(CancellationToken.None);
        if (declarations.Contains("own = 1", StringComparison.Ordinal))
        {
            var compilation = await Services.WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId)
                .Projects.Single().GetCompilationAsync();
            Assert.IsTrue(compilation!.GetDiagnostics().Any(diagnostic =>
                diagnostic.Id == "CS0414" && diagnostic.Severity == DiagnosticSeverity.Error));
        }

        var preview = await PreviewAsync(workspace.WorkspaceId, path, declarations, caret, newName);

        if (refused)
        {
            AssertRefused(preview);
            return;
        }
        Assert.IsNotNull(Services.PreviewStore.Retrieve(preview.PreviewToken), preview.GuidanceMessage);
        Assert.IsNull(preview.Warnings, string.Join(" ", preview.Warnings ?? []));
    }

    /// <summary>Guards rename_preview against a rename that only changes behavior in a dependent project.</summary>
    [TestMethod]
    [DataRow("public class Base { public int Score => 100; } public class Target : Base { public int Own => 199; }",
        "public static class User { public static int Read() => new SampleLib.Target().Score; }", "Own =>", "Score")]
    // The caret is on a private explicit implementation; the dependent's extension loses to the renamed member.
    [DataRow("public interface IShape { System.Collections.Generic.IEnumerator<int> Old(); } "
        + "public class Target : IShape { System.Collections.Generic.IEnumerator<int> IShape.Old() { yield return 1; } }",
        "using System.Collections.Generic; using SampleLib; public static class Extensions { "
        + "public static IEnumerator<int> GetEnumerator(this IShape shape) { yield return 2; } } "
        + "public static class User { public static int Read() { IShape shape = new Target(); var sum = 0; foreach (var value in shape) sum += value; return sum; } }",
        "Old() {", "GetEnumerator")]
    public async Task RenamePreview_RefusesChangesInDependentProjects(
        string declarations, string dependent, string caret, string newName)
    {
        await using var workspace = CreateSolutionWorkspace();
        var path = workspace.GetPath("SampleLib", "SignatureProof.cs");
        await File.WriteAllTextAsync(path, "namespace SampleLib;\n" + declarations);
        await File.WriteAllTextAsync(workspace.GetPath("SampleApp", "Dependent.cs"), dependent);
        await workspace.LoadAsync(CancellationToken.None);

        AssertRefused(await PreviewAsync(workspace.WorkspaceId, path, declarations, caret, newName));
    }

    /// <summary>Guards the composite preview route, which renames without going through rename_preview.</summary>
    [TestMethod]
    public async Task SymbolRefactorPreview_RefusesBehaviorChangingRename()
    {
        await using var workspace = CreateSingleProjectWorkspace();
        var path = workspace.GetPath("SampleLib", "SignatureProof.cs");
        await File.WriteAllTextAsync(path, ProofSource(InheritedScore, "new Target().Score"));
        await workspace.LoadAsync(CancellationToken.None);

        var refusal = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() =>
            new SymbolRefactorService(Services.WorkspaceManager, Services.RefactoringService, Services.EditService,
                new RestructureService(Services.WorkspaceManager, Services.PreviewStore), new CompositePreviewStore(),
                Helpers.ForkStorageFixtureBoundary.ValidateAsync).PreviewAsync(workspace.WorkspaceId,
            [
                new SymbolRefactorOperation("rename", FilePath: path, Line: 2,
                    Column: InheritedScore.IndexOf("Own =>", StringComparison.Ordinal) + 1, NewName: "Score"),
            ], CancellationToken.None));

        StringAssert.Contains(refusal.PublicMessage, "would change what existing code does");
    }

    /// <summary>Guards the parameter rename route of change_signature_preview, which stores its own candidate.</summary>
    [TestMethod]
    public async Task ChangeSignatureRename_RefusesBehaviorChange()
    {
        await using var workspace = CreateSingleProjectWorkspace();
        var path = workspace.GetPath("SampleLib", "SignatureProof.cs");
        await File.WriteAllTextAsync(path, ProofSource(CallerExpression, "Target.Make()"));
        await workspace.LoadAsync(CancellationToken.None);

        var refusal = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() =>
            ChangeSignature.PreviewChangeSignatureAsync(workspace.WorkspaceId,
                SymbolLocator.BySource(path, 2, CallerExpression.IndexOf("Length(bool", StringComparison.Ordinal) + 1),
                new ChangeSignatureRequest("rename", Name: "value", NewName: "flag"), CancellationToken.None));

        StringAssert.Contains(refusal.PublicMessage, "would change what existing code does");
    }

    /// <summary>Guards the disclosure when a record keeps its own member for the renamed positional parameter.</summary>
    [TestMethod]
    public async Task ChangeSignatureRename_DisclosesARecordShapeChange()
    {
        const string declarations = "public record Target(int first) { public int first { get; } = first; }";
        await using var workspace = CreateSingleProjectWorkspace();
        var path = workspace.GetPath("SampleLib", "SignatureProof.cs");
        await File.WriteAllTextAsync(path, "namespace SampleLib;\n" + declarations);
        await workspace.LoadAsync(CancellationToken.None);

        var preview = await ChangeSignature.PreviewChangeSignatureAsync(workspace.WorkspaceId,
            SymbolLocator.BySource(path, 2, declarations.IndexOf("Target", StringComparison.Ordinal) + 1),
            new ChangeSignatureRequest("rename", Name: "first", NewName: "renamed"), CancellationToken.None);

        StringAssert.Contains(string.Join("\n", preview.Warnings ?? []), "changes what existing code does");
    }

    /// <summary>Guards the disclosure, on every rename route, for a project whose method bodies cannot be compared.</summary>
    [TestMethod]
    public async Task RenameRoutes_WarnWhenTheProjectDoesNotCompile()
    {
        const string declarations = "public class Target { public int Own(int value) => value; public Missing Broken() => null!; }";
        await using var workspace = CreateSingleProjectWorkspace();
        var path = workspace.GetPath("SampleLib", "SignatureProof.cs");
        await File.WriteAllTextAsync(path, "namespace SampleLib;\n" + declarations);
        await workspace.LoadAsync(CancellationToken.None);

        var preview = await PreviewAsync(workspace.WorkspaceId, path, declarations, "Own(", "Renamed");
        var parameter = await ChangeSignature.PreviewChangeSignatureAsync(workspace.WorkspaceId,
            SymbolLocator.BySource(path, 2, declarations.IndexOf("Own(", StringComparison.Ordinal) + 1),
            new ChangeSignatureRequest("rename", Name: "value", NewName: "other"), CancellationToken.None);
        var composite = await new SymbolRefactorService(Services.WorkspaceManager, Services.RefactoringService,
            Services.EditService, new RestructureService(Services.WorkspaceManager, Services.PreviewStore),
            new CompositePreviewStore(), Helpers.ForkStorageFixtureBoundary.ValidateAsync).PreviewAsync(
            workspace.WorkspaceId,
            [
                new SymbolRefactorOperation("rename", FilePath: path, Line: 2,
                    Column: declarations.IndexOf("Own(", StringComparison.Ordinal) + 1, NewName: "Renamed"),
            ], CancellationToken.None);

        Assert.IsNotNull(Services.PreviewStore.Retrieve(preview.PreviewToken), preview.GuidanceMessage);
        foreach (var warnings in new[] { preview.Warnings, parameter.Warnings, composite.Warnings })
            StringAssert.Contains(warnings!.Single(), "SampleLib were NOT checked");
    }

    /// <summary>Guards against pairing generated trees by a hint name that spells the renamed type.</summary>
    [TestMethod]
    public async Task RenamePreview_PairsGeneratedSourcesAcrossRenamedHintNames()
    {
        const string declarations = "public class HintedZed { } public class HintedAlpha { }";
        await using var workspace = CreateSingleProjectWorkspace();
        var path = workspace.GetPath("SampleLib", "SignatureProof.cs");
        await File.WriteAllTextAsync(path, "namespace SampleLib;\n" + declarations);
        AddHintNameGenerator(workspace);
        await workspace.LoadAsync(CancellationToken.None);
        var generated = await Services.WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId)
            .Projects.Single().GetSourceGeneratedDocumentsAsync();
        Assert.AreEqual(2, generated.Count(document => document.HintName.StartsWith("Hinted", StringComparison.Ordinal)));

        var preview = await PreviewAsync(workspace.WorkspaceId, path, declarations, "HintedAlpha", "HintedZulu");

        Assert.IsNotNull(Services.PreviewStore.Retrieve(preview.PreviewToken), preview.GuidanceMessage);
        Assert.IsNull(preview.Warnings, string.Join(" ", preview.Warnings ?? []));
    }

    // Declarations sit on line 2. A fixture with its own namespaces uses block form, which a file-scoped one forbids.
    private static string ProofSource(string declarations, string expression)
    {
        var proof = "public static class SignatureProof { public static string Run() => (" + expression + ").ToString()!; }";
        return declarations.StartsWith("namespace ", StringComparison.Ordinal)
            ? "\n" + declarations + "\nnamespace SampleLib { " + proof + " }"
            : "namespace SampleLib;\n" + declarations + "\n" + proof;
    }

    private Task<RefactoringPreviewDto> PreviewAsync(
        string workspaceId, string path, string declarations, string caret, string newName) =>
        Services.RefactoringService.PreviewRenameAsync(
            workspaceId,
            SymbolLocator.BySource(path, 2, declarations.IndexOf(caret, StringComparison.Ordinal) + 1),
            newName,
            CancellationToken.None);

    private static void AssertRefused(RefactoringPreviewDto preview)
    {
        Assert.AreEqual(string.Empty, preview.PreviewToken);
        Assert.AreEqual(0, preview.Changes.Count);
        StringAssert.Contains(preview.GuidanceMessage, "would change what existing code does");
    }

    private static void EditLibraryProject(
        IsolatedWorkspaceTestBase.IsolatedWorkspaceScope workspace, Action<XElement> edit)
    {
        var projectPath = workspace.GetPath("SampleLib", "SampleLib.csproj");
        var project = XDocument.Load(projectPath);
        edit(project.Root!);
        project.Save(projectPath);
    }

    private static void AddHintNameGenerator(IsolatedWorkspaceTestBase.IsolatedWorkspaceScope workspace)
    {
        const string generator = """
            using System.Linq;
            using Microsoft.CodeAnalysis;
            using Microsoft.CodeAnalysis.CSharp.Syntax;

            [Generator]
            public sealed class HintNameGenerator : IIncrementalGenerator
            {
                public void Initialize(IncrementalGeneratorInitializationContext context)
                {
                    var names = context.SyntaxProvider.CreateSyntaxProvider(
                        (node, _) => node is ClassDeclarationSyntax type && type.Identifier.ValueText.StartsWith("Hinted")
                            && !type.Identifier.ValueText.EndsWith("Helper"),
                        (syntax, _) => ((ClassDeclarationSyntax)syntax.Node).Identifier.ValueText);
                    context.RegisterSourceOutput(names, (output, name) => output.AddSource(name + ".g.cs",
                        "namespace SampleLib; public static class " + name + "Helper { public static int Value => 1; }"));
                }
            }
            """;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(assembly => MetadataReference.CreateFromFile(assembly));
        var compilation = CSharpCompilation.Create("HintNameGenerator",
            [CSharpSyntaxTree.ParseText(generator)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using (var stream = File.Create(workspace.GetPath("SampleLib", "HintNameGenerator.dll")))
        {
            var emission = compilation.Emit(stream);
            Assert.IsTrue(emission.Success, string.Join("\n", emission.Diagnostics));
        }
        EditLibraryProject(workspace, project => project.Add(new XElement("ItemGroup",
            new XElement("Analyzer", new XAttribute("Include", "HintNameGenerator.dll")))));
    }
}
