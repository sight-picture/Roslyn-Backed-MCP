using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Contracts;
using RoslynMcp.Roslyn.Helpers;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

using static RoslynMcp.Tests.TestInfrastructure.InterfaceExtractionTestContext;

namespace RoslynMcp.Tests;

/// <summary>
/// Type selection by <c>typeName</c> / <c>sourceType</c> over the MCP wire: a name that matches several
/// declarations is refused, and a qualified name selects exactly one. Previews write nothing, so every test
/// reads one shared fixture.
/// </summary>
[TestClass]
public sealed class TypeDeclarationSelectionTests : IsolatedWorkspaceTestBase
{
    private const string Legacy = "2025-11-25";
    private const string Modern = "2026-07-28";
    private const string Move = "move_type_to_project_preview";
    private const string Extract = "extract_interface_preview";
    private const string CrossProject = "extract_interface_cross_project_preview";
    private const string Invert = "dependency_inversion_preview";
    private const string Wire = "extract_and_wire_interface_preview";
    private const string SplitClass = "split_class_preview";
    private const string SplitService = "split_service_with_di_preview";
    private const string ExtractType = "extract_type_preview";

    private static readonly string[] Tools = [Move, Extract, CrossProject, Invert, Wire, SplitClass, SplitService];

    // The decoy is declared first, so a first-match selection lands on it.
    private static readonly Dictionary<string, string> Sources = new()
    {
        ["Target.cs"] = """
            namespace SampleLib;

            public class Outer
            {
                public class Target
                {
                    public int Echo(int value) => value + 2;
                }
            }

            public class Target
            {
                public int Echo(int value) => value + 1;
            }
            """,
        ["Mover.cs"] = """
            namespace SampleLib;

            public class Mover<T>
            {
                public T Echo(T value) => value;
            }

            public class Mover
            {
                public int Echo(int value) => value + 1;
            }
            """,
        ["Events.cs"] = """
            namespace SampleLib;

            public struct @event
            {
                public int Raise(int value) => value + 1;
            }
            """,
        ["NestedFirst.cs"] = """
            namespace SampleLib;

            public class Holder
            {
                public class Cargo { }
            }

            public class Cargo { }
            """,
        ["NestedOnly.cs"] = """
            namespace SampleLib;

            public class LeftBay
            {
                public class Crate { }
            }

            public class RightBay
            {
                public class Crate { }
            }
            """,
        ["Registration.cs"] = """
            using Microsoft.Extensions.DependencyInjection;

            namespace SampleLib;

            public static class Registration
            {
                public static void Register(IServiceCollection services)
                {
                    services.AddSingleton<Target>();
                    services.AddSingleton<Outer.Target>();
                }
            }
            """,
    };

    private static IsolatedWorkspaceScope _fixture = null!;

    [ClassInitialize]
    public static async Task ClassInit(TestContext _)
    {
        InitializeServices();
        _fixture = CreateIsolatedWorkspaceCopy();
        AddProjectToCopiedSolution(_fixture.RootPath, "Contracts", "net10.0");
        AddDependencyInjectionReferences(_fixture, "SampleLib");
        foreach (var (name, source) in Sources)
            await File.WriteAllTextAsync(_fixture.GetPath("SampleLib", name), source);
        await RestoreWorkspaceAsync(_fixture);
    }

    [ClassCleanup]
    public static async Task ClassCleanup()
    {
        await _fixture.DisposeAsync();
        DisposeServices();
    }

    public static IEnumerable<object[]> AmbiguousCases() =>
        from tool in Tools
        from protocol in new[] { Legacy, Modern }
        select new object[] { tool, protocol };

    public static IEnumerable<object[]> ToolCases() => Tools.Select(tool => new object[] { tool });

    [TestMethod]
    [DynamicData(nameof(AmbiguousCases))]
    public async Task Ambiguous_Name_Is_Refused_Without_A_Token_Or_A_File_Change(string tool, string protocol)
    {
        await using var session = await OpenAsync(protocol);
        var files = Snapshot(_fixture.RootPath);

        var (isError, payload) = await session.CallAsync(tool, tool == Move ? "Mover" : "Target");

        Assert.IsTrue(isError, payload.ToJsonString());
        Assert.AreEqual("InvalidOperation", payload["category"]!.GetValue<string>(), payload.ToJsonString());
        var message = payload["message"]!.GetValue<string>();
        StringAssert.Contains(message, "matches more than one declaration");
        Assert.IsFalse(message.Contains("Target", StringComparison.Ordinal) || message.Contains("Mover", StringComparison.Ordinal), message);
        Assert.IsNull(payload["previewToken"]);
        AssertSnapshot(files);
        Assert.AreEqual(files.Count, Snapshot(_fixture.RootPath).Count);
    }

    [TestMethod]
    [DynamicData(nameof(ToolCases))]
    public async Task Qualified_Name_Selects_That_Declaration(string tool)
    {
        await using var session = await OpenAsync(Modern);

        var pending = await session.PreviewAsync(tool, tool == Move ? "SampleLib.Mover`0" : "SampleLib.Target`0");

        if (tool == Move)
        {
            var remaining = await ClassesAsync(pending, "Mover.cs", "Mover");
            Assert.AreEqual(1, remaining.Single().TypeParameterList?.Parameters.Count);
            return;
        }

        var after = await ClassesAsync(pending, "Target.cs", "Target");
        var before = CSharpSyntaxTree.ParseText(Sources["Target.cs"]).GetRoot().DescendantNodes()
            .OfType<ClassDeclarationSyntax>().Where(type => type.Identifier.ValueText == "Target").ToArray();
        Assert.AreEqual(Normalized(before[0]), Normalized(after[0]), "the nested namesake must not change");
        Assert.AreNotEqual(Normalized(before[1]), Normalized(after[1]), "the named declaration must change");
    }

    [TestMethod]
    [DataRow(CrossProject)]
    [DataRow(Invert)]
    [DataRow(Wire)]
    public async Task Derived_Interface_Name_Follows_The_Selected_Declaration(string tool)
    {
        await using var session = await OpenAsync(Modern);

        var pending = await session.PreviewAsync(tool, "SampleLib.Target", updateDiRegistrations: true);

        var documents = pending.Projects.Single(project => project.Name == "Contracts").Documents;
        Assert.IsTrue(documents.Any(document => document.Name == "ITarget.cs"),
            string.Join(", ", documents.Select(document => document.Name)));
        if (tool == Wire)
        {
            var registration = (await DocumentAsync(pending, "Registration.cs")).ToString();
            StringAssert.Contains(registration, "ITarget, Target>()");
            StringAssert.Contains(registration, "AddSingleton<Outer.Target>()");
        }
    }

    [TestMethod]
    [DataRow("event")]
    [DataRow("SampleLib.@event")]
    public async Task Facade_Constructor_Keeps_The_Declared_Identifier(string typeName)
    {
        await using var session = await OpenAsync(Modern);

        var pending = await session.PreviewAsync(SplitService, typeName, member: "Raise");

        var facade = (await DocumentAsync(pending, "Events.cs")).ToString();
        StringAssert.Contains(facade, "public @event()");
    }

    [TestMethod]
    public async Task Move_Prefers_The_Top_Level_Declaration_Over_A_Nested_Namesake()
    {
        await using var session = await OpenAsync(Modern);

        var pending = await session.PreviewAsync(Move, "Cargo");

        var remaining = await ClassesAsync(pending, "NestedFirst.cs", "Cargo");
        Assert.AreEqual("Holder", ((ClassDeclarationSyntax)remaining.Single().Parent!).Identifier.ValueText);
    }

    [TestMethod]
    [DataRow("Crate")]
    [DataRow("SampleLib.LeftBay.Crate")]
    public async Task Move_Of_Only_Nested_Matches_Keeps_The_Nested_Type_Refusal(string typeName)
    {
        await using var session = await OpenAsync(Modern);

        var (isError, payload) = await session.CallAsync(Move, typeName, "NestedOnly.cs");

        Assert.IsTrue(isError, payload.ToJsonString());
        StringAssert.Contains(payload["message"]!.GetValue<string>(), "Moving a nested type");
    }

    // A token from either Target would be a pick by declaration order; the refusal is a success payload.
    [TestMethod]
    [DataRow(Legacy)]
    [DataRow(Modern)]
    public async Task ExtractType_Issues_No_Token_For_An_Ambiguous_Name(string protocol)
    {
        await using var session = await OpenAsync(protocol);
        var files = Snapshot(_fixture.RootPath);

        var (isError, payload) = await session.CallAsync(ExtractType, "Target");

        AssertAmbiguousGuidance(isError, payload, "Target");
        AssertSnapshot(files);
        Assert.AreEqual(files.Count, Snapshot(_fixture.RootPath).Count);
    }

    [TestMethod]
    [DataRow("SampleLib.Target`0", 1)]
    [DataRow("SampleLib.Outer.Target", 0)]
    public async Task ExtractType_Qualified_Name_Extracts_From_That_Declaration(string typeName, int selected)
    {
        await using var session = await OpenAsync(Modern);

        var pending = await session.PreviewAsync(ExtractType, typeName);

        var after = await ClassesAsync(pending, "Target.cs", "Target");
        var before = CSharpSyntaxTree.ParseText(Sources["Target.cs"]).GetRoot().DescendantNodes()
            .OfType<ClassDeclarationSyntax>().Where(type => type.Identifier.ValueText == "Target").ToArray();
        Assert.AreNotEqual(Normalized(before[selected]), Normalized(after[selected]), "the named declaration must change");
        Assert.AreEqual(Normalized(before[1 - selected]), Normalized(after[1 - selected]), "the namesake must not change");
        var (_, payload) = await session.CallAsync(ExtractType, typeName);
        StringAssert.Contains(payload["description"]!.GetValue<string>(), "from 'Target'");
    }

    // The ambiguity refusal comes last: an input that already failed keeps its failure.
    [TestMethod]
    public async Task ExtractType_Ambiguous_Name_Keeps_An_Earlier_Refusal()
    {
        await using var session = await OpenAsync(Modern);

        var (isError, payload) = await session.CallAsync(ExtractType, "Target", member: "Missing");

        Assert.IsTrue(isError, payload.ToJsonString());
        Assert.AreEqual("InvalidOperation", payload["category"]!.GetValue<string>(), payload.ToJsonString());
        // The message is redacted on the wire; the structured blocker carries the refusal text.
        var blocker = payload["blockingDependencies"]!.AsArray().Single()!;
        Assert.AreEqual("Member 'Missing' not found in type 'Target'.", blocker["reason"]!.GetValue<string>());
    }

    // No declaration was ever picked for a qualified spelling, so nothing is analyzed for an ambiguous one.
    [TestMethod]
    public async Task ExtractType_Ambiguous_Qualified_Name_Is_Refused_Before_Analysis()
    {
        await using var session = await OpenAsync(Modern);

        var (isError, payload) = await session.CallAsync(ExtractType, "SampleLib.Mover", "Mover.cs", "Missing");

        AssertAmbiguousGuidance(isError, payload, "Mover");
    }

    private static void AssertAmbiguousGuidance(bool isError, JsonObject payload, string name)
    {
        Assert.IsFalse(isError, payload.ToJsonString());
        Assert.AreEqual(string.Empty, payload["previewToken"]!.GetValue<string>(), payload.ToJsonString());
        var guidance = payload["guidanceMessage"]!.GetValue<string>();
        StringAssert.Contains(guidance, "matches more than one declaration");
        Assert.IsFalse(guidance.Contains(name, StringComparison.Ordinal), guidance);
    }

    private static string Normalized(SyntaxNode node) => node.NormalizeWhitespace(eol: "\n").ToString();

    private static async Task<Microsoft.CodeAnalysis.Text.SourceText> DocumentAsync(Solution solution, string name) =>
        await solution.Projects.Single(project => project.Name == "SampleLib").Documents
            .Single(document => document.Name == name).GetTextAsync();

    private static async Task<ClassDeclarationSyntax[]> ClassesAsync(Solution solution, string document, string name) =>
        CSharpSyntaxTree.ParseText(await DocumentAsync(solution, document)).GetRoot().DescendantNodes()
            .OfType<ClassDeclarationSyntax>().Where(type => type.Identifier.ValueText == name).ToArray();

    private static async Task<Session> OpenAsync(string protocol)
    {
        var harness = await ProductionParityMcpHarness.CreateAsync("type-selection", protocol,
            services => services.AddSingleton(new SecurityOptions { SanctionedRoots = [_fixture.RootPath] }));
        var loaded = await harness.Client.CallToolAsync("workspace_load",
            new Dictionary<string, object?> { ["path"] = _fixture.SolutionPath, ["autoRestore"] = false },
            cancellationToken: CancellationToken.None);
        var id = JsonNode.Parse(loaded.Content.OfType<TextContentBlock>().Single().Text)!["workspaceId"]!.GetValue<string>();
        return new Session(harness, id);
    }

    private sealed class Session(InMemoryMcpClientServerHarness harness, string workspaceId) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => harness.DisposeAsync();

        public async Task<(bool IsError, JsonObject Payload)> CallAsync(
            string tool, string typeName, string? file = null, string? member = null, bool updateDiRegistrations = false)
        {
            var source = _fixture.GetPath("SampleLib",
                file ?? (member == "Raise" ? "Events.cs" : tool != Move ? "Target.cs"
                    : typeName.Contains("Cargo", StringComparison.Ordinal) ? "NestedFirst.cs" : "Mover.cs"));
            member ??= "Echo";
            var arguments = new Dictionary<string, object?> { ["workspaceId"] = workspaceId };
            arguments[tool is Move or SplitService ? "sourceFilePath" : "filePath"] = source;
            arguments[tool == SplitService ? "sourceType" : "typeName"] = typeName;
            switch (tool)
            {
                case Move:
                    arguments["targetProjectName"] = "Contracts";
                    break;
                case Extract:
                    arguments["interfaceName"] = "ITargetContract";
                    break;
                case CrossProject:
                    arguments["targetProjectName"] = "Contracts";
                    break;
                case Invert:
                    arguments["interfaceProjectName"] = "Contracts";
                    break;
                case Wire:
                    arguments["targetProjectName"] = "Contracts";
                    arguments["updateDiRegistrations"] = updateDiRegistrations;
                    break;
                case SplitClass:
                    arguments["memberNames"] = new[] { member };
                    arguments["newFileName"] = "Target.Split.cs";
                    break;
                case ExtractType:
                    arguments["memberNames"] = new[] { member };
                    arguments["newTypeName"] = "EchoHelper";
                    break;
                default:
                    arguments["partitions"] = new[] { new { typeName = "SplitPartition", memberNames = new[] { member } } };
                    break;
            }

            var result = await harness.Client.CallToolAsync(tool, arguments, cancellationToken: CancellationToken.None);
            var text = result.Content.OfType<TextContentBlock>().Single().Text;
            return (result.IsError == true, JsonNode.Parse(text)!.AsObject());
        }

        /// <summary>The solution the preview would produce.</summary>
        public async Task<Solution> PreviewAsync(
            string tool, string typeName, string? member = null, bool updateDiRegistrations = false)
        {
            var (isError, payload) = await CallAsync(tool, typeName, member: member, updateDiRegistrations: updateDiRegistrations);
            Assert.IsFalse(isError, payload.ToJsonString());
            var token = payload["previewToken"]!.GetValue<string>();
            var services = harness.Server.Services!;
            if (services.GetRequiredService<IPreviewStore>().Retrieve(token) is { } stored)
                return stored.ModifiedSolution;

            var mutations = services.GetRequiredService<ICompositePreviewStore>().Retrieve(token, null)!.Value.Mutations;
            var current = services.GetRequiredService<IWorkspaceManager>().GetCurrentSolution(workspaceId);
            return SerializedCompositePreview(current, mutations);
        }
    }
}

/// <summary>Which declarations a type name names, and when several of them are one type.</summary>
[TestClass]
public sealed class TypeDeclarationSelectorTests
{
    private const string Declarations = """
        namespace Alpha.@event
        {
            class Foo { }
            class Foo<T> { }
            class @class { class Inner { } }
            class Outer { class Foo { } }
            class Outer<T> { class Foo { } }
            class OnlyGeneric<T> { }
        }
        class Foo { }
        """;

    // Each expected entry is the metadata-style identity of one match, in declaration order.
    [TestMethod]
    [DataRow("Foo", "Alpha.event.Foo;Alpha.event.Foo`1;Alpha.event.Outer.Foo;Alpha.event.Outer`1.Foo;Foo")]
    [DataRow("Foo`1", "Alpha.event.Foo`1")]
    [DataRow("Foo`0", "Alpha.event.Foo;Alpha.event.Outer.Foo;Alpha.event.Outer`1.Foo;Foo")]
    [DataRow("OnlyGeneric", "Alpha.event.OnlyGeneric`1")]
    [DataRow("global::Foo", "Foo")]
    [DataRow("Alpha.event.Outer.Foo", "Alpha.event.Outer.Foo;Alpha.event.Outer`1.Foo")]
    [DataRow("Alpha.@event.Outer`1.Foo", "Alpha.event.Outer`1.Foo")]
    [DataRow("Alpha.event.Outer`0.Foo", "Alpha.event.Outer.Foo")]
    [DataRow("Alpha.event.@class.Inner", "Alpha.event.class.Inner")]
    [DataRow("@class", "Alpha.event.class")]
    [DataRow("class", "Alpha.event.class")]
    [DataRow("event.Outer.Foo", "")]
    [DataRow("Alpha.Outer.Foo", "")]
    [DataRow("Alpha`0.event.Foo", "")]
    [DataRow("Foo`", "")]
    [DataRow("Foo`-1", "")]
    [DataRow("Foo<T>", "")]
    [DataRow("Alpha..Foo", "")]
    [DataRow("", "")]
    public void Matching_Selects_By_Name_Arity_And_Full_Qualification(string typeName, string expected)
    {
        var matches = TypeDeclarationSelector.Matching(Types(Declarations), typeName);

        Assert.AreEqual(expected, string.Join(';', matches.Select(match => TypeDeclarationSelector.GetQualifiedTypeNames(match).Identity)));
    }

    [TestMethod]
    [DataRow("namespace N; partial class Foo { int a; } partial class Foo { int b; }")]
    [DataRow("namespace N { partial class Foo { int a; } } namespace N { partial class Foo { int b; } }")]
    public void SingleType_Treats_Partial_Parts_As_One_Type_And_Takes_The_First(string source)
    {
        var selected = TypeDeclarationSelector.SingleType(TypeDeclarationSelector.Matching(Types(source), "Foo"));

        StringAssert.Contains(selected!.ToString(), "int a;");
    }

    private static IEnumerable<TypeDeclarationSyntax> Types(string source) =>
        CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>();
}
