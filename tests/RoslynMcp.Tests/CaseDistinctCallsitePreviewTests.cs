using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// Callsite counts must be keyed by document identity, not by an unconditionally
/// case-insensitive file path. The solution is built in memory so two documents whose paths
/// differ only by case exist on every OS; the old path-keyed grouping collapsed them into one
/// <see cref="CallsiteUpdateDto"/> wherever the comparer was case-insensitive.
/// </summary>
[TestClass]
public sealed class CaseDistinctCallsitePreviewTests
{
    private const string WorkspaceId = "case-distinct-callsites";

    [TestMethod]
    public async Task ReplaceInvocation_CaseDistinctCallerDocuments_RespectPhysicalIdentity()
    {
        var (solution, upperPath, lowerPath) = BuildSolution(
            "public static class Target { public static int Old(int value) => value; public static int New(int value) => value; }");
        var service = new BulkRefactoringService(CreateWorkspace(solution), new PreviewStore(), new PassThroughCompilationCache());

        if (OperatingSystem.IsWindows())
        {
            // These in-memory documents cannot both be written: their paths name one physical file,
            // but their distinct source text produces incompatible edits.
            var refusal = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() =>
                service.PreviewReplaceInvocationAsync(
                    WorkspaceId, "Target.Old(int)", "Target.New(int)", null, CancellationToken.None));
            StringAssert.Contains(refusal.Message, "divergent preview diffs");
            return;
        }

        var preview = await service.PreviewReplaceInvocationAsync(
            WorkspaceId, "Target.Old(int)", "Target.New(int)", null, CancellationToken.None);
        AssertSeparateEntries(preview, upperPath, lowerPath);
    }

    [TestMethod]
    public async Task ParameterObject_CaseDistinctCallerDocuments_RespectPhysicalIdentity()
    {
        var (solution, upperPath, lowerPath) = BuildSolution(
            "public static class Target { public static int Sum(int a, int b) => a + b; }",
            callExpression: "Target.Sum(1, 2)");

        if (OperatingSystem.IsWindows())
        {
            // One physical file with two different texts: no single write can satisfy both owners.
            await AssertDivergentRefusalAsync(() => PreviewParameterObjectAsync(solution));
            return;
        }

        AssertSeparateEntries(await PreviewParameterObjectAsync(solution), upperPath, lowerPath);
    }

    [TestMethod]
    public async Task ParameterObject_LinkedOwnerThatCannotSeeTheRecord_IsRefused()
    {
        // Second owns its own Target, so its copy of Caller.cs is not a callsite and cannot name the new record.
        var (solution, _) = BuildSharedFileSolution(
            "public static class Caller { public static int Run() => Target.Sum(1, 2); }",
            secondReferencesFirst: false);

        var refusal = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(
            () => PreviewParameterObjectAsync(solution));

        StringAssert.Contains(refusal.Message, "CS0400");
        StringAssert.Contains(refusal.Message, "Second");
    }

    [TestMethod]
    public async Task ParameterObject_MultiTargetCallUnderOneSymbol_PublishesOneTextPerPhysicalFile()
    {
        // Two projects with one project-file path are the multi-target shape: both own Target.cs and Caller.cs,
        // and only First compiles the call, so Second's copies are reached by propagation alone.
        var (solution, _) = BuildSharedFileSolution(
            "public static class Caller {\n#if FIRST\n    public static int Run() => Target.Sum(1, 2);\n#endif\n}",
            secondReferencesFirst: false, multiTarget: true);
        var store = new PreviewStore();
        var service = new ParameterObjectService(CreateWorkspace(solution), store);

        var preview = await service.PreviewParameterObjectAsync(
            WorkspaceId,
            SymbolLocator.ByMetadataName("Target.Sum"),
            new ParameterObjectPreviewRequest(["a", "b"], "SumArgs"),
            CancellationToken.None);

        CollectionAssert.AreEquivalent(
            new[] { "Target.cs", "Caller.cs", "SumArgs.cs" },
            preview.Changes.Select(change => Path.GetFileName(change.FilePath)).ToArray());
        await AssertOwnersAgreeAsync(store.Retrieve(preview.PreviewToken)!.Value.ModifiedSolution, "SumArgs");
    }

    [TestMethod]
    public async Task ParameterObject_LinkedOwnersRewrittenDifferently_IsRefused()
    {
        var (solution, _) = BuildSharedFileSolution(
            "public static class Caller {\n#if FIRST\n    public static int Run() => Target.Sum(1, 2);\n" +
            "#else\n    public static int Run() => Target.Sum(3, 4);\n#endif\n}",
            secondReferencesFirst: true);

        await AssertDivergentRefusalAsync(() => PreviewParameterObjectAsync(solution));
    }

    [TestMethod]
    public async Task ParameterObject_RecordPathMappedByAnotherProject_IsRefused()
    {
        var (solution, root) = BuildSharedFileSolution(
            "public static class Caller { public static int Run() => Target.Sum(1, 2); }",
            secondReferencesFirst: true);
        var second = solution.Projects.Single(project => project.Name == "Second");
        var occupied = solution.AddDocument(DocumentId.CreateNewId(second.Id), "SumArgs.cs",
            SourceText.From("public sealed class Unrelated;"), filePath: Path.Combine(root, "SumArgs.cs"));

        var refusal = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(
            () => PreviewParameterObjectAsync(occupied));

        StringAssert.Contains(refusal.Message, "already exists at the DTO destination");
    }

    [TestMethod]
    [DataRow("restructure")]
    [DataRow("string-literal")]
    public async Task SyntaxRewrite_ScopedToOneLinkedOwner_UpdatesEveryOwnerOnce(string route)
    {
        var (solution, _) = BuildSharedFileSolution(
            "public static class Caller { public static string Run(int value) => string.Concat((value + 0).ToString(), \"magic\"); }",
            secondReferencesFirst: true);
        var store = new PreviewStore();
        var scope = new RestructureScope(null, "First");

        var preview = route == "restructure"
            ? await new RestructureService(CreateWorkspace(solution), store).PreviewRestructureAsync(
                WorkspaceId, "__x__ + 0", "__x__", scope, CancellationToken.None)
            : await new StringLiteralReplaceService(CreateWorkspace(solution), store).PreviewReplaceAsync(
                WorkspaceId, [new StringLiteralReplacementDto("magic", "string.Empty")], scope, CancellationToken.None);

        Assert.HasCount(1, preview.Changes);
        await AssertOwnersAgreeAsync(
            store.Retrieve(preview.PreviewToken)!.Value.ModifiedSolution,
            route == "restructure" ? "(value).ToString()" : "string.Empty");
    }

    [TestMethod]
    public async Task BulkReplaceType_LinkedOwnerThatCannotSeeTheNewType_RefusesWithGuidance()
    {
        // Break it guards: only the project that declares the replacement is compiled, and the apply breaks
        // the other project that compiles the rewritten file.
        var (solution, root) = BuildSharedFileSolution(
            "public static class Caller { public static void Take(OldArg value) { } }",
            secondReferencesFirst: false);
        const string oldArg = "public sealed class OldArg { }";
        foreach (var project in solution.Projects.ToArray())
        {
            solution = solution.AddDocument(DocumentId.CreateNewId(project.Id), "OldArg.cs",
                SourceText.From(oldArg), filePath: Path.Combine(root, "OldArg.cs"));
        }

        var first = solution.Projects.Single(project => project.Name == "First").Id;
        solution = solution.AddDocument(DocumentId.CreateNewId(first), "NewArg.cs",
            SourceText.From("public sealed class NewArg { }"), filePath: Path.Combine(root, "NewArg.cs"));
        var service = new BulkRefactoringService(CreateWorkspace(solution), new PreviewStore(), new PassThroughCompilationCache());

        var preview = await service.PreviewBulkReplaceTypeAsync(
            WorkspaceId, "OldArg", "NewArg", "parameters", CancellationToken.None);

        Assert.AreEqual(string.Empty, preview.PreviewToken);
        Assert.IsNotNull(preview.GuidanceMessage);
        StringAssert.Contains(preview.GuidanceMessage, "CS0246");
        StringAssert.Contains(preview.GuidanceMessage, "Second");
    }

    private static Task<RefactoringPreviewDto> PreviewParameterObjectAsync(Solution solution) =>
        new ParameterObjectService(CreateWorkspace(solution), new PreviewStore()).PreviewParameterObjectAsync(
            WorkspaceId,
            SymbolLocator.ByMetadataName("Target.Sum"),
            new ParameterObjectPreviewRequest(["a", "b"], "SumArgs"),
            CancellationToken.None);

    private static async Task AssertDivergentRefusalAsync(Func<Task> preview)
    {
        var refusal = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(preview);
        StringAssert.Contains(refusal.Message, "divergent composite mutations");
    }

    /// <summary>Every physical file has one text across its owners, and the shared caller carries the rewrite.</summary>
    private static async Task AssertOwnersAgreeAsync(Solution solution, string expectedInCaller)
    {
        foreach (var group in solution.Projects.SelectMany(project => project.Documents).GroupBy(document => document.FilePath!))
        {
            var texts = new List<string>();
            foreach (var document in group)
                texts.Add((await document.GetTextAsync()).ToString());
            Assert.ContainsSingle(texts.Distinct(), $"Owners of '{Path.GetFileName(group.Key)}' disagree.");
            if (Path.GetFileName(group.Key) == "Caller.cs")
            {
                Assert.HasCount(2, texts);
                StringAssert.Contains(texts[0], expectedInCaller);
            }
        }
    }

    /// <summary>
    /// Projects First (symbol FIRST) and Second own one physical Caller.cs. Second sees Target through a project
    /// reference, or compiles its own copy of Target.cs: a separate file, or the same file when multi-target.
    /// </summary>
    private static (Solution Solution, string Root) BuildSharedFileSolution(
        string callerSource, bool secondReferencesFirst, bool multiTarget = false)
    {
        const string target = "public static class Target { public static int Sum(int a, int b) => a + b; }";
        var root = Path.Combine(Path.GetTempPath(), "shared-" + Guid.NewGuid().ToString("N"));
        var callerPath = Path.Combine(root, "Caller.cs");
        var targetPath = Path.Combine(root, "Target.cs");
        var reference = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);
        var first = ProjectId.CreateNewId();
        var second = ProjectId.CreateNewId();
        var solution = new AdhocWorkspace().CurrentSolution
            .AddProject(ProjectInfo.Create(first, VersionStamp.Create(), "First", "First", LanguageNames.CSharp,
                filePath: Path.Combine(root, "First.csproj"), compilationOptions: options,
                parseOptions: new CSharpParseOptions(preprocessorSymbols: ["FIRST"]), metadataReferences: [reference]))
            .AddProject(ProjectInfo.Create(second, VersionStamp.Create(), "Second", "Second", LanguageNames.CSharp,
                filePath: Path.Combine(root, multiTarget ? "First.csproj" : "Second.csproj"), compilationOptions: options,
                metadataReferences: [reference],
                projectReferences: secondReferencesFirst ? [new ProjectReference(first)] : []))
            .AddDocument(DocumentId.CreateNewId(first), "Target.cs", SourceText.From(target), filePath: targetPath)
            .AddDocument(DocumentId.CreateNewId(first), "Caller.cs", SourceText.From(callerSource), filePath: callerPath)
            .AddDocument(DocumentId.CreateNewId(second), "Caller.cs", SourceText.From(callerSource), filePath: callerPath);
        if (!secondReferencesFirst)
        {
            solution = solution.AddDocument(DocumentId.CreateNewId(second), "Target.cs", SourceText.From(target),
                filePath: multiTarget ? targetPath : Path.Combine(root, "SecondTarget.cs"));
        }

        return (solution, root);
    }

    private static void AssertSeparateEntries(RefactoringPreviewDto preview, string upperPath, string lowerPath)
    {
        var updates = preview.CallsiteUpdates;
        Assert.IsNotNull(updates);
        if (OperatingSystem.IsWindows())
        {
            // One physical file on Windows: the two documents aggregate into a single entry.
            Assert.HasCount(1, updates);
            Assert.AreEqual(2, updates[0].CallsiteCount);
            return;
        }

        Assert.HasCount(2, updates);
        CollectionAssert.AreEquivalent(
            new[] { upperPath, lowerPath },
            updates.Select(update => update.FilePath).ToArray());
        Assert.IsTrue(updates.All(update => update.CallsiteCount == 1));
    }

    [TestMethod]
    public async Task ReplaceInvocation_LinkedDocument_AggregatesOneEntryPerPhysicalFile()
    {
        var (solution, callerPath) = BuildLinkedSolution(
            "public static class Target { public static int Old(int value) => value; public static int New(int value) => value; }",
            "Target.Old(1)");
        var service = new BulkRefactoringService(CreateWorkspace(solution), new PreviewStore(), new PassThroughCompilationCache());

        var preview = await service.PreviewReplaceInvocationAsync(
            WorkspaceId, "Target.Old(int)", "Target.New(int)", null, CancellationToken.None);

        AssertSingleLinkedEntry(preview, callerPath);
    }

    [TestMethod]
    public async Task ParameterObject_LinkedDocument_AggregatesOneEntryPerPhysicalFile()
    {
        var (solution, callerPath) = BuildLinkedSolution(
            "public static class Target { public static int Sum(int a, int b) => a + b; }",
            "Target.Sum(1, 2)");
        var service = new ParameterObjectService(CreateWorkspace(solution), new PreviewStore());

        var preview = await service.PreviewParameterObjectAsync(
            WorkspaceId,
            SymbolLocator.ByMetadataName("Target.Sum"),
            new ParameterObjectPreviewRequest(["a", "b"], "SumArgs"),
            CancellationToken.None);

        AssertSingleLinkedEntry(preview, callerPath);
    }

    private static void AssertSingleLinkedEntry(RefactoringPreviewDto preview, string callerPath)
    {
        Assert.ContainsSingle(preview.Changes.Where(change => change.FilePath == callerPath),
            "One physical file gets one diff.");
        var updates = preview.CallsiteUpdates;
        Assert.IsNotNull(updates);
        Assert.HasCount(1, updates, "A file linked into two projects is one physical file.");
        Assert.AreEqual(callerPath, updates[0].FilePath);
        Assert.AreEqual(2, updates[0].CallsiteCount, "Both project documents' callsites are summed.");
    }

    private static (Solution Solution, string CallerPath) BuildLinkedSolution(string targetSource, string callExpression)
    {
        var root = Path.Combine(Path.GetTempPath(), "linked-" + Guid.NewGuid().ToString("N"));
        var callerPath = Path.Combine(root, "Caller.cs");
        var callerSource = SourceText.From(
            $"public static class Caller {{ public static int Run() => {callExpression}; }}");
        var reference = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var first = ProjectId.CreateNewId();
        var second = ProjectId.CreateNewId();
        var solution = new AdhocWorkspace().CurrentSolution
            .AddProject(ProjectInfo.Create(first, VersionStamp.Create(), "First", "First", LanguageNames.CSharp,
                filePath: Path.Combine(root, "First.csproj"), metadataReferences: [reference]))
            .AddProject(ProjectInfo.Create(second, VersionStamp.Create(), "Second", "Second", LanguageNames.CSharp,
                filePath: Path.Combine(root, "Second.csproj"), metadataReferences: [reference],
                projectReferences: [new ProjectReference(first)]))
            .AddDocument(DocumentId.CreateNewId(first), "Target.cs",
                SourceText.From(targetSource), filePath: Path.Combine(root, "Target.cs"))
            .AddDocument(DocumentId.CreateNewId(first), "Caller.cs", callerSource, filePath: callerPath)
            .AddDocument(DocumentId.CreateNewId(second), "Caller.cs", callerSource, filePath: callerPath);
        return (solution, callerPath);
    }

    private static (Solution Solution, string UpperPath, string LowerPath) BuildSolution(
        string targetSource,
        string callExpression = "Target.Old(1)")
    {
        var root = Path.Combine(Path.GetTempPath(), "case-distinct-" + Guid.NewGuid().ToString("N"));
        var upperPath = Path.Combine(root, "Caller.cs");
        var lowerPath = Path.Combine(root, "caller.cs");
        var projectId = ProjectId.CreateNewId();
        var solution = new AdhocWorkspace().CurrentSolution
            .AddProject(ProjectInfo.Create(
                projectId, VersionStamp.Create(), "CaseProject", "CaseProject", LanguageNames.CSharp,
                filePath: Path.Combine(root, "CaseProject.csproj"),
                metadataReferences: [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]))
            .AddDocument(DocumentId.CreateNewId(projectId), "Target.cs",
                SourceText.From(targetSource), filePath: Path.Combine(root, "Target.cs"))
            .AddDocument(DocumentId.CreateNewId(projectId), "Caller.cs",
                SourceText.From($"public static class UpperCaller {{ public static int Run() => {callExpression}; }}"),
                filePath: upperPath)
            .AddDocument(DocumentId.CreateNewId(projectId), "caller.cs",
                SourceText.From($"public static class LowerCaller {{ public static int Run() => {callExpression}; }}"),
                filePath: lowerPath);
        return (solution, upperPath, lowerPath);
    }

    private static FailClosedWorkspaceManagerStub CreateWorkspace(Solution solution) => new()
    {
        GetCurrentSolutionHandler = _ => solution,
        GetCurrentVersionHandler = _ => 1,
    };

    private sealed class PassThroughCompilationCache : ICompilationCache
    {
        public Task<Compilation?> GetCompilationAsync(string workspaceId, Project project, CancellationToken ct) =>
            project.GetCompilationAsync(ct);

        public Task<CompilationWithAnalyzers?> GetCompilationWithAnalyzersAsync(
            string workspaceId, Project project, CancellationToken ct) => throw new NotSupportedException();

        public bool IsLiveSolution(string workspaceId, Solution solution) => throw new NotSupportedException();

        public void Invalidate(string workspaceId) => throw new NotSupportedException();
    }
}
