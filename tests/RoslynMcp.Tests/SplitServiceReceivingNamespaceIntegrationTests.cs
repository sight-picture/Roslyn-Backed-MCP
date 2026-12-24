using System.Runtime.Loader;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Host.Stdio.Tools;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

[TestClass]
public sealed class SplitServiceReceivingNamespaceIntegrationTests : IsolatedWorkspaceTestBase
{
    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    [TestMethod]
    [DataRow("7.3", false, null, null)]
    [DataRow("9.0", false, null, null)]
    [DataRow("10.0", false, null, null)]
    [DataRow("14.0", false, null, null)]
    [DataRow("7.3", true, null, null)]
    [DataRow("9.0", true, null, null)]
    [DataRow("9.0", false, "Outer", null)]
    [DataRow("14.0", false, "Outer", null)]
    [DataRow("14.0", false, "@class", null)]
    [DataRow("14.0", false, "Outer.Chosen", "Outer.\n#if FEATURE\nChosen\n#else\nAlternate\n#endif\n")]
    public async Task Partition_Uses_Native_Receiving_Policy_Through_Preview_Apply_And_Reload(
        string version, bool global, string? outerNamespace, string? outerNamespaceSource)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        AddProjectToCopiedSolution(workspace.RootPath, "Contracts", "net10.0");
        var projectPath = workspace.GetPath("Contracts", "Contracts.csproj");
        var projectXml = XDocument.Load(projectPath);
        projectXml.Root!.Add(new XElement("PropertyGroup",
            new XElement("LangVersion", version), new XElement("Nullable", "disable"),
            new XElement("ImplicitUsings", "disable"), new XElement("TreatWarningsAsErrors", "true")));
        if (outerNamespaceSource is not null)
            projectXml.Root!.Add(new XElement("PropertyGroup", new XElement("DefineConstants", "FEATURE")));
        projectXml.Save(projectPath);
        var projectBytes = await File.ReadAllBytesAsync(projectPath);
        var sourcePath = workspace.GetPath("Contracts", "Calculator.cs");
        var namespaceName = outerNamespace is null ? "Contracts" : $"{outerNamespace}.Contracts";
        var metadataPrefix = global ? "" : namespaceName.Replace("@", "", StringComparison.Ordinal) + ".";
        const string declaration = "public class Calculator { public int Add(int value) => value + 1; }";
        var source = global ? declaration : $"namespace Contracts {{ {declaration} }}";
        if (outerNamespace is not null)
            source = $"namespace {outerNamespaceSource ?? outerNamespace} {{ {source} }}";
        await File.WriteAllTextAsync(sourcePath, source);
        var sourceBytes = await File.ReadAllBytesAsync(sourcePath);
        var unrelatedPath = workspace.GetPath("Contracts", "Unchanged.cs");
        await File.WriteAllTextAsync(unrelatedPath,
            "namespace Contracts { public class Unchanged { public int Value() => 7; } }");
        var unrelatedBytes = await File.ReadAllBytesAsync(unrelatedPath);
        await workspace.LoadAsync();
        var before = WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId);
        var receiving = before.Projects.Single(p => p.Name == "Contracts");
        Assert.IsTrue(LanguageVersionFacts.TryParse(version, out var expected));
        Assert.AreEqual(expected, ((CSharpParseOptions)receiving.ParseOptions!).LanguageVersion);
        await AssertContractsCompilesAsync(before);
        var originalVersion = WorkspaceManager.GetCurrentVersion(workspace.WorkspaceId);

        var store = new CompositePreviewStore();
        var service = new SymbolRefactorService(WorkspaceManager, RefactoringService, EditService,
            new RestructureService(WorkspaceManager, PreviewStore), store, DiRegistrationService,
            Helpers.ForkStorageFixtureBoundary.ValidateAsync);
        using var gate = new WorkspaceExecutionGate(new ExecutionGateOptions(), WorkspaceManager);
        var previewJson = await SymbolRefactorTools.PreviewSplitServiceWithDi(gate, service,
            workspace.WorkspaceId, sourcePath, "Calculator",
            [new SplitServicePartition("CalculatorPart", ["Add"])], null, CancellationToken.None);
        var preview = JsonSerializer.Deserialize<RefactoringPreviewDto>(previewJson,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var token = preview.PreviewToken;
        Assert.IsFalse(string.IsNullOrWhiteSpace(token), previewJson);
        Assert.AreEqual(2, preview.Changes.Count);
        StringAssert.Contains(preview.Changes.Single(change => change.FilePath == sourcePath).UnifiedDiff, "CalculatorPart");
        var entry = store.Retrieve(token, null);
        Assert.IsNotNull(entry);
        Assert.AreEqual(workspace.WorkspaceId, entry.Value.WorkspaceId);
        Assert.AreEqual(originalVersion, entry.Value.WorkspaceVersion);
        var partitionPath = workspace.GetPath("Contracts", "CalculatorPart.cs");
        var partitionDiff = preview.Changes.Single(change => change.FilePath == partitionPath).UnifiedDiff;
        StringAssert.Contains(partitionDiff, "Add(int value)");
        var partitionText = entry.Value.Mutations.Single(m => m.FilePath == partitionPath).UpdatedContent!;
        var parsed = CSharpSyntaxTree.ParseText(partitionText, (CSharpParseOptions)receiving.ParseOptions!, partitionPath);
        var root = (CompilationUnitSyntax)await parsed.GetRootAsync();
        var parseErrors = parsed.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.AreEqual(0, parseErrors.Length, string.Join(Environment.NewLine, parseErrors.Select(d => d.ToString())));
        var pending = before;
        foreach (var mutation in entry.Value.Mutations)
        {
            var existing = pending.Projects.SelectMany(p => p.Documents).SingleOrDefault(d => d.FilePath == mutation.FilePath);
            pending = existing is null
                ? pending.AddDocument(DocumentId.CreateNewId(receiving.Id), Path.GetFileName(mutation.FilePath),
                    Microsoft.CodeAnalysis.Text.SourceText.From(mutation.UpdatedContent!), filePath: mutation.FilePath)
                : pending.WithDocumentText(existing.Id, Microsoft.CodeAnalysis.Text.SourceText.From(mutation.UpdatedContent!));
        }
        await AssertContractsCompilesAsync(pending);
        if (global)
            Assert.IsInstanceOfType<ClassDeclarationSyntax>(root.Members.Single());
        else
        {
            var generatedNamespace = root.Members.Single() as BaseNamespaceDeclarationSyntax;
            Assert.IsNotNull(generatedNamespace);
            Assert.AreEqual(version is "7.3" or "9.0", generatedNamespace is NamespaceDeclarationSyntax);
            Assert.AreEqual(namespaceName, string.Concat(generatedNamespace.Name.DescendantTokens().Select(t => t.Text)));
            if (outerNamespaceSource is null)
                StringAssert.Contains(partitionDiff, $"+namespace {namespaceName}");
        }
        await AssertRuntimeAsync(pending, metadataPrefix);
        CollectionAssert.AreEqual(sourceBytes, await File.ReadAllBytesAsync(sourcePath));
        CollectionAssert.AreEqual(projectBytes, await File.ReadAllBytesAsync(projectPath));
        CollectionAssert.AreEqual(unrelatedBytes, await File.ReadAllBytesAsync(unrelatedPath));
        Assert.IsFalse(File.Exists(partitionPath));
        Assert.AreEqual(originalVersion, WorkspaceManager.GetCurrentVersion(workspace.WorkspaceId));
        Assert.AreSame(before, WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId));

        var orchestrator = new CompositeApplyOrchestrator(WorkspaceManager, store, undoService: UndoService);
        var applyJson = await OrchestrationTools.ApplyComposite(gate, orchestrator, store, token, CancellationToken.None);
        using var result = JsonDocument.Parse(applyJson);
        Assert.IsTrue(result.RootElement.GetProperty("success").GetBoolean(), applyJson);
        await workspace.ReloadAsync();
        var applied = WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId);
        Assert.AreEqual(expected, ((CSharpParseOptions)applied.Projects.Single(p => p.Name == "Contracts").ParseOptions!).LanguageVersion);
        await AssertContractsCompilesAsync(applied);
        await AssertRuntimeAsync(applied, metadataPrefix);
        if (outerNamespaceSource is not null)
        {
            var alternate = WithoutFeature(applied);
            await AssertContractsCompilesAsync(alternate);
            await AssertRuntimeAsync(alternate, metadataPrefix.Replace("Chosen", "Alternate", StringComparison.Ordinal));
        }
        Assert.AreEqual(partitionText, await File.ReadAllTextAsync(partitionPath));
        CollectionAssert.AreEqual(projectBytes, await File.ReadAllBytesAsync(projectPath));
        CollectionAssert.AreEqual(unrelatedBytes, await File.ReadAllBytesAsync(unrelatedPath));
        Assert.IsFalse((await new CompositeApplyOrchestrator(WorkspaceManager, store)
            .ApplyCompositeAsync(token, CompositeAdmission.AdmitAll, CancellationToken.None)).Success);
    }

    [TestMethod]
    [DataRow("#if FEATURE\nnamespace Contracts.Chosen;\n#else\nnamespace Contracts.Alternate;\n#endif\n",
        "Contracts.Chosen.", "Contracts.Alternate.")]
    [DataRow("namespace Contracts\n{\n    extern alias Lib;\n", "Contracts.", "Contracts.")]
    public async Task Partition_CompilesInBothConfigurationsWithItsDirectives(string header, string defined, string alternate)
    {
        var externScoped = header.Contains("extern alias", StringComparison.Ordinal);
        var source = header + "public class Calculator { public int Add(int value) => value + " +
            (externScoped ? "Lib::Library.Value.One" : "1") + "; }\n" + (externScoped ? "}\n" : "");
        await using var workspace = await LoadCalculatorAsync(source);
        var (preview, store, gate) = await PreviewCalculatorAsync(workspace, hostRegistrationFile: null);
        using (gate)
        {
            var applyJson = await OrchestrationTools.ApplyComposite(gate,
                new CompositeApplyOrchestrator(WorkspaceManager, store), store, preview.PreviewToken, CancellationToken.None);
            Assert.IsTrue(JsonSerializer.Deserialize<ApplyResultDto>(applyJson,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!.Success, applyJson);
        }

        await workspace.ReloadAsync();
        var applied = WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId);
        await AssertContractsCompilesAsync(applied);
        await AssertRuntimeAsync(applied, defined);
        var other = WithoutFeature(applied);
        await AssertContractsCompilesAsync(other);
        await AssertRuntimeAsync(other, alternate);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("// header\nusing System;\n")]
    public async Task Partition_PreviewsATypeInsideAWholeFileGuard(string header)
    {
        await using var workspace = await LoadCalculatorAsync(header + "#if FEATURE\nnamespace Contracts.Guarded;\n" +
            "public class Calculator { public int Add(int value) => value + 1; }\n#endif\n");
        var (preview, store, gate) = await PreviewCalculatorAsync(workspace, hostRegistrationFile: null);
        using (gate)
        {
            var applyJson = await OrchestrationTools.ApplyComposite(gate,
                new CompositeApplyOrchestrator(WorkspaceManager, store), store, preview.PreviewToken, CancellationToken.None);
            Assert.IsTrue(JsonSerializer.Deserialize<ApplyResultDto>(applyJson,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!.Success, applyJson);
        }

        await workspace.ReloadAsync();
        var applied = WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId);
        await AssertContractsCompilesAsync(applied);
        await AssertRuntimeAsync(applied, "Contracts.Guarded.");
    }

    [TestMethod]
    public async Task Partition_RefusesNamespaceAncestryThatDiffersByConfiguration()
    {
        await using var workspace = await LoadCalculatorAsync(
            "#if FEATURE\nnamespace Extra {\n#endif\nnamespace Contracts\n{\n" +
            "public class Calculator { public int Add(int value) => value + 1; }\n}\n#if FEATURE\n}\n#endif\n");
        var service = CreateService(new CompositePreviewStore());

        var refusal = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() =>
            service.PreviewSplitServiceWithDiAsync(workspace.WorkspaceId, workspace.GetPath("Contracts", "Calculator.cs"),
                "Calculator", [new SplitServicePartition("CalculatorPart", ["Add"])], null, CancellationToken.None));

        StringAssert.Contains(refusal.Message, "namespace");
        Assert.IsFalse(File.Exists(workspace.GetPath("Contracts", "CalculatorPart.cs")));
    }

    [TestMethod]
    public async Task Partition_OmitsHostRegistrationThatCannotNameAConditionalNamespace()
    {
        await using var workspace = await LoadCalculatorAsync(
            "#if FEATURE\nnamespace Contracts.Chosen;\n#else\nnamespace Contracts.Alternate;\n#endif\n" +
            "public class Calculator { public int Add(int value) => value + 1; }\n",
            "namespace Contracts.Host\n{\n    public interface IRegistry { void AddScoped<T>(); }\n" +
            "    public static class Setup\n    {\n        public static void Run(IRegistry services)\n        {\n" +
            "#if FEATURE\n            services.AddScoped<Contracts.Chosen.Calculator>();\n" +
            "#else\n            services.AddScoped<Contracts.Alternate.Calculator>();\n#endif\n        }\n    }\n}\n");
        var hostPath = workspace.GetPath("Contracts", "Setup.cs");

        var (preview, _, gate) = await PreviewCalculatorAsync(workspace, hostPath);
        gate.Dispose();

        Assert.IsFalse(preview.Changes.Any(change => change.FilePath == hostPath));
        Assert.IsTrue(preview.Warnings!.Any(warning => warning.Contains("conditional", StringComparison.Ordinal)),
            string.Join(Environment.NewLine, preview.Warnings ?? []));
    }

    private async Task<IsolatedWorkspaceScope> LoadCalculatorAsync(string source, string? host = null)
    {
        var workspace = CreateIsolatedWorkspaceCopy();
        AddProjectToCopiedSolution(workspace.RootPath, "Contracts", "net10.0");
        AddProjectToCopiedSolution(workspace.RootPath, "Library", "net10.0");
        await File.WriteAllTextAsync(workspace.GetPath("Library", "Value.cs"),
            "namespace Library { public static class Value { public const int One = 1; } }\n");
        var projectPath = workspace.GetPath("Contracts", "Contracts.csproj");
        var xml = XDocument.Load(projectPath);
        xml.Root!.Add(new XElement("PropertyGroup", new XElement("LangVersion", "14.0"),
            new XElement("Nullable", "disable"), new XElement("ImplicitUsings", "disable"),
            new XElement("DefineConstants", "FEATURE")));
        xml.Root!.Add(new XElement("ItemGroup", new XElement("ProjectReference",
            new XAttribute("Include", @"..\Library\Library.csproj"), new XAttribute("Aliases", "Lib"))));
        xml.Save(projectPath);
        await File.WriteAllTextAsync(workspace.GetPath("Contracts", "Calculator.cs"), source);
        await File.WriteAllTextAsync(workspace.GetPath("Contracts", "Unchanged.cs"),
            "namespace Contracts { public class Unchanged { public int Value() => 7; } }");
        if (host is not null)
            await File.WriteAllTextAsync(workspace.GetPath("Contracts", "Setup.cs"), host);
        await workspace.LoadAsync();
        await AssertContractsCompilesAsync(WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId));
        return workspace;
    }

    private static SymbolRefactorService CreateService(CompositePreviewStore store) =>
        new(WorkspaceManager, RefactoringService, EditService, new RestructureService(WorkspaceManager, PreviewStore),
            store, DiRegistrationService, Helpers.ForkStorageFixtureBoundary.ValidateAsync);

    private async Task<(RefactoringPreviewDto Preview, CompositePreviewStore Store, WorkspaceExecutionGate Gate)>
        PreviewCalculatorAsync(IsolatedWorkspaceScope workspace, string? hostRegistrationFile)
    {
        var store = new CompositePreviewStore();
        var gate = new WorkspaceExecutionGate(new ExecutionGateOptions(), WorkspaceManager);
        var json = await SymbolRefactorTools.PreviewSplitServiceWithDi(gate, CreateService(store), workspace.WorkspaceId,
            workspace.GetPath("Contracts", "Calculator.cs"), "Calculator",
            [new SplitServicePartition("CalculatorPart", ["Add"])], hostRegistrationFile, CancellationToken.None);
        var preview = JsonSerializer.Deserialize<RefactoringPreviewDto>(json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.IsFalse(string.IsNullOrWhiteSpace(preview.PreviewToken), json);
        return (preview, store, gate);
    }

    private static Solution WithoutFeature(Solution solution)
    {
        var project = solution.Projects.Single(p => p.Name == "Contracts");
        var options = (CSharpParseOptions)project.ParseOptions!;
        return solution.WithProjectParseOptions(project.Id,
            options.WithPreprocessorSymbols(options.PreprocessorSymbolNames.Where(name => name != "FEATURE")));
    }

    private static async Task AssertContractsCompilesAsync(Solution solution)
    {
        var compilation = (await solution.Projects.Single(p => p.Name == "Contracts").GetCompilationAsync())!;
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.AreEqual(0, errors.Length, string.Join(Environment.NewLine, errors.Select(d => d.ToString())));
        Assert.IsNotNull(compilation.GetTypeByMetadataName("Contracts.Unchanged"));
    }

    private static async Task AssertRuntimeAsync(Solution solution, string metadataPrefix)
    {
        var compilation = (await solution.Projects.Single(p => p.Name == "Contracts").GetCompilationAsync())!;
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        Assert.IsTrue(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));
        stream.Position = 0;
        var loadContext = new AssemblyLoadContext("SplitService_" + Guid.NewGuid().ToString("N"), true);
        try
        {
            var assembly = loadContext.LoadFromStream(stream);
            var part = Activator.CreateInstance(assembly.GetType(metadataPrefix + "CalculatorPart", true)!)!;
            var facade = Activator.CreateInstance(assembly.GetType(metadataPrefix + "Calculator", true)!, part)!;
            Assert.AreEqual(42, facade.GetType().GetMethod("Add")!.Invoke(facade, [41]));
            var unrelated = Activator.CreateInstance(assembly.GetType("Contracts.Unchanged", true)!)!;
            Assert.AreEqual(7, unrelated.GetType().GetMethod("Value")!.Invoke(unrelated, null));
        }
        finally
        {
            loadContext.Unload();
        }
    }
}
