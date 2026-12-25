using System.Xml.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Host.Stdio.Tools;
using RoslynMcp.Roslyn.Helpers;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// Package mutation tools follow the evaluated central package policy and edit the file that
/// authored the active declaration.
/// </summary>
[TestClass]
public sealed class CentralPackageMutationPolicyTests : TestBase
{
    private const string CpmOn = "<PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>";

    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    // Breaks when Version= follows the raw Directory.Packages.props instead of the target's evaluated policy.
    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task AddPackageReference_Version_Follows_The_Evaluated_Policy(bool centralFromBuildProps, bool expectsVersion)
    {
        await using var fixture = await CpmTree.CreateAsync(centralFromBuildProps
            ? [("Directory.Build.props", Props(CpmOn)), ("App/App.csproj", Project())]
            : [
                ("Directory.Packages.props", Props(CpmOn)),
                ("App/App.csproj", Project(properties: "<ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>")),
            ]);

        var preview = await ProjectMutationService.PreviewAddPackageReferenceAsync(
            fixture.Id, new AddPackageReferenceDto("App", "Some.Package", "1.0.0"), CancellationToken.None);
        await ApplyAsync(preview);

        var reference = fixture.Elements("App/App.csproj", "PackageReference").Single();
        Assert.AreEqual(expectsVersion ? "1.0.0" : null, (string?)reference.Attribute("Version"));
    }

    // Breaks when a version declared in an imported file still produces the "add it" warning.
    [TestMethod]
    public async Task AddPackageReference_Version_Declared_In_An_Import_Does_Not_Warn()
    {
        await using var fixture = await CpmTree.CreateAsync(
            ("Directory.Packages.props", Props(CpmOn + "<Import Project=\"eng/Versions.props\" />")),
            ("eng/Versions.props", Props(Versions(("Some.Package", "1.0.0")))),
            ("App/App.csproj", Project()));

        var preview = await ProjectMutationService.PreviewAddPackageReferenceAsync(
            fixture.Id, new AddPackageReferenceDto("App", "Some.Package", "1.0.0"), CancellationToken.None);

        Assert.AreEqual(string.Empty, Warnings(preview));
    }

    // Breaks when removal cannot reach an imported owner, or the consumer scan moves with the edit.
    [TestMethod]
    public async Task RemoveCentralVersion_Edits_The_Imported_Owner_And_Scans_Beside_The_Root()
    {
        await using var fixture = await CpmTree.CreateAsync(
            ("Directory.Packages.props", Props(CpmOn + "<Import Project=\"eng/Versions.props\" />")),
            ("eng/Versions.props", Props(Versions(("Some.Package", "1.0.0"), ("Kept.Package", "1.0.0")))),
            ("App/App.csproj", Project()),
            ("Outside/Outside.csproj", Project(references: "Some.Package")));

        var preview = await RemoveAsync(fixture, "Some.Package");
        await ApplyAsync(preview);

        Assert.AreEqual("Kept.Package", (string?)fixture.Elements("eng/Versions.props", "PackageVersion").Single().Attribute("Include"));
        StringAssert.Contains(Warnings(preview), "Outside.csproj");
    }

    // Breaks when one of two conditional declarations is removed silently.
    [TestMethod]
    public async Task RemoveCentralVersion_Conditional_Pair_Returns_Guidance_And_No_Token()
    {
        var props = Props(CpmOn +
            "<ItemGroup Condition=\"'$(Configuration)' == 'Release'\"><PackageVersion Include=\"Some.Package\" Version=\"2.0.0\" /></ItemGroup>" +
            "<ItemGroup Condition=\"'$(Configuration)' != 'Release'\"><PackageVersion Include=\"Some.Package\" Version=\"1.0.0\" /></ItemGroup>");
        await using var fixture = await CpmTree.CreateAsync(("Directory.Packages.props", props), ("App/App.csproj", Project()));

        var preview = await RemoveAsync(fixture, "Some.Package");

        Assert.AreEqual(string.Empty, preview.PreviewToken);
        Assert.AreEqual(0, preview.Changes.Count);
        StringAssert.Contains(preview.GuidanceMessage ?? string.Empty, "Directory.Packages.props");
    }

    // Breaks when a project that cannot be evaluated fails the call or is skipped without a warning.
    [TestMethod]
    public async Task RemoveCentralVersion_Unevaluable_Project_Warns_And_Still_Previews()
    {
        await using var fixture = await CpmTree.CreateAsync(
            ("Directory.Packages.props", Props(CpmOn + Versions(("Some.Package", "1.0.0")))),
            ("App/App.csproj", Project()),
            ("Broken/Broken.csproj", Project()));
        fixture.Write("Broken/Broken.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><Import Project=\"missing.props\" /></Project>");

        var preview = await RemoveAsync(fixture, "Some.Package");

        Assert.AreNotEqual(string.Empty, preview.PreviewToken);
        StringAssert.Contains(Warnings(preview), "Project 'Broken' could not be evaluated; central package ownership was not checked for it.");
    }

    // Breaks when consumers of an owner that is not Directory.Packages.props go unreported.
    [TestMethod]
    [DataRow(null)]
    [DataRow("eng/X.props")]
    [DataRow("eng/Directory.Packages.props")]
    public async Task RemoveCentralVersion_Other_Owner_Files_Still_Report_Consumers(string? relocatedProps)
    {
        var declaration = CpmOn + Versions(("Some.Package", "1.0.0"));
        (string, string)[] owner = relocatedProps is null
            ? [("Directory.Build.props", Props(declaration))]
            : [("Directory.Build.props", RelocateTo(relocatedProps)), (relocatedProps, Props(declaration))];
        await using var fixture = await CpmTree.CreateAsync(
            relocatedProps is null ? "App/App.csproj" : null,
            [.. owner, ("App/App.csproj", Project()), ("Outside/Outside.csproj", Project(references: "Some.Package"))]);

        var preview = await RemoveAsync(fixture, "Some.Package");

        StringAssert.Contains(Warnings(preview), "Outside.csproj");
        Assert.AreEqual(relocatedProps is not null, Warnings(preview).Contains("were searched only under", StringComparison.Ordinal));
    }

    // Breaks when an enabled workspace without the id throws instead of answering "not found".
    [TestMethod]
    public async Task RemoveCentralVersion_Enabled_By_Build_Props_And_Absent_Id_Is_Not_Found()
    {
        await using var fixture = await CpmTree.CreateAsync(("Directory.Build.props", Props(CpmOn)), ("App/App.csproj", Project()));

        var preview = await RemoveAsync(fixture, "Some.Package");

        Assert.AreEqual(string.Empty, preview.PreviewToken);
        StringAssert.Contains(preview.Description, "was not found");
    }

    // Breaks when add_central reads the policy from Directory.Packages.props alone.
    [TestMethod]
    public async Task AddCentralVersion_Enabled_By_Build_Props_Adds_To_Packages_Props()
    {
        await using var fixture = await CpmTree.CreateAsync(
            ("Directory.Build.props", Props(CpmOn)),
            ("Directory.Packages.props", Props(string.Empty)),
            ("App/App.csproj", Project()));

        var preview = await AddCentralAsync(fixture, "Some.Package");
        await ApplyAsync(preview);

        Assert.AreEqual(1, fixture.Elements("Directory.Packages.props", "PackageVersion").Count());
    }

    // Breaks when an id declared in an imported file is added a second time.
    [TestMethod]
    public async Task AddCentralVersion_Declared_In_An_Import_Is_Refused()
    {
        await using var fixture = await CpmTree.CreateAsync(
            ("Directory.Packages.props", Props(CpmOn + "<Import Project=\"eng/Versions.props\" />")),
            ("eng/Versions.props", Props(Versions(("Some.Package", "1.0.0")))),
            ("App/App.csproj", Project()));

        var refusal = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() => AddCentralAsync(fixture, "Some.Package"));

        StringAssert.Contains(refusal.Message, "already exists");
    }

    // Breaks when a new item lands in a conditional ItemGroup.
    [TestMethod]
    public async Task AddCentralVersion_Skips_A_Conditional_ItemGroup()
    {
        await using var fixture = await CpmTree.CreateAsync(
            ("Directory.Packages.props", Props(CpmOn +
                "<ItemGroup Condition=\"'$(Configuration)' == 'Release'\"><PackageVersion Include=\"Other.Package\" Version=\"1.0.0\" /></ItemGroup>")),
            ("App/App.csproj", Project()));

        await ApplyAsync(await AddCentralAsync(fixture, "Some.Package"));

        var added = fixture.Elements("Directory.Packages.props", "PackageVersion")
            .Single(element => (string?)element.Attribute("Include") == "Some.Package");
        Assert.IsNull(added.Parent!.Attribute("Condition"));
    }

    // Breaks when migration edits the nearest file while the old entry lives in an import.
    [TestMethod]
    public async Task MigratePackage_Edits_The_Imported_Owner()
    {
        await using var fixture = await CpmTree.CreateAsync(
            ("Directory.Packages.props", Props(CpmOn + "<Import Project=\"eng/Versions.props\" />")),
            ("eng/Versions.props", Props(Versions(("Old.Package", "1.0.0")))),
            ("App/App.csproj", Project(references: "Old.Package")));

        await ApplyCompositeAsync(await MigrateAsync(fixture));

        var moved = fixture.Elements("eng/Versions.props", "PackageVersion").Single();
        Assert.AreEqual("New.Package", (string?)moved.Attribute("Include"));
        Assert.AreEqual(0, fixture.Elements("Directory.Packages.props", "PackageVersion").Count());
    }

    // Breaks when migration removes one variant of a conditionally declared old version.
    [TestMethod]
    public async Task MigratePackage_Old_Entry_Declared_Twice_Is_Kept_With_A_Warning()
    {
        await using var fixture = await CpmTree.CreateAsync(
            ("Directory.Packages.props", Props(CpmOn +
                "<ItemGroup Condition=\"'$(Configuration)' == 'Release'\"><PackageVersion Include=\"Old.Package\" Version=\"2.0.0\" /></ItemGroup>" +
                "<ItemGroup Condition=\"'$(Configuration)' != 'Release'\"><PackageVersion Include=\"Old.Package\" Version=\"1.0.0\" /></ItemGroup>")),
            ("App/App.csproj", Project(references: "Old.Package")));

        var preview = await MigrateAsync(fixture);
        await ApplyCompositeAsync(preview);

        var ids = fixture.Elements("Directory.Packages.props", "PackageVersion")
            .Select(element => (string?)element.Attribute("Include")).ToArray();
        Assert.AreEqual(2, ids.Count(id => id == "Old.Package"));
        Assert.AreEqual(1, ids.Count(id => id == "New.Package"));
        StringAssert.Contains(Warnings(preview), "Kept central PackageVersion 'Old.Package'");
    }

    // Breaks when setting Version= on the Include cannot change the effective version.
    [TestMethod]
    public async Task MigratePackage_New_Id_Overridden_By_An_Imported_Update_Is_Refused()
    {
        await using var fixture = await CpmTree.CreateAsync(
            ("Directory.Packages.props", Props(CpmOn + Versions(("Old.Package", "1.0.0"), ("New.Package", "1.0.0")) +
                "<Import Project=\"eng/Updates.props\" />")),
            ("eng/Updates.props", Props("<ItemGroup><PackageVersion Update=\"New.Package\" Version=\"2.0.0\" /></ItemGroup>")),
            ("App/App.csproj", Project(references: "Old.Package")));

        await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() => MigrateAsync(fixture));
    }

    // Breaks when a migrated project is left without a central version for the new id.
    [TestMethod]
    public async Task MigratePackage_New_Id_Visible_To_Only_One_Props_Tree_Is_Refused()
    {
        await using var fixture = await CpmTree.CreateAsync(
            ("src/Directory.Packages.props", Props(CpmOn + Versions(("Old.Package", "1.0.0")))),
            ("src/App/App.csproj", Project(references: "Old.Package")),
            ("tests/Directory.Packages.props", Props(CpmOn + Versions(("Old.Package", "1.0.0"), ("New.Package", "3.0.0")))),
            ("tests/Specs/Specs.csproj", Project(references: "Old.Package")));

        await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() => MigrateAsync(fixture));
    }

    // Breaks when a target that no longer evaluates is treated as not centrally managed.
    [TestMethod]
    public async Task AddPackageReference_Unevaluable_Target_Uses_The_Authored_Policy()
    {
        await using var fixture = await CpmTree.CreateAsync(
            ("Directory.Packages.props", Props(CpmOn)),
            ("App/App.csproj", Project()));
        Task<RefactoringPreviewDto> AddAsync() => ProjectMutationService.PreviewAddPackageReferenceAsync(
            fixture.Id, new AddPackageReferenceDto("App", "Some.Package", "1.0.0"), CancellationToken.None);
        // The first call caches the items evaluation; the broken import then fails only the policy read.
        await AddAsync();
        fixture.Write("App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><Import Project=\"missing.props\" /></Project>");

        await ApplyAsync(await AddAsync());

        Assert.IsNull(fixture.Elements("App/App.csproj", "PackageReference").Single().Attribute("Version"));
    }

    // Breaks when add_central picks one of several props trees.
    [TestMethod]
    public async Task AddCentralVersion_Split_Props_Trees_Are_Refused()
    {
        await using var fixture = await CpmTree.CreateAsync(
            ("src/Directory.Packages.props", Props(CpmOn)),
            ("src/App/App.csproj", Project()),
            ("tests/Directory.Packages.props", Props(CpmOn)),
            ("tests/Specs/Specs.csproj", Project()));

        var refusal = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() => AddCentralAsync(fixture, "Some.Package"));

        StringAssert.Contains(refusal.Message, "different files");
    }

    // Breaks when an opted-out project's props file moves the write away from the one central file.
    [TestMethod]
    public async Task AddCentralVersion_Ignores_The_Props_File_Of_An_Opted_Out_Tree()
    {
        await using var fixture = await CpmTree.CreateAsync(
            ("src/Directory.Packages.props", Props(CpmOn)),
            ("src/App/App.csproj", Project()),
            ("samples/Directory.Packages.props", Props(string.Empty)),
            ("samples/Demo/Demo.csproj", Project()));

        await ApplyAsync(await AddCentralAsync(fixture, "Some.Package"));

        Assert.AreEqual(1, fixture.Elements("src/Directory.Packages.props", "PackageVersion").Count());
    }

    // Breaks when migration removes an entry whose consumers it could not search for.
    [TestMethod]
    [DataRow("eng/X.props")]
    [DataRow("eng/Directory.Packages.props")]
    public async Task MigratePackage_Keeps_The_Old_Entry_When_Consumer_Reach_Is_Unknown(string relocatedProps)
    {
        await using var fixture = await CpmTree.CreateAsync(
            ("Directory.Build.props", RelocateTo(relocatedProps)),
            (relocatedProps, Props(CpmOn + Versions(("Old.Package", "1.0.0")))),
            ("App/App.csproj", Project(references: "Old.Package")));

        var preview = await MigrateAsync(fixture);
        await ApplyCompositeAsync(preview);

        CollectionAssert.AreEquivalent(
            new[] { "Old.Package", "New.Package" },
            fixture.Elements(relocatedProps, "PackageVersion").Select(element => (string)element.Attribute("Include")!).ToArray());
        StringAssert.Contains(Warnings(preview), "were searched only under");
    }

    // Breaks when a declaration above the sanctioned root is opened, diffed or has its tree scanned.
    [TestMethod]
    public async Task RemoveCentralVersion_Owner_Above_The_Sanctioned_Root_Is_Not_Opened()
    {
        await using var fixture = await CpmTree.CreateAsync(
            "repo/App/App.csproj",
            [("Directory.Build.props", Props(CpmOn + Versions(("Some.Package", "1.0.0")))), ("repo/App/App.csproj", Project())]);

        await Assert.ThrowsExactlyAsync<FileNotFoundException>(() => ServiceBoundTo(fixture, "repo")
            .PreviewRemoveCentralPackageVersionAsync(fixture.Id, new RemoveCentralPackageVersionDto("Some.Package"), CancellationToken.None));
    }

    // Breaks when an in-root declaration lets the props file above the root have its tree scanned.
    [TestMethod]
    public async Task RemoveCentralVersion_Props_Above_The_Sanctioned_Root_Are_Not_Scanned()
    {
        await using var fixture = await CpmTree.CreateAsync(
            "repo/App/App.csproj",
            [
                ("Directory.Packages.props", Props(CpmOn + "<Import Project=\"repo/Versions.props\" />")),
                ("repo/Versions.props", Props(Versions(("Some.Package", "1.0.0")))),
                ("repo/App/App.csproj", Project()),
                ("Outside/Outside.csproj", Project(references: "Some.Package")),
            ]);

        var preview = await ServiceBoundTo(fixture, "repo").PreviewRemoveCentralPackageVersionAsync(
            fixture.Id, new RemoveCentralPackageVersionDto("Some.Package"), CancellationToken.None);

        Assert.IsFalse(Warnings(preview).Contains("Outside.csproj", StringComparison.Ordinal), Warnings(preview));
        StringAssert.Contains(Warnings(preview), "were searched only under");
    }

    // Breaks when a props file above the root that does not itself enable CPM is read for edits or scanned.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task MigratePackage_Props_Above_The_Sanctioned_Root_Are_Not_Scanned_Or_Edited(bool declaredAbove)
    {
        await using var fixture = await CpmTree.CreateAsync("repo/App/App.csproj", AboveRootProps("Old.Package", declaredAbove));
        var orchestrator = new PackageMigrationOrchestrator(
            WorkspaceManager, new CompositePreviewStore(), BoundaryAt(fixture, "repo"));
        Task<RefactoringPreviewDto> PreviewAsync() => orchestrator.PreviewMigratePackageAsync(
            fixture.Id, "Old.Package", "New.Package", "2.5.0", CancellationToken.None);

        if (declaredAbove)
        {
            var refusal = await Assert.ThrowsExactlyAsync<ArgumentException>(PreviewAsync);
            StringAssert.Contains(refusal.Message, "sanctioned-root boundary");
            return;
        }

        var preview = await PreviewAsync();

        Assert.IsFalse(Warnings(preview).Contains("Outside.csproj", StringComparison.Ordinal), Warnings(preview));
        StringAssert.Contains(Warnings(preview), "were searched only under");
    }

    // Breaks when a workspace with no central project stops getting the established refusal.
    [TestMethod]
    public async Task AddCentralVersion_Non_Central_Props_Above_The_Root_Keeps_The_Not_Enabled_Refusal()
    {
        await using var fixture = await CpmTree.CreateAsync(
            "repo/App/App.csproj",
            [("Directory.Packages.props", Props(string.Empty)), ("repo/App/App.csproj", Project())]);

        var refusal = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() => ServiceBoundTo(fixture, "repo")
            .PreviewAddCentralPackageVersionAsync(fixture.Id, new AddCentralPackageVersionDto("Some.Package", "1.0.0"), CancellationToken.None));

        StringAssert.Contains(refusal.Message, "Central package management is not enabled");
    }

    // Breaks when remove diffs a declaring file above the root that never got a token from the raw read.
    [TestMethod]
    public async Task RemoveCentralVersion_Declaration_Above_The_Root_Without_Its_Own_Policy_Is_Not_Edited()
    {
        await using var fixture = await CpmTree.CreateAsync("repo/App/App.csproj", AboveRootProps("Some.Package", declaredAbove: true));

        await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() => ServiceBoundTo(fixture, "repo")
            .PreviewRemoveCentralPackageVersionAsync(fixture.Id, new RemoveCentralPackageVersionDto("Some.Package"), CancellationToken.None));
    }

    // CPM comes from inside the root; the evaluated props file above it declares the id or imports the declaration.
    private static (string, string)[] AboveRootProps(string packageId, bool declaredAbove)
    {
        var versions = Versions((packageId, "1.0.0"));
        return
        [
            ("Directory.Packages.props", Props(declaredAbove ? versions : "<Import Project=\"repo/Versions.props\" />")),
            ("repo/Versions.props", Props(declaredAbove ? string.Empty : versions)),
            ("repo/Directory.Build.props", Props(CpmOn)),
            ("repo/App/App.csproj", Project(references: packageId)),
            ("Outside/Outside.csproj", Project(references: packageId)),
        ];
    }

    // Breaks when add_central writes a relocated props file outside the sanctioned root.
    [TestMethod]
    public async Task AddCentralVersion_Relocated_Props_Outside_The_Sanctioned_Root_Are_Refused()
    {
        await using var fixture = await CpmTree.CreateAsync(
            "repo/App/App.csproj",
            [("repo/Directory.Build.props", RelocateTo("../shared/X.props")), ("shared/X.props", Props(CpmOn)), ("repo/App/App.csproj", Project())]);

        var refusal = await Assert.ThrowsExactlyAsync<ArgumentException>(() => ServiceBoundTo(fixture, "repo")
            .PreviewAddCentralPackageVersionAsync(fixture.Id, new AddCentralPackageVersionDto("Some.Package", "1.0.0"), CancellationToken.None));

        StringAssert.Contains(refusal.Message, "sanctioned-root boundary");
    }

    // Breaks when migration edits a relocated props file outside the sanctioned root.
    [TestMethod]
    [DataRow("Old.Package")]
    [DataRow("Unrelated.Package")]
    public async Task MigratePackage_Relocated_Props_Outside_The_Sanctioned_Root_Are_Refused(string declaredId)
    {
        await using var fixture = await CpmTree.CreateAsync(
            "repo/App/App.csproj",
            [
                ("repo/Directory.Build.props", RelocateTo("../shared/X.props")),
                ("shared/X.props", Props(CpmOn + Versions((declaredId, "1.0.0")))),
                ("repo/App/App.csproj", Project(references: "Old.Package")),
            ]);
        var orchestrator = new PackageMigrationOrchestrator(
            WorkspaceManager, new CompositePreviewStore(), BoundaryAt(fixture, "repo"));

        var refusal = await Assert.ThrowsExactlyAsync<ArgumentException>(() => orchestrator.PreviewMigratePackageAsync(
            fixture.Id, "Old.Package", "New.Package", "2.5.0", CancellationToken.None));

        StringAssert.Contains(refusal.Message, "sanctioned-root boundary");
    }

    private static SanctionedPathValidator BoundaryAt(CpmTree fixture, string relativeRoot)
    {
        var options = new SecurityOptions { SanctionedRoots = [fixture.FullPath(relativeRoot)] };
        return (_, path, ct) => ClientRootPathValidator.ValidatePathAgainstRootsAsync(null, path, ct, securityOptions: options);
    }

    private static ProjectMutationService ServiceBoundTo(CpmTree fixture, string relativeRoot) =>
        new(WorkspaceManager, new ProjectMutationPreviewStore(), MsBuildEvaluationService,
            BoundaryAt(fixture, relativeRoot), NullLogger<ProjectMutationService>.Instance);

    private static Task<RefactoringPreviewDto> RemoveAsync(CpmTree fixture, string packageId) =>
        ProjectMutationService.PreviewRemoveCentralPackageVersionAsync(
            fixture.Id, new RemoveCentralPackageVersionDto(packageId), CancellationToken.None);

    private static Task<RefactoringPreviewDto> AddCentralAsync(CpmTree fixture, string packageId) =>
        ProjectMutationService.PreviewAddCentralPackageVersionAsync(
            fixture.Id, new AddCentralPackageVersionDto(packageId, "1.0.0"), CancellationToken.None);

    private static Task<RefactoringPreviewDto> MigrateAsync(CpmTree fixture) =>
        PackageMigrationOrchestrator.PreviewMigratePackageAsync(
            fixture.Id, "Old.Package", "New.Package", "2.5.0", CancellationToken.None);

    private static async Task ApplyAsync(RefactoringPreviewDto preview)
    {
        var result = await ProjectMutationService.ApplyProjectMutationAsync(preview.PreviewToken, force: false, CancellationToken.None);
        Assert.IsTrue(result.Success, result.Error);
    }

    private static async Task ApplyCompositeAsync(RefactoringPreviewDto preview)
    {
        var result = await CompositeApplyOrchestrator.ApplyCompositeAsync(preview.PreviewToken, CompositeAdmission.AdmitAll, CancellationToken.None);
        Assert.IsTrue(result.Success, result.Error);
    }

    private static string Warnings(RefactoringPreviewDto preview) =>
        string.Join(Environment.NewLine, preview.Warnings ?? []);

    private static string Props(string body) => $"<Project>\n  {body}\n</Project>\n";

    private static string RelocateTo(string propsPath) => Props(
        $"<PropertyGroup><DirectoryPackagesPropsPath>$(MSBuildThisFileDirectory){propsPath}</DirectoryPackagesPropsPath></PropertyGroup>");

    private static string Versions(params (string Id, string Version)[] versions) =>
        "<ItemGroup>" +
        string.Concat(versions.Select(entry => $"<PackageVersion Include=\"{entry.Id}\" Version=\"{entry.Version}\" />")) +
        "</ItemGroup>";

    private static string Project(string properties = "", string? references = null) =>
        "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
        $"  <PropertyGroup><TargetFramework>net10.0</TargetFramework>{properties}</PropertyGroup>\n" +
        (references is null ? string.Empty : $"  <ItemGroup>\n    <PackageReference Include=\"{references}\" />\n  </ItemGroup>\n") +
        "</Project>\n";

    /// <summary>A temporary tree loaded as a workspace; projects under <c>Outside/</c> stay out of the solution.</summary>
    private sealed class CpmTree : IAsyncDisposable
    {
        private readonly string _root;

        private CpmTree(string root, string id)
        {
            _root = root;
            Id = id;
        }

        public string Id { get; }

        public static Task<CpmTree> CreateAsync(params (string Path, string Content)[] files) =>
            CreateAsync(loadedFile: null, files);

        public static async Task<CpmTree> CreateAsync(string? loadedFile, (string Path, string Content)[] files)
        {
            var root = Path.Combine(TestTempRoot.Current, "cpm-mutation-" + Guid.NewGuid().ToString("N"));
            var projects = new List<string>();
            foreach (var (relative, content) in files)
            {
                var path = Path.Combine(root, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, content);
                if (relative.EndsWith(".csproj", StringComparison.Ordinal) && !relative.StartsWith("Outside/", StringComparison.Ordinal))
                {
                    projects.Add($"  <Project Path=\"{relative}\" />");
                    File.WriteAllText(Path.Combine(Path.GetDirectoryName(path)!, "Code.cs"), "public sealed class Code {}\n");
                }
            }

            var solution = Path.Combine(root, "Cpm.slnx");
            File.WriteAllText(solution, $"<Solution>\n{string.Join('\n', projects)}\n</Solution>\n");
            var loaded = await WorkspaceManager.LoadAsync(
                loadedFile is null ? solution : Path.Combine(root, loadedFile), CancellationToken.None);
            return new CpmTree(root, loaded.WorkspaceId);
        }

        public string FullPath(string relative) => Path.Combine(_root, relative);

        public void Write(string relative, string content) => File.WriteAllText(Path.Combine(_root, relative), content);

        public IEnumerable<XElement> Elements(string relative, string name) =>
            XDocument.Load(Path.Combine(_root, relative)).Descendants(name);

        public ValueTask DisposeAsync()
        {
            WorkspaceManager.Close(Id);
            TestFixtureFileSystem.DeleteDirectoryIfExists(_root);
            return ValueTask.CompletedTask;
        }
    }
}
