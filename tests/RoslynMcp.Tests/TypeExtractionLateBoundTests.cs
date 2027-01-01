using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// <c>extract_type_preview</c> refuses a late-bound use (reflection, <c>dynamic</c>, <c>[UnsafeAccessor]</c>)
/// that may name a moved member, and rewrites method-group <c>nameof</c>.
/// </summary>
[TestClass]
public sealed class TypeExtractionLateBoundTests : TypeExtractionTestBase
{
    private const string Usings = """
        using System;
        using System.Linq.Expressions;
        using System.Reflection;
        using System.Runtime.CompilerServices;

        namespace SampleLib;

        public class Other { public int Compute() => 0; }

        """;

    private const string Flags = "BindingFlags.NonPublic | BindingFlags.Instance";
    private const string InstanceCompute = "private int Compute() => 1;";
    private const string StaticCompute = "private static int Compute() => 1;";
    private const string NameProperty = """public string Name => "n";""";

    private sealed record Case(
        string Source, string[] Members, string Named, (string Path, string Text)[]? ExtraFiles = null,
        string? PreviewPath = null);

    private static string Src(string members, string trailing = "") =>
        Usings + "public class Src\n{\n" + members + "\n}\n" + trailing;

    private static (string, string) AppProbe(string expression) => ("../SampleApp/Probe.cs",
        "using System.Reflection;\nusing SampleLib;\npublic static class Probe { public static object? Read() => "
        + expression + "; }\n");

    // A retained private nested type that a moved method looks up on its own instance.
    private static Case MovedLookup(string lookup, string named) =>
        new(Src($"private class Inner {{ }}\npublic object? Probe() => {lookup};"), ["Probe"], named);

    private static readonly Dictionary<string, Case> Refused = new()
    {
        ["typeof-source"] = new(Src($"{StaticCompute}\npublic object? Probe() => typeof(Src).GetMethod(\"Compute\", BindingFlags.NonPublic | BindingFlags.Static);"),
            ["Compute"], "Compute"),
        ["retained-dynamic-this"] = new(Src($"{InstanceCompute}\npublic int Probe() {{ dynamic self = this; return self.Compute(); }}"),
            ["Compute"], "Compute"),
        ["source-typed-gettype"] = new(Src($"{InstanceCompute}\npublic object? Probe(Src s) => s.GetType().GetMethod(\"Compute\", {Flags});"),
            ["Compute"], "Compute"),
        ["conditional-gettype"] = new(Src(InstanceCompute,
                $"public static class Reader {{ public static object? Read(Src? s) => s?.GetType().GetMethod(\"Compute\", {Flags}); }}"),
            ["Compute"], "Compute"),
        ["nested-type"] = MovedLookup("GetType().GetNestedType(\"Inner\", BindingFlags.NonPublic)", "Inner"),
        ["nested-types"] = MovedLookup("GetType().GetNestedTypes(BindingFlags.NonPublic)", "*"),
        ["declared-nested-type"] = MovedLookup("GetType().GetTypeInfo().GetDeclaredNestedType(\"Inner\")", "Inner"),
        ["declared-nested-types"] = MovedLookup("GetType().GetTypeInfo().DeclaredNestedTypes", "*"),
        ["find-members"] = MovedLookup("GetType().FindMembers(MemberTypes.NestedType, BindingFlags.NonPublic, null, null)", "*"),
        ["default-members"] = MovedLookup("GetType().GetDefaultMembers()", "*"),
        ["ireflect"] = new(Src($"{InstanceCompute}\npublic object? Probe() {{ IReflect t = typeof(Src); return t.GetMethod(\"Compute\", {Flags}); }}"),
            ["Compute"], "Compute"),
        ["type-extensions"] = new(Src($"{InstanceCompute}\npublic object? Probe() => TypeExtensions.GetMethod(typeof(Src), \"Compute\", {Flags});"),
            ["Compute"], "Compute"),
        ["type-local"] = new(Src($"{InstanceCompute}\npublic object? Probe() {{ Type t = typeof(Src); return t.GetMethod(\"Compute\", {Flags}); }}"),
            ["Compute"], "Compute"),
        ["type-parameter"] = new(Src($"{InstanceCompute}\npublic object? Probe<T>() => typeof(T).GetMethod(\"Compute\", {Flags});"),
            ["Compute"], "Compute"),
        ["dependent-project"] = new(Src(NameProperty), ["Name"], "Name",
            [AppProbe("typeof(Src).GetProperty(\"Name\")")]),
        ["enumeration"] = new(Src($"{InstanceCompute}\npublic object Probe() => typeof(Src).GetMethods({Flags});"),
            ["Compute"], "*"),
        ["moved-retained-field"] = new(Src($"private int _retained = 1;\npublic object? Probe() => GetType().GetField(\"_retained\", {Flags});"),
            ["Probe"], "_retained"),
        ["moved-widened-member"] = new(Src("private int Helper() => 1;\npublic object? Probe() => GetType().GetMethod(\"Helper\");\npublic int Use() => Helper();"),
            ["Probe", "Helper"], "Helper"),
        ["moved-dynamic-private"] = new(Src("private int _secret = 1;\npublic int Probe(Src other) { dynamic d = other; return d._secret; }"),
            ["Probe"], "_secret"),
        ["upstream-base"] = new("namespace SampleLib;\npublic class Base { public string Probe() { dynamic d = this; return d.Name; } }\n",
            ["Name"], "Name",
            [("../SampleApp/Derived.cs", "public class Src : SampleLib.Base { public string Name => \"n\"; }\n")],
            "../SampleApp/Derived.cs"),
        ["unsafe-accessor"] = new(Src(InstanceCompute,
                "public static class Accessors { [UnsafeAccessor(UnsafeAccessorKind.Method, Name = \"Compute\")] public static extern int Call(Src s); }"),
            ["Compute"], "Compute"),
        ["moved-alias-gettype"] = new(Src($"private int _retained = 1;\npublic object? Probe() {{ var self = this; return self.GetType().GetField(\"_retained\", {Flags}); }}"),
            ["Probe"], "_retained"),
        ["moved-alias-dynamic"] = new(Src("public int PublicRetained() => 1;\npublic int Probe() { var self = this; return ((dynamic)self).PublicRetained(); }"),
            ["Probe"], "PublicRetained"),
        // A project that links the file declares its own Src, which is what its typeof(Src) binds to.
        ["linking-project"] = new(Src(InstanceCompute), ["Compute"], "Compute",
            [
                ("../SampleLib.Tests/SampleLib.Tests.csproj", """
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup>
                        <IsTestProject>true</IsTestProject>
                      </PropertyGroup>
                      <ItemGroup>
                        <PackageReference Include="Microsoft.NET.Test.Sdk" />
                        <PackageReference Include="MSTest.TestAdapter" />
                        <PackageReference Include="MSTest.TestFramework" />
                      </ItemGroup>
                      <ItemGroup>
                        <ProjectReference Include="..\SampleLib\SampleLib.csproj" />
                        <Compile Include="..\SampleLib\LateBound.cs" Link="LateBound.cs" />
                        <!-- The wildcard covers the extracted type's new file, which coverage requires. -->
                        <Compile Include="..\SampleLib\Work*.cs" />
                      </ItemGroup>
                    </Project>
                    """),
                ("../SampleLib.Tests/Probe.cs", AppProbe($"typeof(Src).GetMethod(\"Compute\", {Flags})").Item2),
            ]),
        ["create-delegate"] = new(Src($"{StaticCompute}\npublic object Probe() => Delegate.CreateDelegate(typeof(Func<int>), typeof(Src), \"Compute\");"),
            ["Compute"], "Compute"),
        ["expression-call"] = new(Src($"{StaticCompute}\npublic object Probe() => Expression.Call(typeof(Src), \"Compute\", null);"),
            ["Compute"], "Compute"),
        ["runtime-extension"] = new(Src($"{NameProperty}\npublic object? Probe() => typeof(Src).GetRuntimeProperty(\"Name\");"),
            ["Name"], "Name"),
        ["local-unsafe-accessor"] = new(Src($"{InstanceCompute}\npublic int Probe(Src s) {{ [UnsafeAccessor(UnsafeAccessorKind.Method, Name = \"Compute\")] static extern int Call(Src s); return Call(s); }}"),
            ["Compute"], "Compute"),
    };

    private static readonly Dictionary<string, Case> Unrelated = new()
    {
        ["other-type"] = new(Src($"{InstanceCompute}\npublic object? Probe() => typeof(Other).GetMethod(\"Compute\");"), ["Compute"], ""),
        ["other-name"] = new(Src($"{InstanceCompute}\npublic object? Probe() => typeof(Src).GetMethod(\"Other\");"), ["Compute"], ""),
        ["other-instance-gettype"] = new(Src($"{InstanceCompute}\npublic object? Probe(object o) => ((Other)o).GetType().GetMethod(\"Compute\");"), ["Compute"], ""),
        ["dynamic-other-name"] = new(Src($"{InstanceCompute}\npublic int Probe(dynamic d) => d.Length;"), ["Compute"], ""),
        ["dynamic-private-from-other-class"] = new(Src("private string Name => \"n\";",
            "public static class Reader { public static object Read(dynamic json) => json.Name; }"), ["Name"], ""),
        ["public-only-enumeration"] = new(Src($"{InstanceCompute}\npublic object Probe() => typeof(Src).GetMethods();"), ["Compute"], ""),
        ["other-unsafe-accessor"] = new(Src(InstanceCompute,
                "public static class Accessors { [UnsafeAccessor(UnsafeAccessorKind.Method, Name = \"Compute\")] public static extern int Call(Other o); }"),
            ["Compute"], ""),
    };

    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [TestMethod]
    [DataRow("typeof-source")]
    [DataRow("retained-dynamic-this")]
    [DataRow("source-typed-gettype")]
    [DataRow("conditional-gettype")]
    [DataRow("nested-type")]
    [DataRow("nested-types")]
    [DataRow("declared-nested-type")]
    [DataRow("declared-nested-types")]
    [DataRow("find-members")]
    [DataRow("default-members")]
    [DataRow("ireflect")]
    [DataRow("type-extensions")]
    [DataRow("type-local")]
    [DataRow("type-parameter")]
    [DataRow("dependent-project")]
    [DataRow("enumeration")]
    [DataRow("moved-retained-field")]
    [DataRow("moved-widened-member")]
    [DataRow("moved-dynamic-private")]
    [DataRow("upstream-base")]
    [DataRow("unsafe-accessor")]
    [DataRow("moved-alias-gettype")]
    [DataRow("moved-alias-dynamic")]
    [DataRow("linking-project")]
    [DataRow("create-delegate")]
    [DataRow("expression-call")]
    [DataRow("runtime-extension")]
    [DataRow("local-unsafe-accessor")]
    public async Task RefusesLateBoundUse(string name)
    {
        var testCase = Refused[name];

        var error = await Assert.ThrowsExactlyAsync<ExtractionPreservationUnverifiedException>(
            () => PreviewAsync(testCase));

        CollectionAssert.Contains(
            error.BlockingDependencies.Select(dependency => dependency.Member).ToArray(), testCase.Named,
            string.Join("; ", error.BlockingDependencies));
    }

    [TestMethod]
    [DataRow("other-type")]
    [DataRow("other-name")]
    [DataRow("other-instance-gettype")]
    [DataRow("dynamic-other-name")]
    [DataRow("dynamic-private-from-other-class")]
    [DataRow("public-only-enumeration")]
    [DataRow("other-unsafe-accessor")]
    public async Task UnrelatedLateBoundUse_StillPreviews(string name)
    {
        var token = await PreviewAsync(Unrelated[name]);

        Assert.AreNotEqual(string.Empty, token);
    }

    [TestMethod]
    [DataRow("public string Probe() => nameof(Compute);")]
    [DataRow("public string Probe() => nameof(this.Compute);")]
    [DataRow("public static string Probe() => nameof(Compute);")]
    [DataRow("[Obsolete(nameof(Compute))] public void Probe() { }")]
    public async Task MethodGroupNameof_IsRewritten(string use)
    {
        var token = await PreviewAsync(new(Src($"{InstanceCompute}\n{use}"), ["Compute"], ""));

        await AssertModifiedSolutionCompilesAsync(token);
        var modified = PreviewStore.Retrieve(token)!.Value.ModifiedSolution;
        var source = await modified.Projects.Single(project => project.Name == "SampleLib").Documents
            .Single(document => document.Name == "LateBound.cs").GetTextAsync(CancellationToken.None);
        StringAssert.Contains(source.ToString(), "nameof(Worker.Compute)");
    }

    [TestMethod]
    public async Task MethodGroupNameofWithLateBoundHit_KeepsCompileRefusal()
    {
        var testCase = new Case(
            Src("public int Compute() => 1;\npublic object? Probe() => typeof(Src).GetMethod(nameof(Compute));"),
            ["Compute"], "");

        var error = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() => PreviewAsync(testCase));

        StringAssert.Contains(error.PublicMessage, "CS0103");
    }

    [TestMethod]
    [DataRow("2025-11-25", "typeof-source")]
    [DataRow("2026-07-28", "typeof-source")]
    [DataRow("2025-11-25", "retained-dynamic-this")]
    [DataRow("2026-07-28", "retained-dynamic-this")]
    public async Task LateBoundRefusal_RawWireContract(string version, string name)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var path = workspace.GetPath("SampleLib", "LateBound.cs");
        await File.WriteAllTextAsync(path, Refused[name].Source, CancellationToken.None);
        await using var harness = await ProductionParityMcpHarness.CreateAsync("extraction-late-bound", version,
            services => services.AddSingleton(new SecurityOptions { SanctionedRoots = [workspace.RootPath] }));
        var loaded = await harness.Client.CallToolAsync("workspace_load",
            new Dictionary<string, object?> { ["path"] = workspace.SolutionPath, ["autoRestore"] = false },
            cancellationToken: CancellationToken.None);
        Assert.IsFalse(loaded.IsError == true, string.Concat(loaded.Content.OfType<TextContentBlock>().Select(content => content.Text)));
        var id = JsonNode.Parse(loaded.Content.OfType<TextContentBlock>().Single().Text)!["workspaceId"]!.GetValue<string>();
        var prior = harness.RawServerMessages.Count;

        await harness.Client.CallToolAsync("extract_type_preview",
            new Dictionary<string, object?>
            {
                ["workspaceId"] = id,
                ["filePath"] = path,
                ["typeName"] = "Src",
                ["memberNames"] = new[] { "Compute" },
                ["newTypeName"] = "Worker",
            },
            cancellationToken: CancellationToken.None);

        var raw = harness.RawServerMessages.Skip(prior).Single(message => message.Contains("\"result\"", StringComparison.Ordinal));
        Console.WriteLine("OBSERVED-WIRE:" + version + ":" + name + ":" + raw);
        var result = JsonNode.Parse(raw)!["result"]!.AsObject();
        Assert.IsTrue(result["isError"]!.GetValue<bool>(), raw);
        var payload = JsonNode.Parse(result["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
        Assert.AreEqual("InvalidOperation", payload["category"]!.GetValue<string>(), raw);
        Assert.AreEqual(nameof(ExtractionPreservationUnverifiedException), payload["exceptionType"]!.GetValue<string>(), raw);
        Assert.AreEqual("Compute", payload["blockingDependencies"]![0]!["member"]!.GetValue<string>(), raw);
        var root = Path.GetDirectoryName(workspace.SolutionPath)!;
        Assert.IsFalse(raw.Contains(JsonSerializer.Serialize(root).Trim('"'), StringComparison.Ordinal), raw);
    }

    private async Task<string> PreviewAsync(Case testCase)
    {
        var (workspaceId, filePath, solutionDirectory) = await CreateExtractionFixtureAsync(
            "LateBound.cs", testCase.Source,
            (testCase.ExtraFiles ?? []).Select(file => (file.Path, file.Text)).ToArray());
        var target = testCase.PreviewPath is { } relative
            ? Path.GetFullPath(Path.Combine(solutionDirectory, "SampleLib", relative))
            : filePath;
        var preview = await TypeExtractionService.PreviewExtractTypeAsync(
            workspaceId, target, "Src", testCase.Members, "Worker", null, CancellationToken.None);
        return preview.PreviewToken;
    }
}
