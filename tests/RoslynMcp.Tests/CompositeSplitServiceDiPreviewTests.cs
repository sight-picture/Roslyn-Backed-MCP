using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Services;

namespace RoslynMcp.Tests;

/// <summary>
/// Exercises the <c>split_service_with_di_preview</c> composite preset on
/// <see cref="SymbolRefactorService"/>: the facade keeps its constructor and creates the partitions,
/// and the preview refuses shapes it cannot reproduce.
/// </summary>
[TestClass]
public sealed class CompositeSplitServiceDiPreviewTests : IsolatedWorkspaceTestBase
{
    [ClassInitialize]
    public static void ClassInit(TestContext _)
    {
        InitializeServices();
    }

    [ClassCleanup]
    public static void ClassCleanup()
    {
        DisposeServices();
    }

    // Guards: a transient dependency used by two partitions stays one instance; breaks if each
    // partition resolves its own.
    [TestMethod]
    public async Task Split_Service_With_Di_Preview_Shares_One_Dependency_Instance_Across_Partitions()
    {
        const string source = """
            namespace SampleLib;

            public sealed class Ticket
            {
                private static int _last;
                public int Id { get; } = System.Threading.Interlocked.Increment(ref _last);
            }

            public sealed class TransientService
            {
                private readonly Ticket _ticket;
                public TransientService(Ticket ticket) { _ticket = ticket; }
                public int Alpha() => _ticket.Id;
                public int Beta() => _ticket.Id;
            }
            """;
        await using var workspace = await ApplySplitAsync("TransientService", source);

        await WithSampleLibAsync(workspace, assembly =>
        {
            var service = Construct(assembly.GetType("SampleLib.TransientService", throwOnError: true)!);

            Assert.AreEqual(Invoke(service, "Alpha"), Invoke(service, "Beta"));
        });
    }

    // Guards: callers that construct the service, and its registrations, are left alone; breaks if
    // the facade constructor signature changes or the preview edits a registration file.
    [TestMethod]
    public async Task Split_Service_With_Di_Preview_Leaves_Direct_Callers_And_Registrations_Unchanged()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var serviceFilePath = workspace.GetPath("SampleLib", "FactoryService.cs");
        await File.WriteAllTextAsync(serviceFilePath,
            "namespace SampleLib;\n\npublic class FactoryService\n{\n    private readonly System.Text.StringBuilder _log;\n\n" +
            "    public FactoryService(System.Text.StringBuilder log) { _log = log; }\n\n" +
            "    public int Alpha() => _log.Length;\n\n    public int Beta() => 1;\n}\n");
        var registrationsPath = workspace.GetPath("SampleApp", "FactoryRegistrations.cs");
        await File.WriteAllTextAsync(registrationsPath,
            "using Microsoft.Extensions.DependencyInjection;\nusing SampleLib;\n\npublic static class FactoryRegistrations\n{\n" +
            "    public static void Add(IServiceCollection services) =>\n" +
            "        services.AddTransient<FactoryService>(_ => new FactoryService(new System.Text.StringBuilder()));\n}\n");
        var registrations = await File.ReadAllBytesAsync(registrationsPath);
        AddDependencyInjectionReferences(workspace, "SampleApp");
        await workspace.LoadAsync(CancellationToken.None);

        var (store, preview) = await PreviewSplitAsync(workspace, serviceFilePath, "FactoryService");
        await ApplyMutationsAsync(store, preview.PreviewToken, CancellationToken.None);

        Assert.IsNull(preview.Warnings);
        Assert.IsFalse(preview.Changes.Any(change => change.FilePath.EndsWith("FactoryRegistrations.cs", StringComparison.Ordinal)));
        CollectionAssert.AreEqual(registrations, await File.ReadAllBytesAsync(registrationsPath));
        await AssertProjectCompilesAsync(workspace, "SampleApp", await File.ReadAllTextAsync(serviceFilePath));
    }

    // Guards: the source constructor's guards run in their original order; breaks if copies are
    // reordered or moved behind partition construction.
    [TestMethod]
    public async Task Split_Service_With_Di_Preview_Keeps_The_Constructor_Guard_Order()
    {
        const string source = """
            namespace SampleLib;

            public sealed class GuardedService
            {
                private readonly string _first;
                private readonly string _second;

                public GuardedService(string first, string second)
                {
                    _second = second ?? throw new System.ArgumentNullException(nameof(second));
                    _first = first ?? throw new System.ArgumentNullException(nameof(first));
                }

                public int Alpha() => _first.Length;
                public int Beta() => _second.Length;
            }
            """;
        await using var workspace = await ApplySplitAsync("GuardedService", source);

        await WithSampleLibAsync(workspace, assembly =>
        {
            var constructor = assembly.GetType("SampleLib.GuardedService", throwOnError: true)!.GetConstructors().Single();

            var failure = Assert.ThrowsExactly<TargetInvocationException>(() =>
                constructor.Invoke(new object?[constructor.GetParameters().Length]));
            Assert.AreEqual("second", Assert.IsInstanceOfType<ArgumentNullException>(failure.InnerException).ParamName);
        });
    }

    // Guards: a boxing copy is evaluated once; breaks if facade and partition each convert the
    // parameter and so hold different instances.
    [TestMethod]
    public async Task Split_Service_With_Di_Preview_Converts_A_Constructor_Value_Once()
    {
        const string source = """
            namespace SampleLib;

            public sealed class BoxingService
            {
                private readonly object _token;
                public BoxingService(int token) { _token = token; }
                public object Alpha() => _token;
                public object Kept() => _token;
            }
            """;
        await using var workspace = await ApplySplitAsync("BoxingService", source, "Alpha");

        await WithSampleLibAsync(workspace, assembly =>
        {
            var service = Construct(assembly.GetType("SampleLib.BoxingService", throwOnError: true)!, 7);

            Assert.AreSame(Invoke(service, "Alpha"), Invoke(service, "Kept"));
        });
    }

    // Guards: constructor and type shapes whose split output must compile. ConstDefault and
    // Colliding break if the facade stops keeping the source signature; Struct if a struct without a
    // constructor gets only field initializers (CS8983); Keyword if an assignment drops the `@`.
    [TestMethod]
    [DataRow("ConstDefaultService",
        "public sealed class ConstDefaultService\n{\n    private const int Def = 3;\n    private readonly int _n;\n" +
        "    public ConstDefaultService(int n = Def) { _n = n; }\n    public int Alpha() => _n;\n    public int Beta() => 2;\n}\n")]
    [DataRow("CollidingService",
        "public sealed class CollidingService\n{\n    private readonly string _name;\n" +
        "    public CollidingService(string collidingServiceA) { _name = collidingServiceA; }\n" +
        "    public int Alpha() => 1;\n    public int Beta() => 2;\n    public int Kept() => _name.Length;\n}\n")]
    [DataRow("StructService",
        "public struct StructService\n{\n    public int Alpha() => 1;\n    public int Beta() => 2;\n}\n")]
    [DataRow("KeywordService",
        "public sealed class KeywordService\n{\n    private readonly int @event;\n" +
        "    public KeywordService(int @event) => this.@event = @event;\n" +
        "    public int Alpha() => @event;\n    public int Beta() => @event;\n    public int Kept() => @event;\n}\n")]
    // A dropped field's trivia holds one half of a directive pair that kept code holds the other of.
    [DataRow("RegionFieldService",
        "public sealed class RegionFieldService\n{\n    #region State\n    private readonly string _name;\n    #endregion\n" +
        "    public RegionFieldService(string name) { _name = name; }\n" +
        "    public int Alpha() => _name.Length;\n    public int Beta() => 2;\n}\n")]
    [DataRow("ConditionalCtorService",
        "public sealed class ConditionalCtorService\n{\n#if DEBUG\n" +
        "    public ConditionalCtorService(string name) { _name = name; }\n#endif\n    private readonly string _name;\n" +
        "    public int Alpha() => _name.Length;\n    public int Beta() => 2;\n}\n")]
    // A nested type moves with the field that is its only user.
    [DataRow("NestedInitializedService",
        "public sealed class NestedInitializedService\n{\n    private sealed class Options { }\n" +
        "    private readonly Options _options = new();\n    public int Alpha() => _options.GetHashCode();\n" +
        "    public int Beta() => 2;\n}\n")]
    // A field a copy value names stays on the facade while a partition gets its own copy.
    [DataRow("MovedFieldGuardService",
        "public sealed class MovedFieldGuardService\n{\n    private readonly string _name;\n" +
        "    public MovedFieldGuardService(string name) { _name = name ?? throw new System.ArgumentNullException(nameof(_name)); }\n" +
        "    public int Alpha() => _name.Length;\n    public int Beta() => 2;\n}\n")]
    // A private listed method gets no stub, so being static does not matter.
    [DataRow("PrivateStaticService",
        "public sealed class PrivateStaticService\n{\n    public int Alpha() => 1;\n    private static int Beta() => 2;\n}\n")]
    public async Task Split_Service_With_Di_Preview_Emits_Compiling_Output(string typeName, string declaration)
    {
        await using var workspace = await ApplySplitAsync(typeName, "namespace SampleLib;\n\n" + declaration);

        await AssertSampleLibCompilesAsync(
            workspace, await File.ReadAllTextAsync(workspace.GetPath("SampleLib", typeName + ".cs")));
    }

    // Guards: private members only one partition uses move there with unchanged declarations; breaks
    // if a helper, property, state or nested type stays behind, is rewritten, or is not found.
    [TestMethod]
    [DataRow("ExclusiveService",
        "    private int _calls;\n    private string Prefix { get; } = \"ab\";\n" +
        "    private sealed class Box { public int Value = 3; }\n    private int Helper() => new Box().Value + Prefix.Length;\n" +
        "    public int Alpha() { _calls++; return Helper() + _calls; }\n")]
    [DataRow("RecursiveService",
        "    public int Alpha() => Sum(3);\n    private int Sum(int n) => n == 0 ? 0 : n + Sum(n - 1);\n")]
    [DataRow("MutualService",
        "    public int Alpha() => IsEven(4) ? 6 : 0;\n    private bool IsEven(int n) => n == 0 || IsOdd(n - 1);\n" +
        "    private bool IsOdd(int n) => n != 0 && IsEven(n - 1);\n")]
    public async Task Split_Service_With_Di_Preview_Moves_Exclusive_Members_Unchanged(string typeName, string members)
    {
        var source = $"namespace SampleLib;\n\npublic sealed class {typeName}\n{{\n{members}}}\n";
        await using var workspace = await ApplySplitAsync(typeName, source, "Alpha");

        var original = DeclaredMembers(source, typeName);
        var moved = DeclaredMembers(await File.ReadAllTextAsync(workspace.GetPath("SampleLib", typeName + "A.cs")), typeName + "A");
        Assert.AreEqual(original.Count, moved.Count);
        foreach (var member in moved)
        {
            Assert.IsTrue(original.Any(candidate => SyntaxFactory.AreEquivalent(candidate, member)), member.ToString());
        }

        var facade = DeclaredMembers(await File.ReadAllTextAsync(workspace.GetPath("SampleLib", typeName + ".cs")), typeName);
        Assert.AreEqual(2, facade.Count, "Only the stub and the partition field stay on the facade.");
        await WithSampleLibAsync(workspace, assembly =>
            Assert.AreEqual(6, Invoke(Construct(assembly.GetType("SampleLib." + typeName, throwOnError: true)!), "Alpha")));
    }

    // Guards: a conditional chain inside a moved body keeps both branches; breaks if its directives
    // are stripped, which makes the disabled branch live.
    [TestMethod]
    public async Task Split_Service_With_Di_Preview_Keeps_A_Conditional_Chain_Inside_A_Moved_Body()
    {
        const string source =
            "namespace SampleLib;\n\npublic sealed class ConditionalService\n{\n    public int Alpha()\n    {\n" +
            "#if NEVER\n        return 1;\n#else\n        return 2;\n#endif\n    }\n}\n";
        await using var workspace = await ApplySplitAsync("ConditionalService", source, "Alpha");

        var partition = await File.ReadAllTextAsync(workspace.GetPath("SampleLib", "ConditionalServiceA.cs"));
        CollectionAssert.AreEqual(
            new[] { "#if NEVER", "return 1;", "#else", "return 2;", "#endif" },
            partition.Split('\n').Select(line => line.Trim())
                .Where(line => line.StartsWith('#') || line.StartsWith("return", StringComparison.Ordinal)).ToArray());
    }

    // Guards: ownership follows symbols; breaks if a parameter spelled like a moved field counts as a use.
    [TestMethod]
    public async Task Split_Service_With_Di_Preview_Ignores_A_Parameter_Named_Like_A_Moved_Field()
    {
        const string source = """
            namespace SampleLib;

            public sealed class SpelledService
            {
                private int _count;
                public int Alpha() => ++_count;
                public int Kept(int _count) => _count;
            }
            """;
        await using var workspace = await ApplySplitAsync("SpelledService", source, "Alpha");

        await WithSampleLibAsync(workspace, assembly =>
            Assert.AreEqual(1, Invoke(Construct(assembly.GetType("SampleLib.SpelledService", throwOnError: true)!), "Alpha")));
    }

    // Guards: retained code calls and takes a moved method through the facade's stub; breaks if that
    // is refused or the delegate targets the partition.
    [TestMethod]
    public async Task Split_Service_With_Di_Preview_Keeps_Retained_Uses_Of_A_Moved_Method_On_The_Facade()
    {
        const string source = """
            namespace SampleLib;

            public sealed class CallbackService
            {
                public int Alpha() => 5;
                public System.Func<int> Callback() => Alpha;
                public int Kept() => Alpha() + 1;
            }
            """;
        await using var workspace = await ApplySplitAsync("CallbackService", source, "Alpha");

        await WithSampleLibAsync(workspace, assembly =>
        {
            var service = Construct(assembly.GetType("SampleLib.CallbackService", throwOnError: true)!);

            Assert.AreEqual(6, Invoke(service, "Kept"));
            Assert.AreSame(service, ((Delegate)Invoke(service, "Callback")!).Target);
        });
    }

    // Guards: one row per refusal rule. Breaks if that shape yields a token for code that does not
    // compile or behaves differently.
    [TestMethod]
    [DataRow("Alpha", "'Helper' is used by", "private int Helper() => 1; public int Alpha() => Helper(); public int Kept() => Helper();")]
    [DataRow("Alpha", "uses 'Kept', which stays on the facade", "public int Alpha() => Kept(); public int Kept() => 1;")]
    [DataRow("Alpha,Beta", "uses 'Beta', which moves to partitions[1]", "public int Alpha() => Beta(); public int Beta() => 1;")]
    [DataRow("Alpha", "private method 'Alpha'", "private int Alpha() => 1; public int Kept() => Alpha();")]
    [DataRow("Alpha", "as a delegate",
        "public int Alpha() { System.Func<int> self = Alpha; return 1; } public System.Func<int> Kept() => Alpha;")]
    [DataRow("Alpha", "'this' or 'base'", "public object Alpha() => this;")]
    [DataRow("Alpha", "another instance", "private int _n; public int Alpha(RefusedService other) => other._n;")]
    [DataRow("Alpha", "inherited or outer-type member 'ToString'", "public string Alpha() => ToString();")]
    [DataRow("Alpha", "copy into '_name' reaches 'Alpha'",
        "private readonly string _name; public RefusedService(string name) { _name = name ?? throw Fail(); } " +
        "private System.Exception Fail() => new System.Exception(Alpha()); public string Alpha() => \"x\";")]
    [DataRow("Alpha", "override 'Init' reaches 'Alpha'",
        "private readonly string _n; public RefusedService(string n) { _n = n; } protected override void Init() => Alpha(); public void Alpha() { }",
        "public class RefusedService : InitBase",
        "public abstract class InitBase { protected InitBase() { Init(); } protected virtual void Init() { } }")]
    [DataRow("Alpha", "virtual, abstract or override", "public virtual int Alpha() => 1;", "public class RefusedService")]
    [DataRow("Alpha", "virtual, abstract or override", "public abstract int Alpha();", "public abstract class RefusedService")]
    [DataRow("Alpha", "is static", "public static int Alpha() => 1;")]
    [DataRow("Alpha", "explicit interface implementation", "int IAlpha.Alpha() => 1;",
        "public sealed class RefusedService : IAlpha", "public interface IAlpha { int Alpha(); }")]
    [DataRow("Alpha", "takes '__arglist'", "public int Alpha(__arglist) => 1;")]
    [DataRow("Alpha", "is generic", "public int Alpha() => 1;", "public sealed class RefusedService<T>")]
    [DataRow("Alpha", "is a record", "public int Alpha() => 1;", "public sealed record RefusedService")]
    [DataRow("Alpha", "mutable state '_n'", "private int _n; public int Alpha() => ++_n;", "public struct RefusedService")]
    [DataRow("Alpha", "disabled '#if'", "public int Alpha() => 1;\n#if FOO\n    public void Extra() { }\n#endif")]
    [DataRow("Alpha", "disabled '#if'",
        "public int Alpha()\n    {\n#if FOO\n        return Kept();\n#endif\n        return 1;\n    }\n    public int Kept() => 2;")]
    [DataRow("Alpha", "mutable state '_n'", "private int _n; public int Alpha() => ++_n; public object Copy() => MemberwiseClone();")]
    [DataRow("Alpha", "mutable state 'N'",
        "private int N { get => field; set => field = value; } public int Alpha() => ++N;", "public struct RefusedService")]
    [DataRow("Alpha", "mutable state 'N'",
        "private int N { get => ++field; } public int Alpha() => N; public object Copy() => MemberwiseClone();")]
    [DataRow("Alpha", "CS0106", "public readonly int Alpha() => 1;", "public struct RefusedService")]
    public async Task Split_Service_With_Di_Preview_Refuses_Splits_That_Would_Change_Behavior(
        string members, string expectedFragment, string body,
        string header = "public sealed class RefusedService", string sibling = "")
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var serviceFilePath = workspace.GetPath("SampleLib", "RefusedService.cs");
        await File.WriteAllTextAsync(serviceFilePath, $"namespace SampleLib;\n\n{sibling}\n\n{header}\n{{\n    {body}\n}}\n");
        await workspace.LoadAsync(CancellationToken.None);

        var error = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() =>
            PreviewSplitAsync(workspace, serviceFilePath, "RefusedService", members.Split(',')));

        StringAssert.Contains(error.Message, expectedFragment);
    }

    // Guards: a stub calls exactly the moved signature. Breaks if the call drops type arguments,
    // constraints, a `ref` return or an argument modifier, or binds `dynamic` late to another overload.
    [TestMethod]
    [DataRow("DynamicOverloadService",
        "public string Alpha(dynamic d) => \"dyn\"; public string Alpha(string s) => \"str\"; " +
        "public string Kept() => Alpha((object)\"x\") + Alpha(\"x\");", "dynstr")]
    [DataRow("RefReturnService",
        "private int _n = 1; public ref int Alpha() => ref _n; " +
        "public string Kept() { Alpha() = 7; return Alpha().ToString(); }", "7")]
    [DataRow("ConstrainedService",
        "public string Alpha<T>() where T : class => typeof(T).Name; public string Kept() => Alpha<string>();", "String")]
    [DataRow("GenericOverloadService",
        "public string Alpha(int x) => \"plain\"; public string Alpha<T>(int x) => \"generic\"; " +
        "public string Kept() => Alpha<long>(1) + Alpha(1);", "genericplain")]
    [DataRow("ByRefService",
        "public void Alpha(ref int a, out int b, in int c, ref readonly int d) { a += c + d; b = a; } " +
        "public string Kept() { var a = 1; var c = 2; var d = 3; Alpha(ref a, out var b, in c, in d); return $\"{a}{b}\"; }", "66")]
    [DataRow("InOverloadService",
        "public string Alpha(int x) => \"value\"; public string Alpha(in int x) => \"in\"; " +
        "public string Kept() { var x = 1; return Alpha(in x) + Alpha(x); }", "invalue")]
    [DataRow("InDynamicService",
        "public string Alpha(in int x, dynamic d) => \"ok\"; " +
        "public string Kept() { var x = 1; return Alpha(in x, (object)\"a\"); }", "ok")]
    public async Task Split_Service_With_Di_Preview_Forwarding_Stubs_Call_The_Moved_Signature(
        string typeName, string members, string expected)
    {
        var source = $"namespace SampleLib;\n\npublic sealed class {typeName}\n{{\n    {members}\n}}\n";
        await using var workspace = await ApplySplitAsync(typeName, source, "Alpha");

        await WithSampleLibAsync(workspace, assembly =>
            Assert.AreEqual(expected, Invoke(Construct(assembly.GetType("SampleLib." + typeName, throwOnError: true)!), "Kept")));
    }

    // Guards: a clone inherited from a base class in a referenced project is seen; breaks if only the
    // source type, one partial declaration or one project's trees are read.
    [TestMethod]
    public async Task Split_Service_With_Di_Preview_Refuses_Moved_State_A_Referenced_Base_Clones()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        await File.WriteAllTextAsync(workspace.GetPath("SampleLib", "CloneBase.cs"),
            "namespace SampleLib;\n\npublic partial class CloneBase { }\n\n" +
            "public partial class CloneBase { public object Copy() => MemberwiseClone(); }\n");
        var serviceFilePath = workspace.GetPath("SampleApp", "ClonedService.cs");
        await File.WriteAllTextAsync(serviceFilePath,
            "public class ClonedService : SampleLib.CloneBase\n{\n    private int _n;\n    public int Alpha() => ++_n;\n}\n");
        await workspace.LoadAsync(CancellationToken.None);

        var error = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() =>
            PreviewSplitAsync(workspace, serviceFilePath, "ClonedService", "Alpha"));

        StringAssert.Contains(error.Message, "mutable state '_n'");
    }

    // Guards: a partition repeats the source's namespace scopes and their usings; breaks if they are
    // dropped, or flattened into one namespace so that an outer alias wins over the inner one.
    [TestMethod]
    [DataRow("SampleLib.Inner.AliasService", 2,
        "namespace SampleLib.Inner\n{\n    using Clock = SampleLib.Other.OtherClock;\n\n" +
        "    public sealed class AliasService\n    {\n        public int Alpha() => Clock.Now();\n    }\n}\n")]
    [DataRow("SampleLib.Inner.ShadowService", 6,
        "namespace SampleLib\n{\n    using Clock = SampleLib.Other.OtherClock;\n\n    namespace Inner\n    {\n" +
        "        using System.Linq;\n        using Clock = SampleLib.Other.ThirdClock;\n\n" +
        "        public sealed class ShadowService\n        {\n" +
        "            public int Alpha() => Enumerable.Repeat(Clock.Now(), 2).Sum();\n        }\n    }\n}\n")]
    public async Task Split_Service_With_Di_Preview_Keeps_What_Moved_Names_Bind_To_Under_Namespace_Usings(
        string typeName, int expected, string declaration)
    {
        const string clocks =
            "namespace SampleLib\n{\n    public static class Clock { public static int Now() => 1; }\n}\n\n" +
            "namespace SampleLib.Other\n{\n    public static class OtherClock { public static int Now() => 2; }\n" +
            "    public static class ThirdClock { public static int Now() => 3; }\n}\n\n";
        var shortName = typeName[(typeName.LastIndexOf('.') + 1)..];
        await using var workspace = await ApplySplitAsync(shortName, clocks + declaration, "Alpha");

        await WithSampleLibAsync(workspace, assembly =>
            Assert.AreEqual(expected, Invoke(Construct(assembly.GetType(typeName, throwOnError: true)!), "Alpha")));
    }

    // Guards: the binding gate. Breaks if a moved name that the generated partition type shadows is
    // previewed: the output compiles, but `typeof` would answer with another type.
    [TestMethod]
    public async Task Split_Service_With_Di_Preview_Refuses_A_Moved_Name_That_Would_Bind_Elsewhere()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var serviceFilePath = workspace.GetPath("SampleLib", "AliasService.cs");
        await File.WriteAllTextAsync(serviceFilePath,
            "namespace SampleLib\n{\n    public static class AliasServiceA { }\n}\n\n" +
            "namespace SampleLib.Inner\n{\n    public sealed class AliasService\n    {\n" +
            "        public string Alpha() => typeof(AliasServiceA).FullName!;\n    }\n}\n");
        await workspace.LoadAsync(CancellationToken.None);

        var error = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() =>
            PreviewSplitAsync(workspace, serviceFilePath, "AliasService", "Alpha"));

        StringAssert.Contains(error.Message, "would change what 'AliasServiceA' binds to");
    }

    // composite-preview-complete-review: turns red if a truncated split-service diff yields a token.
    [TestMethod]
    public async Task Split_Service_With_Di_Preview_Refuses_When_The_Review_Cannot_Show_Every_Write()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var serviceFilePath = workspace.GetPath("SampleLib", "BigService.cs");
        await File.WriteAllTextAsync(serviceFilePath,
            "namespace SampleLib;\n\npublic class BigService\n{\n" +
            $"    public string Alpha() => \"{new string('x', 20000)}\";\n\n    public int Beta(int x) => x;\n}}\n",
            CancellationToken.None);
        await workspace.LoadAsync(CancellationToken.None);

        var error = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() =>
            PreviewSplitAsync(workspace, serviceFilePath, "BigService"));

        StringAssert.Contains(error.Message, "diff review budget");
    }

    [TestMethod]
    public async Task Split_Service_With_Di_Preview_Migrates_Fields_And_Strips_Async_From_Forwarding_Stubs()
    {
        // Regression for split-service-with-di-broken-output (gh #766): a service with private
        // instance fields plus async ValueTask methods was emitting non-compiling code.
        //   - Bug 1: partition class lacked the `_channel` field referenced by its migrated
        //     method body → CS0103 'name does not exist in the current context'.
        //   - Bug 2: facade's forwarding stub copied `async` verbatim, producing
        //     `async ValueTask Foo() { return _field.Foo(...); }` → CS4016.
        // This test reproduces the JobQueue shape (Channel<int> field + async ValueTask method
        // + a sync reader) and pins both fixes.
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var serviceFilePath = workspace.GetPath("SampleLib", "JobQueue.cs");
        await File.WriteAllTextAsync(
            serviceFilePath,
            "using System.Threading.Channels;\n" +
            "using System.Threading.Tasks;\n" +
            "\n" +
            "namespace SampleLib;\n" +
            "\n" +
            "public class JobQueue\n" +
            "{\n" +
            "    private readonly Channel<int> _channel;\n" +
            "\n" +
            "    public JobQueue(Channel<int> channel)\n" +
            "    {\n" +
            "        _channel = channel;\n" +
            "    }\n" +
            "\n" +
            "    public async ValueTask EnqueueAsync(int item)\n" +
            "    {\n" +
            "        await _channel.Writer.WriteAsync(item);\n" +
            "    }\n" +
            "\n" +
            "    public bool TryPeek()\n" +
            "    {\n" +
            "        return _channel.Reader.TryPeek(out _);\n" +
            "    }\n" +
            "}\n",
            CancellationToken.None);

        await workspace.LoadAsync(CancellationToken.None);

        var compositeStore = new CompositePreviewStore();
        var service = CreateSymbolRefactorService(compositeStore);
        var preview = await service.PreviewSplitServiceWithDiAsync(
            workspace.WorkspaceId,
            serviceFilePath,
            "JobQueue",
            new[]
            {
                new SplitServicePartition("JobQueueWriter", new[] { "EnqueueAsync" }),
                new SplitServicePartition("JobQueueReader", new[] { "TryPeek" }),
            },
            CancellationToken.None);

        await ApplyMutationsAsync(compositeStore, preview.PreviewToken, CancellationToken.None);

        var writerPartition = await File.ReadAllTextAsync(workspace.GetPath("SampleLib", "JobQueueWriter.cs"), CancellationToken.None);
        var readerPartition = await File.ReadAllTextAsync(workspace.GetPath("SampleLib", "JobQueueReader.cs"), CancellationToken.None);
        var facadeContents = await File.ReadAllTextAsync(serviceFilePath, CancellationToken.None);

        // Bug 1 — field migration: both partitions touch `_channel`, so both must declare it.
        // The shared field is duplicated (not split exclusively into one partition) — see the
        // Sonnet handoff "shared field referenced by methods in two different partitions" note.
        StringAssert.Contains(writerPartition, "private readonly Channel<int> _channel",
            "Writer partition must migrate the _channel field referenced by EnqueueAsync.");
        StringAssert.Contains(readerPartition, "private readonly Channel<int> _channel",
            "Reader partition must also migrate the shared _channel field referenced by TryPeek.");

        // Each partition gets a synthesized ctor that accepts and assigns its migrated fields.
        StringAssert.Contains(writerPartition, "internal JobQueueWriter(Channel<int> copiedChannel)",
            "Writer partition needs a constructor taking the migrated field as a parameter.");
        StringAssert.Contains(writerPartition, "this._channel = copiedChannel;",
            "Writer partition ctor body must assign the constructor parameter to the field.");
        StringAssert.Contains(readerPartition, "internal JobQueueReader(Channel<int> copiedChannel)",
            "Reader partition needs a constructor taking the migrated field as a parameter.");

        // The partition keeps the original `async` modifier on its method (it does the awaiting).
        StringAssert.Contains(writerPartition, "async ValueTask EnqueueAsync",
            "Writer partition method must retain its async modifier — the partition does the awaiting.");

        // Bug 2 — async fix: facade forwarding stub for EnqueueAsync must NOT carry `async`,
        // because its body is sync `return _field.EnqueueAsync(item);` with no `await`.
        // Constructing the assertion against the EnqueueAsync stub specifically (not the whole
        // file) lets us catch a regression even if some other async method appears nearby.
        var enqueueIndex = facadeContents.IndexOf("EnqueueAsync", StringComparison.Ordinal);
        Assert.IsTrue(enqueueIndex > 0, "Facade should contain an EnqueueAsync forwarding stub.");
        var enqueueStubWindow = facadeContents.Substring(
            Math.Max(0, enqueueIndex - 60), Math.Min(120, facadeContents.Length - Math.Max(0, enqueueIndex - 60)));
        Assert.IsFalse(enqueueStubWindow.Contains("async ", StringComparison.Ordinal),
            $"Facade's EnqueueAsync forwarding stub must NOT carry the async modifier (would trigger CS4016). Window: {enqueueStubWindow}");

        // Facade must still forward correctly.
        StringAssert.Contains(facadeContents, "_jobQueueWriter.EnqueueAsync(item)",
            "Facade must forward EnqueueAsync to the writer partition.");
        StringAssert.Contains(facadeContents, "_jobQueueReader.TryPeek()",
            "Facade must forward TryPeek to the reader partition.");

        // Facade should NOT re-emit the migrated _channel field — state lives on the partitions.
        Assert.IsFalse(facadeContents.Contains("Channel<int> _channel", StringComparison.Ordinal),
            "Facade must not re-emit the migrated _channel field; state belongs to the partitions.");
        await AssertSampleLibCompilesAsync(workspace, facadeContents);
    }

    [TestMethod]
    public async Task Split_Service_With_Di_Preview_Facade_Preserves_Sibling_Types_Base_List_And_Constants()
    {
        // Regression for split-service-with-di-facade-drops-sibling-types: the facade used to be
        // synthesized as a fresh compilation unit holding only the split class, so every other
        // type in the file, the class's base list, and its constants were deleted.
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var serviceFilePath = workspace.GetPath("SampleLib", "ShapeService.cs");
        await File.WriteAllTextAsync(
            serviceFilePath,
            "// source file header\n" +
            "using System;\n" +
            "// later using comment\n" +
            "using System.Linq;\n" +
            "\n" +
            "namespace SampleLib;\n" +
            "\n" +
            "public interface IShapeService\n" +
            "{\n" +
            "    int Area(int side);\n" +
            "    int Perimeter(int side);\n" +
            "}\n" +
            "\n" +
            "/// <summary>Computes square metrics.</summary>\n" +
            "public sealed class ShapeService : IShapeService\n" +
            "{\n" +
            "    public const int Sides = 4;\n" +
            "\n" +
            "    public int Area(int side) => side * side;\n" +
            "\n" +
            "    public int Perimeter(int side) => side * Sides;\n" +
            "}\n" +
            "\n" +
            "public sealed class ShapeConsumer\n" +
            "{\n" +
            "    private readonly IShapeService _shapes;\n" +
            "\n" +
            "    public ShapeConsumer(IShapeService shapes) => _shapes = shapes;\n" +
            "\n" +
            "    public int Describe(int side) => _shapes.Area(side) + _shapes.Perimeter(side);\n" +
            "}\n",
            CancellationToken.None);

        await workspace.LoadAsync(CancellationToken.None);

        var compositeStore = new CompositePreviewStore();
        var service = CreateSymbolRefactorService(compositeStore);
        var preview = await service.PreviewSplitServiceWithDiAsync(
            workspace.WorkspaceId,
            serviceFilePath,
            "ShapeService",
            new[]
            {
                new SplitServicePartition("ShapeAreaService", new[] { "Area" }),
                new SplitServicePartition("ShapePerimeterService", new[] { "Perimeter" }),
            },
            CancellationToken.None);

        await ApplyMutationsAsync(compositeStore, preview.PreviewToken, CancellationToken.None);

        var facadeContents = await File.ReadAllTextAsync(serviceFilePath, CancellationToken.None);
        StringAssert.Contains(facadeContents, "// source file header");
        foreach (var partitionName in new[] { "ShapeAreaService", "ShapePerimeterService" })
        {
            var partitionPath = workspace.GetPath("SampleLib", partitionName + ".cs");
            var partitionContents = await File.ReadAllTextAsync(partitionPath, CancellationToken.None);
            Assert.IsFalse(partitionContents.Contains("// source file header", StringComparison.Ordinal));
            StringAssert.Contains(partitionContents.ReplaceLineEndings("\n"), "// later using comment\nusing System.Linq;");
        }

        Assert.IsFalse(facadeContents.Contains('\r', StringComparison.Ordinal),
            "The facade rewrite must keep the source file's LF line endings (no mixed CRLF from synthesized members).");
        StringAssert.Contains(facadeContents, "public interface IShapeService",
            "The sibling interface declared in the same file must survive the facade rewrite.");
        StringAssert.Contains(facadeContents, "int Area(int side);",
            "The sibling interface's members must survive untouched.");
        StringAssert.Contains(facadeContents, "public sealed class ShapeConsumer",
            "The sibling class declared in the same file must survive the facade rewrite.");
        StringAssert.Contains(facadeContents, "public int Describe(int side) => _shapes.Area(side) + _shapes.Perimeter(side);",
            "The sibling class body must be preserved verbatim.");
        StringAssert.Contains(facadeContents, "public sealed class ShapeService : IShapeService",
            "The facade must keep the original base list.");
        StringAssert.Contains(facadeContents, "/// <summary>Computes square metrics.</summary>",
            "The facade must keep the original type's doc comment.");
        StringAssert.Contains(facadeContents, "public const int Sides = 4;",
            "The facade must keep constants declared on the source type.");
        StringAssert.Contains(facadeContents, "_shapeAreaService.Area(side)",
            "Facade must forward Area to the area partition.");
        StringAssert.Contains(facadeContents, "_shapePerimeterService.Perimeter(side)",
            "Facade must forward Perimeter to the perimeter partition.");

        // The rewritten facade file must still compile alongside the new partition files.
        await AssertSampleLibCompilesAsync(workspace, $"--- facade ---\n{facadeContents}");
    }

    [TestMethod]
    public async Task Split_Service_With_Di_Preview_Generated_Constructors_Reproduce_The_Source_Constructor()
    {
        // The facade constructor keeps the source signature and `?? throw` guard, and hands the
        // partition exactly the copied declarators (`_a`, not `_b`), never a field the constructor
        // did not assign (`_calls`).
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var serviceFilePath = workspace.GetPath("SampleLib", "InjectionService.cs");
        await File.WriteAllTextAsync(
            serviceFilePath,
            "namespace SampleLib;\n\npublic sealed class InjectionService\n{\n" +
            "    private readonly System.Collections.Generic.IEnumerable<int> _items;\n" +
            "    private readonly string _a, _b;\n" +
            "    private int _calls;\n\n" +
            "    public InjectionService(System.Collections.Generic.List<int> items, string a)\n    {\n" +
            "        _a = a;\n" +
            "        _items = items ?? throw new System.ArgumentNullException(nameof(items));\n    }\n\n" +
            "    public string Moved() { _calls++; return _a + _b + System.Linq.Enumerable.Count(_items) + _calls; }\n\n" +
            "    public int Kept() => System.Linq.Enumerable.Count(_items);\n}\n",
            CancellationToken.None);

        await workspace.LoadAsync(CancellationToken.None);

        var compositeStore = new CompositePreviewStore();
        var service = CreateSymbolRefactorService(compositeStore);
        var preview = await service.PreviewSplitServiceWithDiAsync(
            workspace.WorkspaceId,
            serviceFilePath,
            "InjectionService",
            new[] { new SplitServicePartition("InjectionMovedService", new[] { "Moved" }) },
            CancellationToken.None);

        await ApplyMutationsAsync(compositeStore, preview.PreviewToken, CancellationToken.None);

        var facadeContents = await File.ReadAllTextAsync(serviceFilePath, CancellationToken.None);
        var partitionContents = await File.ReadAllTextAsync(
            workspace.GetPath("SampleLib", "InjectionMovedService.cs"), CancellationToken.None);
        var evidence = $"--- facade ---\n{facadeContents}\n--- partition ---\n{partitionContents}";
        const string guard =
            "System.Collections.Generic.IEnumerable<int> copiedItems = items ?? throw new System.ArgumentNullException(nameof(items));";

        StringAssert.Contains(partitionContents,
            "internal InjectionMovedService(string copiedA, System.Collections.Generic.IEnumerable<int> copiedItems)",
            $"The partition constructor must take the copied values, in statement order, and nothing else.\n{evidence}");
        StringAssert.Contains(partitionContents, "this._a = copiedA;", $"The partition must assign the copied declarator.\n{evidence}");
        StringAssert.Contains(facadeContents,
            "public InjectionService(System.Collections.Generic.List<int> items, string a)",
            $"The facade constructor must keep the source signature.\n{evidence}");
        StringAssert.Contains(facadeContents, guard, $"The facade constructor must keep the null guard.\n{evidence}");
        StringAssert.Contains(facadeContents, "new InjectionMovedService(copiedA, copiedItems)",
            $"The facade must create the partition with the copied values.\n{evidence}");
        Assert.IsTrue(
            facadeContents.IndexOf("string copiedA = a;", StringComparison.Ordinal) < facadeContents.IndexOf(guard, StringComparison.Ordinal),
            $"Copies must keep source statement order so the same guard throws first.\n{evidence}");

        await AssertSampleLibCompilesAsync(workspace, evidence);
    }

    [TestMethod]
    public async Task Split_Service_With_Di_Preview_Facade_Injects_Retained_Constructor_Assigned_Field()
    {
        // A field used by both a migrated and a retained method stays on the facade. The original
        // constructor that assigned it is dropped, so the facade constructor must inject it —
        // otherwise the retained method reads a never-assigned (null) field at runtime.
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var serviceFilePath = workspace.GetPath("SampleLib", "LoggedService.cs");
        await File.WriteAllTextAsync(
            serviceFilePath,
            "namespace SampleLib;\n" +
            "\n" +
            "public sealed class LoggedService\n" +
            "{\n" +
            "    private readonly System.IO.TextWriter _log;\n" +
            "\n" +
            "    public LoggedService(System.IO.TextWriter log)\n" +
            "    {\n" +
            "        _log = log;\n" +
            "    }\n" +
            "\n" +
            "    public void Moved() => _log.WriteLine(\"moved\");\n" +
            "\n" +
            "    public void Kept() => _log.WriteLine(\"kept\");\n" +
            "}\n",
            CancellationToken.None);

        await workspace.LoadAsync(CancellationToken.None);

        var compositeStore = new CompositePreviewStore();
        var service = CreateSymbolRefactorService(compositeStore);
        var preview = await service.PreviewSplitServiceWithDiAsync(
            workspace.WorkspaceId,
            serviceFilePath,
            "LoggedService",
            new[] { new SplitServicePartition("MovedService", new[] { "Moved" }) },
            CancellationToken.None);

        await ApplyMutationsAsync(compositeStore, preview.PreviewToken, CancellationToken.None);

        var facadeContents = await File.ReadAllTextAsync(serviceFilePath, CancellationToken.None);
        StringAssert.Contains(facadeContents, "public LoggedService(System.IO.TextWriter log)",
            $"The facade constructor must keep the source signature.\n--- facade ---\n{facadeContents}");
        StringAssert.Contains(facadeContents, "this._log = copiedLog;",
            "The facade constructor must assign the retained field.");
        StringAssert.Contains(facadeContents, "new MovedService(copiedLog)");
    }

    [TestMethod]
    public async Task Split_Service_With_Di_Preview_Qualifies_Field_Named_Like_Its_Parameter()
    {
        // A field with no leading underscore maps to a same-named constructor parameter. An
        // unqualified `log = log;` assigns the parameter to itself and leaves the field null.
        await using var workspace = CreateIsolatedWorkspaceCopy();

        var serviceFilePath = workspace.GetPath("SampleLib", "PlainLoggedService.cs");
        await File.WriteAllTextAsync(
            serviceFilePath,
            "namespace SampleLib;\n\npublic sealed class PlainLoggedService\n{\n    private readonly System.IO.TextWriter log;\n\n" +
            "    public PlainLoggedService(System.IO.TextWriter log)\n    {\n        this.log = log;\n    }\n\n" +
            "    public void Moved() => log.WriteLine(\"moved\");\n\n    public void Kept() => log.WriteLine(\"kept\");\n}\n",
            CancellationToken.None);

        await workspace.LoadAsync(CancellationToken.None);

        var compositeStore = new CompositePreviewStore();
        var service = CreateSymbolRefactorService(compositeStore);
        var preview = await service.PreviewSplitServiceWithDiAsync(
            workspace.WorkspaceId,
            serviceFilePath,
            "PlainLoggedService",
            new[] { new SplitServicePartition("PlainMovedService", new[] { "Moved" }) },
            CancellationToken.None);

        await ApplyMutationsAsync(compositeStore, preview.PreviewToken, CancellationToken.None);

        var facadeContents = await File.ReadAllTextAsync(serviceFilePath, CancellationToken.None);
        var partitionContents = await File.ReadAllTextAsync(
            workspace.GetPath("SampleLib", "PlainMovedService.cs"), CancellationToken.None);
        StringAssert.Contains(facadeContents, "this.log = copiedLog;", facadeContents);
        StringAssert.Contains(partitionContents, "this.log = copiedLog;", partitionContents);
    }

    [TestMethod]
    public async Task Split_Service_With_Di_Preview_Refuses_Constructor_Shapes_The_Facade_Cannot_Reproduce()
    {
        // The facade rewrites the instance constructor, so any shape it
        // cannot reproduce faithfully must be refused rather than silently emitted: primary or
        // chained constructors (CS8862/CS7036), constructor logic beyond parameter-to-field
        // copies, shared mutable state, private nested field types, and copy values or directives the
        // rewrite would break.
        var cases = new (string TypeName, string Source, string ExpectedFragment)[]
        {
            ("PrimaryService",
                "namespace SampleLib;\n\npublic sealed class PrimaryService(int seed)\n{\n    public int A() => seed;\n    public int B() => seed + 1;\n}\n",
                "primary constructor"),
            ("ChainedService",
                "namespace SampleLib;\n\npublic abstract class ChainedBase\n{\n    protected ChainedBase(int seed) { }\n}\n\n" +
                "public sealed class ChainedService : ChainedBase\n{\n    public ChainedService() : base(1) { }\n    public int A() => 1;\n    public int B() => 2;\n}\n",
                "chains to 'base(...)'"),
            // Retained get-only property assigned by the dropped constructor would stay unset.
            ("PropertyService",
                "namespace SampleLib;\n\npublic sealed class PropertyService\n{\n    public PropertyService(string name) { Name = name; }\n" +
                "    public string Name { get; }\n    public int A() => 1;\n    public int B() => Name.Length;\n}\n",
                "does more than copy parameters"),
            // A computed (non-parameter) assignment cannot become a DI constructor parameter.
            ("ComputedService",
                "namespace SampleLib;\n\npublic sealed class ComputedService\n{\n    private readonly System.Collections.Generic.List<int> _items;\n" +
                "    public ComputedService() { _items = new System.Collections.Generic.List<int>(); }\n" +
                "    public int A() => _items.Count;\n    public int B() => _items.Count + 1;\n}\n",
                "does more than copy parameters"),
            // Mutable state used by a moved and a kept method would be duplicated.
            ("CounterService",
                "namespace SampleLib;\n\npublic sealed class CounterService\n{\n    private int _count;\n" +
                "    public void A() => _count++;\n    public int B() => _count;\n}\n",
                "_count"),
            // A non-private mutable field used only by a moved method stays on the facade (part of
            // the type's surface) AND is copied into the partition: two copies of one state.
            ("PublicCounterService",
                "namespace SampleLib;\n\npublic sealed class PublicCounterService\n{\n    public int Count;\n" +
                "    public void A() => Count++;\n    public int B() => 2;\n}\n",
                "Count"),
            // Mutable state used by moved methods in two different partitions would be duplicated.
            ("TwoPartitionCounterService",
                "namespace SampleLib;\n\npublic sealed class TwoPartitionCounterService\n{\n    private int _count;\n" +
                "    public void A() => _count++;\n    public int B() => _count;\n    public int C() => 3;\n}\n",
                "_count"),
            // A readonly initializer creates one object per owner: the lock stops excluding.
            ("SharedLockService",
                "namespace SampleLib;\n\npublic sealed class SharedLockService\n{\n    private readonly object _sync = new();\n" +
                "    public void A() { lock (_sync) { } }\n    public void B() { lock (_sync) { } }\n}\n",
                "_sync"),
            // The constructor overrides an initializer; neither generated constructor injects an
            // initialized field, so the constructor's value would be silently replaced by 3.
            ("InitializedRetainedService",
                "namespace SampleLib;\n\npublic sealed class InitializedRetainedService\n{\n    private readonly int _retries = 3;\n" +
                "    public InitializedRetainedService(int retries) { _retries = retries; }\n" +
                "    public int A() => 1;\n    public int B() => _retries;\n}\n",
                "_retries"),
            ("InitializedMigratedService",
                "namespace SampleLib;\n\npublic sealed class InitializedMigratedService\n{\n    private readonly int _retries = 3;\n" +
                "    public InitializedMigratedService(int retries) { _retries = retries; }\n" +
                "    public int A() => _retries;\n    public int B() => 2;\n}\n",
                "_retries"),
            // `x = x;` assigns the parameter to itself; it is not a copy into the same-named field.
            ("SelfAssignService",
                "namespace SampleLib;\n\npublic sealed class SelfAssignService\n{\n    private readonly int x;\n" +
                "#pragma warning disable CS1717\n    public SelfAssignService(int x) { x = x; }\n#pragma warning restore CS1717\n" +
                "    public int A() => this.x;\n    public int B() => 2;\n}\n",
                "does more than copy parameters"),
            // Constructor overloads would collapse into the single generated facade constructor.
            ("OverloadedService",
                "namespace SampleLib;\n\npublic sealed class OverloadedService\n{\n    private readonly string _name;\n" +
                "    public OverloadedService() { }\n    public OverloadedService(string name) { _name = name; }\n" +
                "    public int A() => 1;\n    public int B() => _name.Length;\n}\n",
                "2 instance constructors"),
            // Another part of a partial type may declare a second constructor the facade cannot see.
            ("PartialService",
                "namespace SampleLib;\n\npublic sealed partial class PartialService\n{\n    public int A() => 1;\n    public int B() => 2;\n}\n",
                "partial type"),
            // The source already declares the `_partition` field the facade would add (CS0102).
            ("FieldClashService",
                "namespace SampleLib;\n\npublic sealed class FieldClashService\n{\n    private int _fieldClashServicePart;\n" +
                "    public int A() => 1;\n    public int B() => _fieldClashServicePart;\n}\n",
                "'_fieldClashServicePart'"),
            // The partition would declare a field of a nested type it does not contain (CS0246).
            ("NestedInjectedService",
                "namespace SampleLib;\n\npublic sealed class NestedInjectedService\n{\n    private sealed class Options { }\n" +
                "    private readonly Options _options;\n    private NestedInjectedService(Options options) { _options = options; }\n" +
                "    public int A() => _options.GetHashCode();\n    public int B() => 2;\n}\n",
                "'Options'"),
            // The facade constructor runs before the partitions exist, so a copy value cannot call a
            // listed method (CS0120, NRE).
            ("ListedStaticGuardService",
                "namespace SampleLib;\n\npublic sealed class ListedStaticGuardService\n{\n    private readonly string _name;\n" +
                "    public ListedStaticGuardService(string name) { _name = name ?? throw A(); }\n" +
                "    public static System.Exception A() => new();\n    public int B() => _name.Length;\n}\n",
                "reaches 'A'"),
            ("ListedInstanceGuardService",
                "namespace SampleLib;\n\npublic sealed class ListedInstanceGuardService\n{\n    private readonly string _name;\n" +
                "    public ListedInstanceGuardService(string name) { _name = name ?? throw new System.ArgumentException(A()); }\n" +
                "    public string A() => string.Empty;\n    public int B() => _name.Length;\n}\n",
                "reaches 'A'"),
            // Partition construction is appended to the body, where a directive region could swallow it.
            ("ConditionalCopyService",
                "namespace SampleLib;\n\npublic sealed class ConditionalCopyService\n{\n    private readonly string _name;\n" +
                "    public ConditionalCopyService(string name)\n    {\n#if DEBUG\n        _name = name;\n#endif\n    }\n" +
                "    public int A() => _name.Length;\n    public int B() => 2;\n}\n",
                "preprocessor"),
        };

        // Cases that need a second partition (method "B") to reproduce cross-partition sharing.
        var twoPartitionCases = new HashSet<string>(StringComparer.Ordinal) { "TwoPartitionCounterService" };

        foreach (var (typeName, source, expectedFragment) in cases)
        {
            var partitions = twoPartitionCases.Contains(typeName)
                ? new[]
                {
                    new SplitServicePartition(typeName + "Part", new[] { "A" }),
                    new SplitServicePartition(typeName + "Reader", new[] { "B" }),
                }
                : new[] { new SplitServicePartition(typeName + "Part", new[] { "A" }) };
            await using var workspace = CreateIsolatedWorkspaceCopy();
            var serviceFilePath = workspace.GetPath("SampleLib", typeName + ".cs");
            await File.WriteAllTextAsync(serviceFilePath, source, CancellationToken.None);
            await workspace.LoadAsync(CancellationToken.None);

            var service = CreateSymbolRefactorService(new CompositePreviewStore());
            var ex = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() => service.PreviewSplitServiceWithDiAsync(
                workspace.WorkspaceId,
                serviceFilePath,
                typeName,
                partitions,
                CancellationToken.None));
            StringAssert.Contains(ex.Message, expectedFragment, $"Refusal for '{typeName}' must explain the unsupported constructor shape.");
            foreach (var sourceText in new[] { Path.GetDirectoryName(serviceFilePath)!, "base(1)", "x = x" })
            {
                Assert.IsFalse(ex.Message.Contains(sourceText, StringComparison.OrdinalIgnoreCase),
                    $"Refusal for '{typeName}' must not publish a path or copied source: {ex.Message}");
            }
        }
    }

    [TestMethod]
    [DataRow("document", "Document not found")]
    [DataRow("type", "was not found in the source file")]
    [DataRow("method", "partitions[0].memberNames[1]")]
    [DataRow("chained", "chains to 'this(...)'")]
    [DataRow("primary", "primary constructor")]
    public async Task Split_Service_With_Di_Preview_Publishes_Request_Shape_Refusals(string shape, string expectedFragment)
    {
        var source = shape switch
        {
            "chained" => "namespace SampleLib;\n\npublic sealed class ShapeService\n{\n    public ShapeService() : this(\"PRIVATE_literal\") { }\n" +
                "    private ShapeService(string name) { }\n    public int A() => 1;\n}\n",
            "primary" => "namespace SampleLib;\n\npublic sealed class ShapeService(int seed)\n{\n    public int A() => seed;\n}\n",
            _ => "namespace SampleLib;\n\npublic sealed class ShapeService\n{\n    public int A() => 1;\n}\n",
        };
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var serviceFilePath = workspace.GetPath("SampleLib", "ShapeService.cs");
        await File.WriteAllTextAsync(serviceFilePath, source, CancellationToken.None);
        await workspace.LoadAsync(CancellationToken.None);

        var ex = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() =>
            CreateSymbolRefactorService(new CompositePreviewStore()).PreviewSplitServiceWithDiAsync(
                workspace.WorkspaceId,
                shape == "document" ? workspace.GetPath("SampleLib", "PRIVATE_missing.cs") : serviceFilePath,
                shape == "type" ? "PRIVATE_type" : "ShapeService",
                [new SplitServicePartition("ShapeServicePart", shape == "method" ? ["A", "PRIVATE_member"] : ["A"])],
                CancellationToken.None));

        StringAssert.Contains(ex.Message, expectedFragment);
        Assert.IsFalse(ex.Message.Contains("PRIVATE", StringComparison.Ordinal), ex.Message);
        Assert.IsFalse(
            ex.Message.Contains(Path.GetDirectoryName(serviceFilePath)!, StringComparison.OrdinalIgnoreCase), ex.Message);
    }

    [TestMethod]
    public async Task Split_Service_With_Di_Preview_Refuses_Partition_Files_That_Would_Overwrite_Existing_Content()
    {
        // The composite apply writes every mutation unconditionally, so a partition file that
        // collides with the source file, a file already on disk, a workspace document, or another
        // partition in the same preview must be refused at preview time.
        const string source =
            "namespace SampleLib;\n\npublic sealed class OverwriteService\n{\n    public int A() => 1;\n    public int B() => 2;\n}\n";
        const string existingContent = "namespace SampleLib;\n\npublic sealed class Existing { }\n";

        // ExistingFile: file to create next to the source; WrittenAfterLoad: true keeps it out of the workspace.
        var cases = new (string Label, string ExistingFile, bool WrittenAfterLoad, string[] PartitionTypeNames, string ExpectedFragment)[]
        {
            ("on-disk file not in the workspace", "OnDiskOnly.cs", true, ["OnDiskOnly"], "would overwrite the existing file"),
            ("workspace document", "Existing.cs", false, ["Existing"], "would overwrite the existing file"),
            ("source file", "", false, ["OverwriteService"], "source file"),
            ("duplicate partition", "", false, ["OverwriteServiceDup", "OverwriteServiceDup"], "would both be written"),
        };

        foreach (var (label, existingFile, writtenAfterLoad, partitionTypeNames, expectedFragment) in cases)
        {
            await using var workspace = CreateIsolatedWorkspaceCopy();
            var serviceFilePath = workspace.GetPath("SampleLib", "OverwriteService.cs");
            await File.WriteAllTextAsync(serviceFilePath, source, CancellationToken.None);
            var existingPath = existingFile.Length > 0 ? workspace.GetPath("SampleLib", existingFile) : null;
            if (existingPath is not null && !writtenAfterLoad)
            {
                await File.WriteAllTextAsync(existingPath, existingContent, CancellationToken.None);
            }

            await workspace.LoadAsync(CancellationToken.None);
            if (existingPath is not null && writtenAfterLoad)
            {
                await File.WriteAllTextAsync(existingPath, existingContent, CancellationToken.None);
            }

            var partitions = partitionTypeNames
                .Select((typeName, index) => new SplitServicePartition(typeName, new[] { index == 0 ? "A" : "B" }))
                .ToArray();

            var service = CreateSymbolRefactorService(new CompositePreviewStore());
            var ex = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() => service.PreviewSplitServiceWithDiAsync(
                workspace.WorkspaceId,
                serviceFilePath,
                "OverwriteService",
                partitions,
                CancellationToken.None));
            StringAssert.Contains(ex.Message, expectedFragment, $"Refusal for the '{label}' collision must name the conflict.");
            Assert.IsFalse(
                ex.Message.Contains(Path.GetDirectoryName(serviceFilePath)!, StringComparison.OrdinalIgnoreCase),
                $"Refusal for the '{label}' collision must not publish a directory path: {ex.Message}");
        }
    }

    // Guards: a partition file differing only by case from an existing file is a different file on Linux.
    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    [DataRow("Existing.cs", "existing", DisplayName = "beside a workspace document")]
    [DataRow("OverwriteService.cs", "overwriteService", DisplayName = "beside the source file")]
    public async Task Split_Service_With_Di_Preview_Allows_A_Partition_File_Differing_Only_By_Case(
        string existingFile, string partitionTypeName)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var serviceFilePath = workspace.GetPath("SampleLib", "OverwriteService.cs");
        await File.WriteAllTextAsync(
            serviceFilePath,
            "namespace SampleLib;\n\npublic sealed class OverwriteService\n{\n    public int A() => 1;\n}\n",
            CancellationToken.None);
        if (existingFile != "OverwriteService.cs")
        {
            await File.WriteAllTextAsync(
                workspace.GetPath("SampleLib", existingFile),
                "namespace SampleLib;\n\npublic sealed class Existing { }\n",
                CancellationToken.None);
        }

        await workspace.LoadAsync(CancellationToken.None);

        var preview = await CreateSymbolRefactorService(new CompositePreviewStore()).PreviewSplitServiceWithDiAsync(
            workspace.WorkspaceId,
            serviceFilePath,
            "OverwriteService",
            [new SplitServicePartition(partitionTypeName, ["A"])],
            CancellationToken.None);

        Assert.IsNotNull(preview.PreviewToken);
    }

    private static SyntaxList<MemberDeclarationSyntax> DeclaredMembers(string content, string typeName) =>
        SyntaxFactory.ParseCompilationUnit(content).DescendantNodes().OfType<TypeDeclarationSyntax>()
            .Single(type => type.Identifier.ValueText == typeName).Members;

    private static async Task<(CompositePreviewStore Store, RefactoringPreviewDto Preview)> PreviewSplitAsync(
        IsolatedWorkspaceScope workspace, string serviceFilePath, string sourceType, params string[] members)
    {
        var store = new CompositePreviewStore();
        var partitions = (members.Length == 0 ? ["Alpha", "Beta"] : members)
            .Select((member, index) => new SplitServicePartition(sourceType + (char)('A' + index), [member]))
            .ToArray();
        var preview = await CreateSymbolRefactorService(store).PreviewSplitServiceWithDiAsync(
            workspace.WorkspaceId, serviceFilePath, sourceType, partitions, CancellationToken.None);
        return (store, preview);
    }

    // Splits `source` in SampleLib (one partition per member, Alpha and Beta by default) and applies it.
    private static async Task<IsolatedWorkspaceScope> ApplySplitAsync(string sourceType, string source, params string[] members)
    {
        var workspace = CreateIsolatedWorkspaceCopy();
        var serviceFilePath = workspace.GetPath("SampleLib", sourceType + ".cs");
        await File.WriteAllTextAsync(serviceFilePath, source);
        await workspace.LoadAsync(CancellationToken.None);
        var (store, preview) = await PreviewSplitAsync(workspace, serviceFilePath, sourceType, members);
        await ApplyMutationsAsync(store, preview.PreviewToken, CancellationToken.None);
        return workspace;
    }

    private static async Task WithSampleLibAsync(IsolatedWorkspaceScope workspace, Action<Assembly> assert)
    {
        await workspace.ReloadAsync(CancellationToken.None);
        var project = WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId).Projects.Single(p => p.Name == "SampleLib");
        var compilation = (await project.GetCompilationAsync(CancellationToken.None))!;
        using var image = new MemoryStream();
        var emit = compilation.Emit(image);
        Assert.IsTrue(emit.Success, string.Join("\n", emit.Diagnostics));
        image.Position = 0;
        var context = new AssemblyLoadContext("split-service", isCollectible: true);
        try
        {
            assert(context.LoadFromStream(image));
        }
        finally
        {
            context.Unload();
        }
    }

    // Builds an object the way a transient container would: a parameter no value satisfies is a new instance.
    private static object Construct(Type type, params object[] values)
    {
        var constructor = type.GetConstructors().Single();
        return constructor.Invoke(constructor.GetParameters()
            .Select(parameter => values.FirstOrDefault(parameter.ParameterType.IsInstanceOfType)
                ?? Construct(parameter.ParameterType, values))
            .ToArray());
    }

    private static object? Invoke(object target, string method) => target.GetType().GetMethod(method)!.Invoke(target, null);

    private static SymbolRefactorService CreateSymbolRefactorService(CompositePreviewStore compositeStore)
    {
        var restructureService = new RestructureService(WorkspaceManager, PreviewStore);
        return new SymbolRefactorService(
            WorkspaceManager,
            RefactoringService,
            EditService,
            restructureService,
            compositeStore,
            Helpers.ForkStorageFixtureBoundary.ValidateAsync);
    }

    private static Task AssertSampleLibCompilesAsync(IsolatedWorkspaceScope workspace, string evidence) =>
        AssertProjectCompilesAsync(workspace, "SampleLib", evidence);

    private static async Task AssertProjectCompilesAsync(IsolatedWorkspaceScope workspace, string projectName, string evidence)
    {
        await workspace.ReloadAsync(CancellationToken.None);
        var solution = WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId);
        var project = solution.Projects.Single(candidate => string.Equals(candidate.Name, projectName, StringComparison.Ordinal));
        var compilation = await project.GetCompilationAsync(CancellationToken.None);
        Assert.IsNotNull(compilation);
        var errors = compilation.GetDiagnostics(CancellationToken.None)
            .Where(diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
            .Select(diagnostic => diagnostic.ToString())
            .ToArray();
        Assert.AreEqual(0, errors.Length,
            $"Split output must compile. Errors:\n{string.Join("\n", errors)}\n{evidence}");
    }

    private static async Task ApplyMutationsAsync(CompositePreviewStore store, string token, CancellationToken ct)
    {
        var entry = store.Retrieve(token, null)
            ?? throw new AssertFailedException($"Composite preview token '{token}' not found.");
        var (_, _, _, mutations) = entry;
        foreach (var mutation in mutations)
        {
            if (mutation.Mode == CompositeFileMutationMode.Delete)
            {
                if (File.Exists(mutation.FilePath))
                {
                    File.Delete(mutation.FilePath);
                }
                continue;
            }

            var directory = Path.GetDirectoryName(mutation.FilePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await File.WriteAllTextAsync(mutation.FilePath, mutation.UpdatedContent ?? string.Empty, ct).ConfigureAwait(false);
        }
    }
}
