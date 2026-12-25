using Microsoft.CodeAnalysis;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Services;
using static RoslynMcp.Tests.TestInfrastructure.InterfaceExtractionTestContext;

namespace RoslynMcp.Tests;

/// <summary>
/// Interface extraction from a generic source type, or from a type nested in one: the interface declares the enclosing-chain
/// type parameters its contract uses, and every reference to it (base list, retyped usages, constructor parameters, DI
/// registrations) carries the matching type arguments. Every green case compiles the pending solution.
/// </summary>
[TestClass]
public sealed class InterfaceGenericExtractionTests : InterfaceRouteTestBase
{
    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    private const string PlainConsumer = "namespace Consumer; public class Plain { }";

    [TestMethod]
    [DataRow("standalone")]
    [DataRow("cross-project")]
    [DataRow("dependency-inversion")]
    [DataRow("extract-and-wire")]
    public async Task Used_Type_Parameters_Of_The_Enclosing_Chain_Are_Declared_With_Their_Constraints(string route)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        // TKey is used only through TI's constraint, TTag only by name, TUnused by no member.
        const string source = """
            namespace SampleLib;

            public class Outer<TO> where TO : class
            {
                public class Repo<TI, TKey, TTag, TUnused> where TI : class, TKey where TKey : class
                {
                    public TI? Find(TO owner) => null;
                    public void Tag(string tag = nameof(TTag)) { }
                }
            }
            """;
        var sourcePath = await PrepareInterfaceRouteFixtureAsync(workspace, "Repo.cs", source, "Consumer.cs", PlainConsumer);

        var pending = await PreviewAsync(workspace, route, sourcePath, "Repo");

        var contract = await InterfaceAsync(pending, "IRepo");
        CollectionAssert.AreEqual(new[] { "TO", "TI", "TKey", "TTag" }, contract.TypeParameters.Select(p => p.Name).ToArray());
        Assert.IsTrue(contract.TypeParameters[0].HasReferenceTypeConstraint);
        Assert.IsTrue(contract.TypeParameters[1].HasReferenceTypeConstraint);
        Assert.AreEqual("TKey", contract.TypeParameters[1].ConstraintTypes.Single().Name);
        Assert.IsTrue(contract.TypeParameters[2].HasReferenceTypeConstraint);
        var implementation = (await SourceCompilationAsync(pending)).GetTypeByMetadataName("SampleLib.Outer`1+Repo`4")!;
        var implemented = implementation.Interfaces.Single();
        CollectionAssert.AreEqual(new[] { "TO", "TI", "TKey", "TTag" }, implemented.TypeArguments.Select(t => t.Name).ToArray());
    }

    [TestMethod]
    public async Task Replaced_Usages_Carry_The_Written_Type_Arguments()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string source = """
            namespace SampleLib;

            public class Repo<T> where T : class
            {
                public T? Get() => null;
            }
            """;
        const string holder = """
            using SampleLib;
            using R = SampleLib.Repo<string>;

            namespace Consumer;

            public class Holder
            {
                public Repo<string> Plain = new Repo<string>();
                public Repo<string>? Maybe;
                public R Aliased = default!;
                public Repo<Repo<string>> Nested = default!;
                public void Use(SampleLib.Repo</*kept*/ string> parameter) { }
            }
            """;
        var sourcePath = await PrepareHolderFixtureAsync(workspace, source, holder);

        var pending = await PreviewReplacingAsync(workspace, sourcePath, "Repo", null);

        var holderType = (await SourceCompilationAsync(pending)).GetTypeByMetadataName("Consumer.Holder")!;
        string TypeOf(string field) => holderType.GetMembers(field).OfType<IFieldSymbol>().Single().Type.ToDisplayString();
        Assert.AreEqual("SampleLib.IRepo<string>", TypeOf("Plain"));
        Assert.AreEqual("SampleLib.IRepo<string>?", TypeOf("Maybe"));
        Assert.AreEqual("SampleLib.IRepo<string>", TypeOf("Aliased"));
        Assert.AreEqual("SampleLib.IRepo<SampleLib.IRepo<string>>", TypeOf("Nested"));
        var text = await DocumentTextAsync(pending, "SampleLib", "Holder.cs");
        StringAssert.Contains(text, "IRepo</*kept*/ string> parameter");
        StringAssert.Contains(text, "new Repo<string>()");
    }

    [TestMethod]
    public async Task Replaced_Usages_Spell_An_Enclosing_Type_Argument_From_The_Bound_Type()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string source = """
            namespace SampleLib;

            public class Outer<T>
            {
                public class Inner
                {
                    public T? Value() => default;
                }
            }
            """;
        var sourcePath = await PrepareHolderFixtureAsync(workspace, source,
            "namespace Consumer; public class Holder { public SampleLib.Outer<int>.Inner Field = default!; }");

        var pending = await PreviewReplacingAsync(workspace, sourcePath, "Inner", null);

        var holder = (await SourceCompilationAsync(pending)).GetTypeByMetadataName("Consumer.Holder")!;
        Assert.AreEqual("SampleLib.IInner<int>", holder.GetMembers("Field").OfType<IFieldSymbol>().Single().Type.ToDisplayString());
    }

    [TestMethod]
    public async Task A_Non_Generic_Interface_On_A_Generic_Source_Retypes_Constructed_Usages()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var sourcePath = await PrepareHolderFixtureAsync(workspace, CountingSource,
            "namespace Consumer; public class Holder { public SampleLib.Repo<int> Field = default!; public int Run() => Field.Count(); }");

        var pending = await PreviewReplacingAsync(workspace, sourcePath, "Repo", ["Count"]);

        var holder = (await SourceCompilationAsync(pending)).GetTypeByMetadataName("Consumer.Holder")!;
        Assert.AreEqual("SampleLib.IRepo", holder.GetMembers("Field").OfType<IFieldSymbol>().Single().Type.ToDisplayString());
    }

    [TestMethod]
    public async Task A_Call_To_An_Unextracted_Member_Refuses_The_Replacement()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var sourcePath = await PrepareHolderFixtureAsync(workspace, CountingSource,
            "namespace Consumer; public class Holder { public SampleLib.Repo<int> Field = default!; public void Run() => Field.Clear(); }");

        var refusal = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() =>
            PreviewReplacingAsync(workspace, sourcePath, "Repo", ["Count"]));

        StringAssert.Contains(refusal.Message, "CS1061");
    }

    [TestMethod]
    public async Task Dependency_Inversion_Passes_Type_Arguments_And_Keeps_Nullability()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string source = "namespace SampleLib; public class Repo<T> { public T? Get() => default; }";
        var sourcePath = await PrepareInterfaceRouteFixtureAsync(workspace, "Repo.cs", source, "User.cs",
            "#nullable enable\nusing SampleLib;\nnamespace Consumer; public class User { public User(Repo<int> numbers, Repo<string>? names) { } }");

        var pending = await PreviewAsync(workspace, "dependency-inversion", sourcePath, "Repo");

        CollectionAssert.AreEqual(new[] { "Contracts.IRepo<int>", "Contracts.IRepo<string>?" }, await ConstructorParametersAsync(pending));
    }

    [TestMethod]
    public async Task Dependency_Inversion_Keeps_A_Nullable_Non_Generic_Parameter_Nullable()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var sourcePath = await PrepareInterfaceRouteFixtureAsync(workspace, "Service.cs",
            "namespace SampleLib; public class Service { public int Read() => 1; }", "User.cs",
            "#nullable enable\nusing SampleLib;\nnamespace Consumer; public class User { public User(Service? service) { } }");

        var pending = await PreviewAsync(workspace, "dependency-inversion", sourcePath, "Service");

        CollectionAssert.AreEqual(new[] { "Contracts.IService?" }, await ConstructorParametersAsync(pending));
    }

    [TestMethod]
    public async Task Extract_And_Wire_Registers_The_Constructed_Interface()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string source = "namespace SampleLib; public class Repo<T> { public T? Get() => default; }";
        var sourcePath = await PrepareInterfaceRouteFixtureAsync(workspace, "Repo.cs", source, "Wiring.cs", PlainConsumer);
        AddDependencyInjectionReferences(workspace, "Consumer");
        await File.WriteAllTextAsync(workspace.GetPath("Consumer", "Wiring.cs"), """
            using Microsoft.Extensions.DependencyInjection;
            using SampleLib;

            namespace Consumer;

            public static class Wiring
            {
                public static void Add(IServiceCollection services) => services.AddScoped<Repo<string?>>();
            }
            """);
        await workspace.ReloadAsync();
        await AssertCompilesAsync(WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId));

        var pending = await PreviewAsync(workspace, "extract-and-wire", sourcePath, "Repo");

        StringAssert.Contains(await DocumentTextAsync(pending, "Consumer", "Wiring.cs"),
            "AddScoped<global::Contracts.IRepo<string?>, Repo<string?>>()");
    }

    [TestMethod]
    [DataRow("standalone")]
    [DataRow("cross-project")]
    [DataRow("dependency-inversion")]
    public async Task Only_An_Interface_Of_The_Generated_Arity_Takes_The_Name(string route)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string source = "namespace SampleLib; public class Repo<T> { public T? Get() => default; }";
        var receiver = route == "standalone" ? "SampleLib" : "Contracts";
        var extra = receiver + "/Existing.cs";
        var sourcePath = await PrepareInterfaceRouteFixtureAsync(workspace, "Repo.cs", source, "Consumer.cs", PlainConsumer,
            extraSources: new Dictionary<string, string>
            {
                [extra] = $"namespace {(receiver == "SampleLib" ? "SampleLib" : "Contracts")}; public interface IRepo {{ }}",
            });

        await PreviewAsync(workspace, route, sourcePath, "Repo");

        await File.WriteAllTextAsync(workspace.GetPath(receiver, "Existing.cs"),
            $"namespace {receiver}; public interface IRepo<TOther> {{ }}");
        await workspace.ReloadAsync();

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => PreviewAsync(workspace, route, sourcePath, "Repo"));

        StringAssert.Contains(refusal.Message, "already exists in project");
    }

    [TestMethod]
    public async Task A_Captured_Generic_Reference_Refuses_The_Preview()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string source = "namespace SampleLib; public class Repo<T> { public T? Get() => default; }";
        var sourcePath = await PrepareInterfaceRouteFixtureAsync(workspace, "Repo.cs", source, "Consumer.cs", PlainConsumer,
            extraSources: new Dictionary<string, string>
            {
                ["SampleLib/Foreign.cs"] = "namespace Foreign; public interface IRepo<T> { }",
                ["SampleLib/Uses.cs"] = "using Foreign; namespace SampleLib; public class Uses { public IRepo<int>? Field; }",
            });

        var refusal = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() =>
            PreviewAsync(workspace, "standalone", sourcePath, "Repo"));

        StringAssert.Contains(refusal.Message, "cannot be re-pinned");
    }

    [TestMethod]
    public async Task A_Type_That_Already_Implements_The_Generic_Contract_Is_A_No_Op()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string source = """
            namespace SampleLib;
            public interface IRepo<T> { T? Get(); }
            public class Repo<T> : IRepo<T> { public T? Get() => default; }
            """;
        var sourcePath = await PrepareInterfaceRouteFixtureAsync(workspace, "Repo.cs", source, "Consumer.cs", PlainConsumer);

        var preview = await InterfaceExtractionService.PreviewExtractInterfaceAsync(
            workspace.WorkspaceId, sourcePath, "Repo", "IRepo", null, false, CancellationToken.None);

        Assert.AreEqual(0, preview.Changes.Count);
        StringAssert.Contains(preview.Warnings!.Single(), "already implements");
    }

    [TestMethod]
    [DataRow("enable", "disable")]
    [DataRow("disable", "enable")]
    public async Task Constraint_Nullability_Survives_A_Receiver_With_Another_Nullable_Context(string source, string receiver)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var annotated = source == "enable";
        var sourceText = annotated
            ? "namespace SampleLib; public class Repo<T, TMaybe> where T : class, System.IComparable<string?> where TMaybe : class? " +
              "{ public T? Get(TMaybe other) => null; public void Use<TItem>() where TItem : class { } }"
            : "namespace SampleLib; public class Repo<T, TMaybe> where T : class, System.IComparable<string> where TMaybe : class " +
              "{ public T Get(TMaybe other) => null; public void Use<TItem>() where TItem : class { } }";
        var sourcePath = await PrepareInterfaceRouteFixtureAsync(workspace, "Repo.cs", sourceText, "Consumer.cs", PlainConsumer,
            projectProperties: new Dictionary<string, IReadOnlyDictionary<string, string>>
            {
                ["SampleLib"] = new Dictionary<string, string> { ["Nullable"] = source },
                ["Contracts"] = new Dictionary<string, string> { ["Nullable"] = receiver },
            });

        var pending = await PreviewAsync(workspace, "cross-project", sourcePath, "Repo");

        var contract = await InterfaceAsync(pending, "IRepo");
        var expected = annotated ? NullableAnnotation.NotAnnotated : NullableAnnotation.None;
        Assert.AreEqual(expected, contract.TypeParameters[0].ReferenceTypeConstraintNullableAnnotation);
        Assert.AreEqual(annotated ? NullableAnnotation.Annotated : NullableAnnotation.None,
            contract.TypeParameters[1].ReferenceTypeConstraintNullableAnnotation);
        Assert.AreEqual(annotated ? NullableAnnotation.Annotated : NullableAnnotation.None,
            ((INamedTypeSymbol)contract.TypeParameters[0].ConstraintTypes.Single()).TypeArguments.Single().NullableAnnotation);
        var method = contract.GetMembers("Use").OfType<IMethodSymbol>().Single();
        Assert.AreEqual(expected, method.TypeParameters.Single().ReferenceTypeConstraintNullableAnnotation);
    }

    [TestMethod]
    public async Task A_Method_Class_Constraint_Keeps_Its_Context_On_A_Non_Generic_Source()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var sourcePath = await PrepareInterfaceRouteFixtureAsync(workspace, "Service.cs",
            "namespace SampleLib; public class Service { public void Use<TItem>() where TItem : class { } }", "Consumer.cs", PlainConsumer,
            projectProperties: new Dictionary<string, IReadOnlyDictionary<string, string>>
            {
                ["SampleLib"] = new Dictionary<string, string> { ["Nullable"] = "enable" },
                ["Contracts"] = new Dictionary<string, string> { ["Nullable"] = "disable" },
            });

        var pending = await PreviewAsync(workspace, "cross-project", sourcePath, "Service");

        var method = (await InterfaceAsync(pending, "IService")).GetMembers("Use").OfType<IMethodSymbol>().Single();
        Assert.AreEqual(NullableAnnotation.NotAnnotated, method.TypeParameters.Single().ReferenceTypeConstraintNullableAnnotation);
    }

    [TestMethod]
    public async Task Touching_Slots_Of_A_Mixed_Context_Member_Each_Keep_Their_Directive()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        // An oblivious return type whose inner and outer `>` touch, beside an annotated parameter.
        const string source = """
            namespace SampleLib;

            public class Service
            {
            #nullable disable
                public System.Collections.Generic.List<System.Collections.Generic.List<string>> Get(
            #nullable enable
                    string name) => new();
            }
            """;
        var sourcePath = await PrepareInterfaceRouteFixtureAsync(workspace, "Service.cs", source, "Consumer.cs", PlainConsumer);

        var pending = await PreviewAsync(workspace, "cross-project", sourcePath, "Service");

        var method = (await InterfaceAsync(pending, "IService")).GetMembers("Get").OfType<IMethodSymbol>().Single();
        Assert.AreEqual(NullableAnnotation.None, method.ReturnType.NullableAnnotation);
        Assert.AreEqual(NullableAnnotation.NotAnnotated, method.Parameters.Single().NullableAnnotation);
    }

    [TestMethod]
    [DataRow("cross-project")]
    [DataRow("dependency-inversion")]
    [DataRow("extract-and-wire")]
    public async Task Class_Constraints_Stay_Oblivious_In_A_Receiver_Without_Nullable_Directives(string route)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string source = "namespace SampleLib { public class Service { public void Register<TService>() where TService : class { } " +
            "public void Track<TItem>() where TItem : class, System.IDisposable { } } }";
        var sourcePath = await PrepareInterfaceRouteFixtureAsync(workspace, "Service.cs", source, "Consumer.cs", PlainConsumer,
            projectProperties: new Dictionary<string, IReadOnlyDictionary<string, string>>
            {
                ["SampleLib"] = new Dictionary<string, string> { ["Nullable"] = "enable" },
                ["Contracts"] = new Dictionary<string, string> { ["Nullable"] = "disable", ["LangVersion"] = "7.3", ["ImplicitUsings"] = "disable" },
            });

        var pending = await PreviewAsync(workspace, route, sourcePath, "Service");

        Assert.IsFalse((await DocumentTextAsync(pending, "Contracts", "IService.cs")).Contains("#nullable", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task A_Nested_Type_Of_A_Generic_Source_Needs_No_Nullable_Directive()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string source = "namespace SampleLib; public class Repo<T> { public class Node { } " +
            "public Node Get() => new(); public System.Collections.Generic.List<Node>? All() => null; }";
        var sourcePath = await PrepareInterfaceRouteFixtureAsync(workspace, "Repo.cs", source, "Consumer.cs", PlainConsumer,
            projectProperties: new Dictionary<string, IReadOnlyDictionary<string, string>>
            {
                ["SampleLib"] = new Dictionary<string, string> { ["Nullable"] = "enable" },
            });

        var pending = await PreviewAsync(workspace, "standalone", sourcePath, "Repo");

        var text = await DocumentTextAsync(pending, "SampleLib", "IRepo.cs");
        Assert.IsFalse(text.Contains("#nullable", StringComparison.Ordinal), text);
    }

    [TestMethod]
    [DataRow("standalone")]
    [DataRow("cross-project")]
    public async Task A_Constraint_Only_Extern_Alias_Is_Declared(string route)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        // The alias belongs to the project reference, which the fixture writes without one.
        await File.WriteAllTextAsync(Path.Combine(workspace.RootPath, "Directory.Build.targets"),
            """<Project><ItemGroup><ProjectReference Update="../Shared/Shared.csproj" Aliases="ext" /></ItemGroup></Project>""");
        const string source =
            "extern alias ext; namespace SampleLib; public class Repo<T> where T : ext::MatrixShared.IThing { public T? Get() => default; }";
        var sourcePath = await PrepareInterfaceRouteFixtureAsync(workspace, "Repo.cs", source, "Consumer.cs", PlainConsumer,
            sharedSource: "namespace MatrixShared; public interface IThing { }");

        var pending = await PreviewAsync(workspace, route, sourcePath, "Repo");

        var text = await DocumentTextAsync(pending, route == "standalone" ? "SampleLib" : "Contracts", "IRepo.cs");
        StringAssert.Contains(text, "extern alias ext;");
    }

    [TestMethod]
    public async Task Constraints_And_Attributes_Of_Another_Partial_Part_Are_Declared()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string source = "namespace SampleLib; public partial class Repo<T> { public T? Get() => default; }";
        var sourcePath = await PrepareInterfaceRouteFixtureAsync(workspace, "Repo.cs", source, "Consumer.cs", PlainConsumer,
            extraSources: new Dictionary<string, string>
            {
                ["SampleLib/Repo.Constraints.cs"] = """
                    using System;
                    using System.Diagnostics.CodeAnalysis;

                    namespace SampleLib;

                    public partial class Repo<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] T>
                        where T : class, IDisposable, IComparable<T> { }
                    """,
                ["SampleLib/Repo.Reordered.cs"] =
                    "namespace SampleLib; public partial class Repo<T> where T : class, System.IComparable<T>, System.IDisposable { }",
            });

        var pending = await PreviewAsync(workspace, "cross-project", sourcePath, "Repo");

        var parameter = (await InterfaceAsync(pending, "IRepo")).TypeParameters.Single();
        CollectionAssert.AreEquivalent(new[] { "IDisposable", "IComparable" }, parameter.ConstraintTypes.Select(t => t.Name).ToArray());
        Assert.IsTrue(parameter.HasReferenceTypeConstraint);
        Assert.AreEqual("DynamicallyAccessedMembersAttribute", parameter.GetAttributes().Single().AttributeClass!.Name);
    }

    [TestMethod]
    public async Task A_Generic_Interpolated_Handler_Contract_Binds()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        const string source = """
            using System.Runtime.CompilerServices;

            namespace SampleLib;

            public class Repo<T>
            {
                public T? Get() => default;
                public void Log([InterpolatedStringHandlerArgument("")] ref Handler message) { }

                [InterpolatedStringHandler]
                public struct Handler
                {
                    public Handler(int literalLength, int formattedCount, object repo) { }
                    public void AppendLiteral(string value) { }
                }
            }
            """;
        var sourcePath = await PrepareInterfaceRouteFixtureAsync(workspace, "Repo.cs", source, "Consumer.cs", PlainConsumer);

        var pending = await PreviewAsync(workspace, "standalone", sourcePath, "Repo");

        Assert.AreEqual(1, (await InterfaceAsync(pending, "IRepo")).Arity);
    }

    private const string CountingSource =
        "namespace SampleLib; public class Repo<T> { public int Count() => 0; public void Clear() { } public T? Get() => default; }";

    private static Task<string> PrepareHolderFixtureAsync(IsolatedWorkspaceScope workspace, string source, string holder) =>
        PrepareInterfaceRouteFixtureAsync(workspace, "Repo.cs", source, "Consumer.cs", PlainConsumer,
            extraSources: new Dictionary<string, string> { ["SampleLib/Holder.cs"] = holder });

    private static async Task<Solution> PreviewReplacingAsync(
        IsolatedWorkspaceScope workspace, string sourcePath, string typeName, IReadOnlyList<string>? memberNames)
    {
        var preview = await InterfaceExtractionService.PreviewExtractInterfaceAsync(
            workspace.WorkspaceId, sourcePath, typeName, "I" + typeName, memberNames, replaceUsages: true, CancellationToken.None);
        var pending = await ReparseSerializedDocumentsAsync(PreviewStore.Retrieve(preview.PreviewToken)!.Value.ModifiedSolution);
        await AssertCompilesAsync(pending);
        return pending;
    }

    private static async Task<Solution> PreviewAsync(IsolatedWorkspaceScope workspace, string route, string sourcePath, string typeName)
    {
        var before = WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId);
        var composite = new CompositePreviewStore();
        var preview = await PreviewInterfaceRouteAsync(route, workspace.WorkspaceId, sourcePath, typeName, composite);
        var pending = route == "extract-and-wire"
            ? SerializedCompositePreview(before, composite.Retrieve(preview.PreviewToken, null)!.Value.Mutations)
            : PreviewStore.Retrieve(preview.PreviewToken)!.Value.ModifiedSolution;
        pending = await ReparseSerializedDocumentsAsync(pending);
        await AssertCompilesAsync(pending);
        return pending;
    }

    private static async Task<Compilation> SourceCompilationAsync(Solution pending) =>
        (await pending.Projects.Single(p => p.Name == "SampleLib").GetCompilationAsync())!;

    private static async Task<INamedTypeSymbol> InterfaceAsync(Solution pending, string name)
    {
        var document = pending.Projects.SelectMany(p => p.Documents).Single(d => d.Name == name + ".cs");
        var compilation = (await document.Project.GetCompilationAsync())!;
        return compilation.GetSymbolsWithName(name, SymbolFilter.Type).OfType<INamedTypeSymbol>()
            .Single(type => type.TypeKind == TypeKind.Interface);
    }

    private static async Task<string[]> ConstructorParametersAsync(Solution pending)
    {
        var compilation = (await pending.Projects.Single(p => p.Name == "Consumer").GetCompilationAsync())!;
        return compilation.GetTypeByMetadataName("Consumer.User")!.InstanceConstructors.Single().Parameters
            .Select(parameter => parameter.Type.ToDisplayString()).ToArray();
    }

    private static async Task<string> DocumentTextAsync(Solution pending, string project, string name) =>
        (await pending.Projects.Single(p => p.Name == project).Documents.Single(d => d.Name == name).GetTextAsync()).ToString();
}
