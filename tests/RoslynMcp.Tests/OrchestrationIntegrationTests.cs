using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Xml.Linq;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Helpers;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

[TestClass]
public sealed class OrchestrationIntegrationTests : IsolatedWorkspaceTestBase
{
    /// <summary>A temporary directory tree searched for consumers of <c>Some.Package</c>.</summary>
    private sealed class ScanTree : IDisposable
    {
        private readonly string _base = Path.Combine(TestTempRoot.Current, "cpm-scan-" + Guid.NewGuid().ToString("N"));
        private readonly List<IDisposable> _denials = [];
        private readonly List<(string Path, bool Directory)> _links = [];

        public ScanTree(string rootName = "root")
        {
            Root = Path.Combine(_base, rootName);
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public string Combine(params string[] relative) => Path.GetFullPath(Path.Combine([Root, .. relative]));

        public string Consumer(params string[] relative)
        {
            var path = Combine(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "<Project><ItemGroup><PackageReference Include=\"Some.Package\" /></ItemGroup></Project>");
            return path;
        }

        public void Own(IDisposable denial) => _denials.Add(denial);

        /// <summary>A junction on Windows, which needs no privilege; a symbolic link elsewhere.</summary>
        public void DirectoryLink(string link, string target)
        {
            if (OperatingSystem.IsWindows())
            {
                WindowsDirectoryJunction.Create(link, target);
                _links.Add((link, true));
            }
            else
            {
                SymbolicLink(link, target, directory: true);
            }
        }

        public void SymbolicLink(string link, string target, bool directory)
        {
            try
            {
                if (directory)
                    Directory.CreateSymbolicLink(link, target);
                else
                    File.CreateSymbolicLink(link, target);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                Assert.Inconclusive(
                    "Creating a symbolic link requires SeCreateSymbolicLinkPrivilege or Developer Mode on Windows: " + ex.Message);
            }

            _links.Add((link, directory));
        }

        public Task<(IReadOnlyList<string> Consumers, bool SkippedLinks, IReadOnlyList<string> Unsearched)> ScanAsync(
            CancellationToken ct = default) =>
            CentralPackageConsumerScanner.FindConsumersAsync(
                Combine("Directory.Packages.props"), "Some.Package", _ => Task.FromResult(true), null, ct);

        public void Dispose()
        {
            foreach (var denial in _denials)
            {
                denial.Dispose();
            }

            // Links go first so the recursive delete never walks through one.
            foreach (var (path, directory) in _links)
            {
                if (directory)
                    Directory.Delete(path);
                else
                    File.Delete(path);
            }

            TestFixtureFileSystem.DeleteDirectoryIfExists(_base);
        }
    }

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

    [TestMethod]
    public async Task Migrate_Package_Preview_And_Apply_Updates_Project_Files_And_Central_Package_Versions()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var sampleLibProject = workspace.GetPath("SampleLib", "SampleLib.csproj");
        var sampleAppProject = workspace.GetPath("SampleApp", "SampleApp.csproj");
        InjectPackageReference(sampleLibProject, "Legacy.Package");
        InjectPackageReference(sampleAppProject, "Legacy.Package");
        InjectCentralPackageVersion(workspace.GetPath("Directory.Packages.props"), "Legacy.Package", "1.0.0");
        await workspace.LoadAsync(CancellationToken.None);

        var preview = await PackageMigrationOrchestrator.PreviewMigratePackageAsync(
            workspace.WorkspaceId,
            "Legacy.Package",
            "Modern.Package",
            "2.5.0",
            CancellationToken.None);

        var applyResult = await CompositeApplyOrchestrator.ApplyCompositeAsync(preview.PreviewToken, CompositeAdmission.AdmitAll, CancellationToken.None);
        Assert.IsTrue(applyResult.Success, applyResult.Error);

        var libXml = XDocument.Load(sampleLibProject);
        var appXml = XDocument.Load(sampleAppProject);
        var packagesXml = XDocument.Load(workspace.GetPath("Directory.Packages.props"));

        Assert.IsFalse(libXml.Descendants("PackageReference").Any(element => string.Equals((string?)element.Attribute("Include"), "Legacy.Package", StringComparison.OrdinalIgnoreCase)));
        Assert.IsTrue(libXml.Descendants("PackageReference").Any(element => string.Equals((string?)element.Attribute("Include"), "Modern.Package", StringComparison.OrdinalIgnoreCase)));
        Assert.IsTrue(appXml.Descendants("PackageReference").Any(element => string.Equals((string?)element.Attribute("Include"), "Modern.Package", StringComparison.OrdinalIgnoreCase)));
        Assert.IsTrue(packagesXml.Descendants("PackageVersion").Any(element =>
            string.Equals((string?)element.Attribute("Include"), "Modern.Package", StringComparison.OrdinalIgnoreCase) &&
            string.Equals((string?)element.Attribute("Version"), "2.5.0", StringComparison.OrdinalIgnoreCase)));
    }

    // composite-preview-complete-review: a token is issued only when the diffs show every write.
    // Turns red if a per-file (16 KiB) or aggregate (64 KiB) overflow still yields a token, or if a
    // large CRLF project with a small change is refused.
    [TestMethod]
    [DataRow(1, 20000, 0, true)]
    [DataRow(5, 7200, 0, true)]
    [DataRow(1, 0, 20000, false)]
    public async Task Migrate_Package_Preview_Refuses_Only_When_The_Review_Cannot_Show_Every_Write(
        int projectCount, int metadataLength, int paddingLength, bool refused)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        string[] projects = ["SampleLib", "SampleApp", "SampleLib.Tests", "Extra", "Other"];
        foreach (var added in projects.Take(projectCount).Skip(3))
            AddProjectToCopiedSolution(workspace.RootPath, added, "net10.0");
        foreach (var name in projects.Take(projectCount))
        {
            var path = workspace.GetPath(name, name + ".csproj");
            var metadata = metadataLength == 0 ? string.Empty : $"<Note>{new string('x', metadataLength)}</Note>";
            var padding = string.Concat(Enumerable.Repeat("  <!-- padding -->\n", paddingLength / 20));
            var content = (await File.ReadAllTextAsync(path, CancellationToken.None)).ReplaceLineEndings("\n").Replace(
                "</Project>",
                $"{padding}  <ItemGroup>\n    <PackageReference Include=\"Legacy.Package\">{metadata}</PackageReference>\n  </ItemGroup>\n</Project>",
                StringComparison.Ordinal);
            await File.WriteAllTextAsync(path, content.ReplaceLineEndings("\r\n"), CancellationToken.None);
        }

        InjectCentralPackageVersion(workspace.GetPath("Directory.Packages.props"), "Legacy.Package", "1.0.0");
        await workspace.LoadAsync(CancellationToken.None);

        Task<RefactoringPreviewDto> PreviewAsync() => PackageMigrationOrchestrator.PreviewMigratePackageAsync(
            workspace.WorkspaceId, "Legacy.Package", "Modern.Package", "2.5.0", CancellationToken.None);

        if (refused)
        {
            var error = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(PreviewAsync);
            StringAssert.Contains(error.Message, "diff review budget");
        }
        else
        {
            Assert.IsNotEmpty((await PreviewAsync()).PreviewToken);
        }
    }

    [TestMethod]
    public async Task Migrate_Package_Preview_Keeps_Central_Version_And_Warns_When_Out_Of_Workspace_Project_Still_References_It()
    {
        // migrate-package-removes-shared-central-version: a project outside the loaded solution still
        // references the old package and relies on its central PackageVersion. Removing it would fail
        // that project's restore with NU1010, so the old entry must be kept and the consumer named.
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var sampleLibProject = workspace.GetPath("SampleLib", "SampleLib.csproj");
        var propsPath = workspace.GetPath("Directory.Packages.props");
        InjectPackageReference(sampleLibProject, "Legacy.Package");
        InjectCentralPackageVersion(propsPath, "Legacy.Package", "1.0.0");
        var outsideProject = workspace.GetPath("OutsideConsumer", "OutsideConsumer.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(outsideProject)!);
        await File.WriteAllTextAsync(
            outsideProject,
            "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"legacy.package\" /></ItemGroup></Project>",
            CancellationToken.None);
        await workspace.LoadAsync(CancellationToken.None);

        var preview = await PackageMigrationOrchestrator.PreviewMigratePackageAsync(
            workspace.WorkspaceId,
            "Legacy.Package",
            "Modern.Package",
            "2.5.0",
            CancellationToken.None);

        Assert.IsNotNull(preview.Warnings);
        var warning = preview.Warnings.Single(w => w.Contains("outside the loaded workspace", StringComparison.Ordinal));
        StringAssert.Contains(warning, outsideProject);
        Assert.IsFalse(warning.Contains(sampleLibProject, StringComparison.OrdinalIgnoreCase),
            $"A workspace project that was rewritten must not be reported as a consumer. Warning: {warning}");

        var applyResult = await CompositeApplyOrchestrator.ApplyCompositeAsync(preview.PreviewToken, CompositeAdmission.AdmitAll, CancellationToken.None);
        Assert.IsTrue(applyResult.Success, applyResult.Error);

        var packagesXml = XDocument.Load(propsPath);
        Assert.IsTrue(packagesXml.Descendants("PackageVersion").Any(element =>
            string.Equals((string?)element.Attribute("Include"), "Legacy.Package", StringComparison.OrdinalIgnoreCase)),
            "Old central PackageVersion must be kept while an out-of-workspace project references it.");
        Assert.IsTrue(packagesXml.Descendants("PackageVersion").Any(element =>
            string.Equals((string?)element.Attribute("Include"), "Modern.Package", StringComparison.OrdinalIgnoreCase) &&
            string.Equals((string?)element.Attribute("Version"), "2.5.0", StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public async Task Migrate_Package_Preview_Removes_Old_Central_Version_Without_Warning_When_No_Outside_Consumer()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var propsPath = workspace.GetPath("Directory.Packages.props");
        InjectPackageReference(workspace.GetPath("SampleLib", "SampleLib.csproj"), "Legacy.Package");
        InjectCentralPackageVersion(propsPath, "Legacy.Package", "1.0.0");
        await workspace.LoadAsync(CancellationToken.None);

        var preview = await PackageMigrationOrchestrator.PreviewMigratePackageAsync(
            workspace.WorkspaceId,
            "Legacy.Package",
            "Modern.Package",
            "2.5.0",
            CancellationToken.None);

        Assert.IsNull(preview.Warnings);
        var applyResult = await CompositeApplyOrchestrator.ApplyCompositeAsync(preview.PreviewToken, CompositeAdmission.AdmitAll, CancellationToken.None);
        Assert.IsTrue(applyResult.Success, applyResult.Error);
        Assert.IsFalse(XDocument.Load(propsPath).Descendants("PackageVersion").Any(element =>
            string.Equals((string?)element.Attribute("Include"), "Legacy.Package", StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public async Task CentralPackageConsumerScanner_Skips_Build_Output_Worktrees_And_Excluded_Files_And_Falls_Back_On_Malformed_Xml()
    {
        var root = Path.Combine(Path.GetTempPath(), "cpm-scan-" + Guid.NewGuid().ToString("N"));
        try
        {
            string Write(string relative, string content)
            {
                var path = Path.Combine(root, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, content);
                return Path.GetFullPath(path);
            }

            const string reference = "<Project><ItemGroup><PackageReference Include=\"Some.Package\" /></ItemGroup></Project>";
            var propsPath = Write("Directory.Packages.props", "<Project><ItemGroup><PackageVersion Include=\"Some.Package\" Version=\"1.0.0\" /></ItemGroup></Project>");
            var included = Write(Path.Combine("src", "A", "A.csproj"), reference.Replace("Some.Package", "SOME.package"));
            var viaProps = Write(Path.Combine("build", "shared.props"), reference);
            var malformed = Write(Path.Combine("src", "B", "B.csproj"), "<Project><ItemGroup><PackageReference Include=\"Some.Package\"></Project>");
            var excluded = Write(Path.Combine("src", "C", "C.csproj"), reference);
            Write(Path.Combine("src", "A", "obj", "project.csproj"), reference);
            Write(Path.Combine("src", "A", "bin", "copy.csproj"), reference);
            Write(Path.Combine(".worktrees", "x", "X.csproj"), reference);
            Write(Path.Combine("node_modules", "pkg", "P.csproj"), reference);
            Write(Path.Combine("src", "D", "D.csproj"), "<Project><ItemGroup><PackageReference Include=\"Other.Package\" /></ItemGroup></Project>");
            Write(Path.Combine("src", "D", "notes.txt"), reference);

            var (consumers, _, _) = await CentralPackageConsumerScanner.FindConsumersAsync(
                propsPath, "Some.Package", _ => Task.FromResult(true), [excluded, null], CancellationToken.None);

            CollectionAssert.AreEquivalent(new[] { included, viaProps, malformed }, consumers.ToArray());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task CentralPackageConsumerScanner_Returns_Empty_When_Props_Directory_Is_Missing()
    {
        var missing = Path.Combine(Path.GetTempPath(), "cpm-scan-missing-" + Guid.NewGuid().ToString("N"), "Directory.Packages.props");

        var (consumers, _, _) = await CentralPackageConsumerScanner.FindConsumersAsync(
            missing, "Some.Package", _ => Task.FromResult(true), null, CancellationToken.None);

        Assert.AreEqual(0, consumers.Count);
    }

    // Breaks when the scan drops hidden or system entries, which the platform's enumeration defaults skip.
    [TestMethod]
    [DataRow("hidden-directory")]
    [DataRow("hidden-file")]
    [DataRow("system-file")]
    public async Task CentralPackageConsumerScanner_Finds_Consumers_In_Hidden_And_System_Entries(string entry)
    {
        if (entry == "system-file" && !OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("The System attribute exists only on Windows.");
        }

        using var tree = new ScanTree();
        var (consumer, marked, attribute) = entry switch
        {
            "hidden-directory" => (tree.Consumer(".hidden", "Only.csproj"), ".hidden", FileAttributes.Hidden),
            "hidden-file" => (tree.Consumer(".Hidden.csproj"), ".Hidden.csproj", FileAttributes.Hidden),
            _ => (tree.Consumer("System.csproj"), "System.csproj", FileAttributes.System),
        };
        if (OperatingSystem.IsWindows())
        {
            var path = tree.Combine(marked);
            File.SetAttributes(path, File.GetAttributes(path) | attribute);
        }

        var (consumers, _, unsearched) = await tree.ScanAsync();

        CollectionAssert.AreEqual(new[] { consumer }, consumers.ToArray());
        Assert.AreEqual(0, unsearched.Count);
    }

    // Breaks when an entry that cannot be read or resolved is dropped silently or fails the whole scan.
    [TestMethod]
    [DataRow("unreadable-directory")]
    [DataRow("unreadable-hidden-file")]
    [DataRow("dangling-file-link")]
    [DataRow("dangling-junction")]
    [DataRow("self-junction")]
    [DataRow("self-file-link")]
    public async Task CentralPackageConsumerScanner_Reports_Entries_It_Cannot_Search(string entry)
    {
        if (entry is "dangling-junction" or "self-junction" && !OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Junctions exist only on Windows.");
        }

        if (entry == "self-file-link" && OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("The self-referential file link case covers the non-Windows listing.");
        }

        using var tree = new ScanTree();
        var sibling = tree.Consumer("Sibling", "Sibling.csproj");
        string blocked;
        switch (entry)
        {
            case "unreadable-directory":
                tree.Consumer("Denied", "Denied.csproj");
                blocked = tree.Combine("Denied");
                tree.Own(ReadDenial.Apply(blocked));
                break;
            case "unreadable-hidden-file":
                blocked = tree.Consumer(".Locked.csproj");
                if (OperatingSystem.IsWindows())
                {
                    File.SetAttributes(blocked, File.GetAttributes(blocked) | FileAttributes.Hidden);
                }

                tree.Own(ReadDenial.Apply(blocked));
                break;
            case "dangling-file-link":
                blocked = tree.Combine(".#App.csproj");
                tree.SymbolicLink(blocked, tree.Combine("missing.csproj"), directory: false);
                break;
            case "dangling-junction":
                Directory.CreateDirectory(tree.Combine("gone"));
                blocked = tree.Combine("Dangling");
                tree.DirectoryLink(blocked, tree.Combine("gone"));
                Directory.Delete(tree.Combine("gone"));
                break;
            case "self-junction":
                blocked = tree.Combine("Self");
                tree.DirectoryLink(blocked, blocked);
                break;
            default:
                blocked = tree.Combine("Self.csproj");
                tree.SymbolicLink(blocked, blocked, directory: false);
                break;
        }

        var (consumers, _, unsearched) = await tree.ScanAsync();

        CollectionAssert.AreEqual(new[] { sibling }, consumers.ToArray());
        CollectionAssert.AreEqual(new[] { blocked }, unsearched.ToArray());
    }

    // Breaks when a directory reached again through a link is walked again.
    [TestMethod]
    [Timeout(60_000)]
    public async Task CentralPackageConsumerScanner_Walks_Each_Directory_Once_Across_Link_Loops()
    {
        using var tree = new ScanTree();
        var consumer = tree.Consumer("src", "App.csproj");
        tree.DirectoryLink(tree.Combine("src", "first"), tree.Root);
        tree.DirectoryLink(tree.Combine("src", "second"), tree.Root);

        var (consumers, _, unsearched) = await tree.ScanAsync();

        CollectionAssert.AreEqual(new[] { consumer }, consumers.ToArray());
        Assert.AreEqual(0, unsearched.Count);
    }

    // Breaks when a relative link target is joined to the logical parent instead of the physical one.
    [TestMethod]
    public async Task CentralPackageConsumerScanner_Resolves_A_Relative_Link_Reached_Through_A_Link()
    {
        using var tree = new ScanTree("R");
        tree.Consumer("..", "y", "App.csproj");
        Directory.CreateDirectory(tree.Combine("y"));
        Directory.CreateDirectory(tree.Combine("..", "x"));
        tree.SymbolicLink(tree.Combine("..", "x", "b"), Path.Combine("..", "y"), directory: true);
        tree.SymbolicLink(tree.Combine("a"), tree.Combine("..", "x"), directory: true);

        var (consumers, _, _) = await tree.ScanAsync();

        CollectionAssert.AreEqual(new[] { tree.Combine("a", "b", "App.csproj") }, consumers.ToArray());
    }

    // Breaks when a cancelled request keeps walking the tree.
    [TestMethod]
    public async Task CentralPackageConsumerScanner_Stops_When_Cancelled()
    {
        using var tree = new ScanTree();
        tree.Consumer("App.csproj");

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            () => tree.ScanAsync(new CancellationToken(canceled: true)));
    }

    [TestMethod]
    public async Task Migrate_Package_Preview_Preserves_Analyzer_Only_Metadata_On_Replacement()
    {
        // migrate-package-preview-misses-analyzer-only-references regression (gh #753):
        // Pre-fix, the replacement PackageReference was always built as a bare
        // `<PackageReference Include="..." Version="..." />` and the original reference's
        // asset-isolation children (`<PrivateAssets>`, `<IncludeAssets>`, `<ExcludeAssets>`,
        // `<VersionOverride>`) plus attribute-form metadata (e.g. `ExcludeAssets="runtime"`)
        // were silently dropped. An analyzer-only reference was rewritten as a full runtime
        // dependency. Post-fix, child elements and non-Include/Version attributes from the
        // first matched reference are copied onto the replacement.
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var sampleLibProject = workspace.GetPath("SampleLib", "SampleLib.csproj");
        InjectAnalyzerOnlyPackageReference(sampleLibProject, "Legacy.Analyzer");
        InjectCentralPackageVersion(workspace.GetPath("Directory.Packages.props"), "Legacy.Analyzer", "1.0.0");
        await workspace.LoadAsync(CancellationToken.None);

        var preview = await PackageMigrationOrchestrator.PreviewMigratePackageAsync(
            workspace.WorkspaceId,
            "Legacy.Analyzer",
            "Modern.Analyzer",
            "2.5.0",
            CancellationToken.None);

        var applyResult = await CompositeApplyOrchestrator.ApplyCompositeAsync(preview.PreviewToken, CompositeAdmission.AdmitAll, CancellationToken.None);
        Assert.IsTrue(applyResult.Success, applyResult.Error);

        var libXml = XDocument.Load(sampleLibProject);
        var modernReference = libXml.Descendants("PackageReference").SingleOrDefault(element =>
            string.Equals((string?)element.Attribute("Include"), "Modern.Analyzer", StringComparison.OrdinalIgnoreCase))
            ?? throw new AssertFailedException(
                $"Modern.Analyzer PackageReference not found in migrated csproj. File:\n{await File.ReadAllTextAsync(sampleLibProject, CancellationToken.None)}");

        // Child-element metadata from the original must be preserved on the replacement.
        var privateAssetsChild = modernReference.Element("PrivateAssets");
        Assert.IsNotNull(privateAssetsChild,
            $"migrate-package-preview-misses-analyzer-only-references regression: <PrivateAssets> child must be preserved on replacement. Element:\n{modernReference}");
        Assert.AreEqual("all", privateAssetsChild.Value,
            "migrate-package-preview-misses-analyzer-only-references regression: <PrivateAssets> value must be copied verbatim.");

        var includeAssetsChild = modernReference.Element("IncludeAssets");
        Assert.IsNotNull(includeAssetsChild,
            $"migrate-package-preview-misses-analyzer-only-references regression: <IncludeAssets> child must be preserved on replacement. Element:\n{modernReference}");
        Assert.AreEqual("runtime; build; native; contentfiles; analyzers; buildtransitive", includeAssetsChild.Value,
            "migrate-package-preview-misses-analyzer-only-references regression: <IncludeAssets> value must be copied verbatim.");

        // CPM scenario: replacement must NOT carry a bare Version attribute — the version lives
        // in Directory.Packages.props. Pre-fix, when the original reference had VersionOverride
        // semantics they could conflict with the central version.
        Assert.IsNull(modernReference.Attribute("Version"),
            $"CPM-managed analyzer reference must not get a bare Version attribute on replacement. Element:\n{modernReference}");
    }

    [TestMethod]
    public async Task Migrate_Package_Preview_Throws_When_Source_Package_Absent()
    {
        // migrate-package-preview-no-op-silent-mutation regression (gh #768 §13.17):
        // Pre-fix, `migrate_package_preview` ran `BuildCentralVersionEditAsync` unconditionally
        // whenever the loaded workspace had CPM enabled — even when ZERO projects referenced
        // `oldPackageId`. Inside, `UpsertCentralPackageVersion` upserts the replacement
        // `<PackageVersion>` entry, which counted as one mutation and bypassed the
        // `mutations.Count == 0` no-op guard. The result: a silent edit to `Directory.Packages.props`
        // adding a manifest entry for a package nothing referenced.
        //
        // Post-fix, the CPM update block is gated on `mutations.Count > 0`, so the per-project
        // loop is the single source of truth for whether anything got migrated. When zero projects
        // matched, the existing `InvalidOperationException("No project references to '...'")`
        // fires before any manifest write, leaving `Directory.Packages.props` untouched.
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var packagesPropsPath = workspace.GetPath("Directory.Packages.props");
        Assert.IsTrue(File.Exists(packagesPropsPath),
            "Test fixture must copy the repository's Directory.Packages.props (CPM enabled).");
        var originalPropsContent = await File.ReadAllTextAsync(packagesPropsPath, CancellationToken.None);

        // Note: no `InjectPackageReference` calls — no project carries a reference to
        // `Legacy.NotPresent`. CPM is enabled via the copied Directory.Packages.props but no
        // `<PackageVersion Include="Legacy.NotPresent">` entry exists either.
        await workspace.LoadAsync(CancellationToken.None);

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            PackageMigrationOrchestrator.PreviewMigratePackageAsync(
                workspace.WorkspaceId,
                "Legacy.NotPresent",
                "Modern.NotPresent",
                "2.5.0",
                CancellationToken.None));

        StringAssert.Contains(ex.Message, "No project references to 'Legacy.NotPresent'",
            $"Rejection message must name the missing source package. Actual: {ex.Message}");

        // The manifest must be byte-identical to the pre-call snapshot. Pre-fix, this assertion
        // would catch the silently-appended `<PackageVersion Include="Modern.NotPresent" ...>`.
        var postCallPropsContent = await File.ReadAllTextAsync(packagesPropsPath, CancellationToken.None);
        Assert.AreEqual(originalPropsContent, postCallPropsContent,
            $"migrate-package-preview-no-op-silent-mutation regression: Directory.Packages.props must be unmodified when no project references the source package. Pre-call length: {originalPropsContent.Length}, post-call length: {postCallPropsContent.Length}.");
        Assert.IsFalse(postCallPropsContent.Contains("Modern.NotPresent", StringComparison.Ordinal),
            $"migrate-package-preview-no-op-silent-mutation regression: replacement package id must not appear in Directory.Packages.props after a no-op call. File:\n{postCallPropsContent}");
    }

    [TestMethod]
    public async Task FORMAT_BUG_003_Migrate_Package_Preview_Emits_MultiLine_ItemGroup_With_Matching_Indent()
    {
        // FORMAT-BUG-003 regression (dr-9-4-format-bug-003-produces-inline-itemgroup-xml):
        // Previously `migrate_package_preview` serialized via `document.ToString(SaveOptions.DisableFormatting)`
        // which (i) inlined the new `<ItemGroup><PackageReference /></ItemGroup>` onto a single line,
        // (ii) glued `</Project>` onto the preceding element, and (iii) left an empty prior ItemGroup.
        // The fix emits via an indenting XmlWriter and inserts whitespace trivia around the new
        // ItemGroup, so each PackageReference must be on its own indented line.
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var sampleLibProject = workspace.GetPath("SampleLib", "SampleLib.csproj");
        var projectText = await File.ReadAllTextAsync(sampleLibProject, CancellationToken.None);
        await File.WriteAllTextAsync(sampleLibProject, projectText.Replace(
            "</Project>",
            "  <ItemGroup>\n    <PackageReference Include=\"Legacy.Package\" />\n  </ItemGroup>\n</Project>",
            StringComparison.Ordinal), CancellationToken.None);
        InjectCentralPackageVersion(workspace.GetPath("Directory.Packages.props"), "Legacy.Package", "1.0.0");
        await workspace.LoadAsync(CancellationToken.None);

        var preview = await PackageMigrationOrchestrator.PreviewMigratePackageAsync(
            workspace.WorkspaceId,
            "Legacy.Package",
            "Modern.Package",
            "2.5.0",
            CancellationToken.None);

        // Preview diff must not contain inline ItemGroups or glued closing Project tags in any
        // ADDED lines (the pre-mutation `-` lines in the diff can contain the inline shape
        // because the fixture's XDocument.Save side-effected the csproj into a condensed form).
        var projectDiff = preview.Changes.First(change =>
            string.Equals(change.FilePath, sampleLibProject, StringComparison.OrdinalIgnoreCase)).UnifiedDiff;
        var addedLines = projectDiff.Split('\n')
            .Where(line => line.StartsWith('+') && !line.StartsWith("+++", StringComparison.Ordinal))
            .ToArray();
        Assert.IsFalse(addedLines.Any(line => line.Contains("<ItemGroup><PackageReference", StringComparison.Ordinal)),
            $"FORMAT-BUG-003 regression: ItemGroup must not inline the PackageReference in added lines. Diff:\n{projectDiff}");
        Assert.IsFalse(addedLines.Any(line => line.Contains("</ItemGroup></Project>", StringComparison.Ordinal)),
            $"FORMAT-BUG-003 regression: ItemGroup close must not be glued to Project close in added lines. Diff:\n{projectDiff}");
        Assert.IsFalse(addedLines.Any(line => line.Contains("<ItemGroup />", StringComparison.Ordinal)
            || line.Contains("<ItemGroup></ItemGroup>", StringComparison.Ordinal)),
            $"FORMAT-BUG-003 regression: no orphan empty ItemGroup should remain in added lines. Diff:\n{projectDiff}");

        // Apply and re-inspect the actual csproj contents for layout.
        var applyResult = await CompositeApplyOrchestrator.ApplyCompositeAsync(preview.PreviewToken, CompositeAdmission.AdmitAll, CancellationToken.None);
        Assert.IsTrue(applyResult.Success, applyResult.Error);

        var csprojText = await File.ReadAllTextAsync(sampleLibProject, CancellationToken.None);
        Assert.IsFalse(csprojText.Contains("<ItemGroup><PackageReference", StringComparison.Ordinal),
            $"FORMAT-BUG-003 regression on disk: ItemGroup must not inline the PackageReference. File:\n{csprojText}");
        Assert.IsFalse(csprojText.Contains("</ItemGroup></Project>", StringComparison.Ordinal),
            $"FORMAT-BUG-003 regression on disk: ItemGroup close must not be glued to Project close. File:\n{csprojText}");

        // Each PackageReference must own its own line with two-space parent indentation inherited
        // from the existing PropertyGroup layout.
        var packageReferenceLine = csprojText.Split('\n').Select(line => line.TrimEnd('\r'))
            .SingleOrDefault(line => line.Contains("PackageReference Include=\"Modern.Package\"", StringComparison.Ordinal))
            ?? throw new AssertFailedException("Modern.Package PackageReference line not found.");
        StringAssert.StartsWith(packageReferenceLine, "    <PackageReference",
            "FORMAT-BUG-003 regression: PackageReference must be indented with four spaces inside an ItemGroup.");
    }

    [TestMethod]
    public async Task FORMAT_BUG_003_Migrate_Package_Preview_Preserves_Utf8_Declaration_When_Present()
    {
        // FORMAT-BUG-003 regression (encoding half): the pre-fix serializer wrote via a
        // StringBuilder-backed XmlWriter, which emitted `<?xml version="1.0" encoding="utf-16"?>`
        // because StringBuilder is UTF-16 internally. Persisting that text as UTF-8 to disk
        // produced files whose declaration lied about their encoding, and subsequent readers
        // threw "There is no Unicode byte order mark. Cannot switch to Unicode." The fix writes
        // to a MemoryStream backed by UTF-8, so any emitted declaration correctly advertises utf-8.
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var sampleLibProject = workspace.GetPath("SampleLib", "SampleLib.csproj");
        InjectPackageReference(sampleLibProject, "Legacy.Package");
        InjectCentralPackageVersion(workspace.GetPath("Directory.Packages.props"), "Legacy.Package", "1.0.0");
        await workspace.LoadAsync(CancellationToken.None);

        var preview = await PackageMigrationOrchestrator.PreviewMigratePackageAsync(
            workspace.WorkspaceId,
            "Legacy.Package",
            "Modern.Package",
            "2.5.0",
            CancellationToken.None);

        var applyResult = await CompositeApplyOrchestrator.ApplyCompositeAsync(preview.PreviewToken, CompositeAdmission.AdmitAll, CancellationToken.None);
        Assert.IsTrue(applyResult.Success, applyResult.Error);

        var csprojText = await File.ReadAllTextAsync(sampleLibProject, CancellationToken.None);
        Assert.IsFalse(csprojText.Contains("encoding=\"utf-16\"", StringComparison.OrdinalIgnoreCase),
            $"FORMAT-BUG-003 regression: csproj must not advertise utf-16 encoding when persisted as UTF-8. File:\n{csprojText}");

        // XDocument.Load must succeed — the pre-fix output threw "There is no Unicode byte order
        // mark" here. Use the default Load path (reads as UTF-8) to mirror real consumers.
        var reloaded = XDocument.Load(sampleLibProject);
        Assert.IsNotNull(reloaded.Root);
    }

    [TestMethod]
    public async Task Split_Class_Preview_And_Apply_Creates_New_Partial_File()
    {
        await using var workspace = await CreateIsolatedWorkspaceAsync(CancellationToken.None);
        var dogFilePath = workspace.GetPath("SampleLib", "Dog.cs");
        var newFilePath = workspace.GetPath("SampleLib", "Dog.Behavior.cs");

        var preview = await ClassSplitOrchestrator.PreviewSplitClassAsync(
            workspace.WorkspaceId,
            dogFilePath,
            "Dog",
            ["Fetch"],
            "Dog.Behavior.cs",
            CancellationToken.None);

        var applyResult = await CompositeApplyOrchestrator.ApplyCompositeAsync(preview.PreviewToken, CompositeAdmission.AdmitAll, CancellationToken.None);
        Assert.IsTrue(applyResult.Success, applyResult.Error);
        Assert.IsTrue(File.Exists(newFilePath));

        var originalContents = await File.ReadAllTextAsync(dogFilePath, CancellationToken.None);
        var newContents = await File.ReadAllTextAsync(newFilePath, CancellationToken.None);

        Assert.IsFalse(originalContents.Contains("void Fetch", StringComparison.Ordinal));
        Assert.IsTrue(newContents.Contains("void Fetch", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task FORMAT_BUG_006_Split_Class_Preview_Does_Not_Duplicate_Leading_Trivia_Onto_Second_Partial()
    {
        // FORMAT-BUG-006 regression (dr-9-11-format-bug-006-duplicates-leading-trivia-into-b):
        // Pre-fix, `split_class_preview` carried the original type declaration's leading trivia
        // (XML doc comment, license header, explanatory single-line comment) AND its attribute
        // lists onto BOTH the original partial AND the newly created partial. Post-fix, the
        // first partial keeps those decorations and the second partial gets only minimal
        // leading trivia (a leading newline) and no attribute lists.
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var dogFilePath = workspace.GetPath("SampleLib", "Dog.cs");
        var newFilePath = workspace.GetPath("SampleLib", "Dog.Behavior.cs");

        // Overwrite the canonical Dog.cs with a version carrying a license header + XML doc
        // + attribute + explanatory single-line comment. Each artefact is unique so we can
        // grep for it independently.
        const string DogSource = "// SPDX-License-Identifier: MIT (LICENSE-HEADER-FORMAT-BUG-006)\n"
            + "using System;\n"
            + "\n"
            + "namespace SampleLib;\n"
            + "\n"
            + "/// <summary>XMLDOC-FORMAT-BUG-006: A canine.</summary>\n"
            + "// EXPLANATORY-FORMAT-BUG-006: extra context for maintainers.\n"
            + "[Serializable]\n"
            + "public class Dog : IAnimal\n"
            + "{\n"
            + "    public string Name => \"Dog\";\n"
            + "\n"
            + "    public string Speak() => \"Woof\";\n"
            + "\n"
            + "    public void Fetch(string item)\n"
            + "    {\n"
            + "        Console.WriteLine($\"Fetching {item}\");\n"
            + "    }\n"
            + "}\n";
        await File.WriteAllTextAsync(dogFilePath, DogSource, CancellationToken.None);
        await workspace.LoadAsync(CancellationToken.None);

        var preview = await ClassSplitOrchestrator.PreviewSplitClassAsync(
            workspace.WorkspaceId,
            dogFilePath,
            "Dog",
            ["Fetch"],
            "Dog.Behavior.cs",
            CancellationToken.None);

        var applyResult = await CompositeApplyOrchestrator.ApplyCompositeAsync(preview.PreviewToken, CompositeAdmission.AdmitAll, CancellationToken.None);
        Assert.IsTrue(applyResult.Success, applyResult.Error);
        Assert.IsTrue(File.Exists(newFilePath), "split_class_preview apply must have created the new partial file.");

        var originalContents = await File.ReadAllTextAsync(dogFilePath, CancellationToken.None);
        var newContents = await File.ReadAllTextAsync(newFilePath, CancellationToken.None);

        // The first partial (original file) keeps every decoration.
        StringAssert.Contains(originalContents, "LICENSE-HEADER-FORMAT-BUG-006",
            "FORMAT-BUG-006 regression: license header must remain on the first partial.");
        StringAssert.Contains(originalContents, "XMLDOC-FORMAT-BUG-006",
            "FORMAT-BUG-006 regression: XML doc must remain on the first partial.");
        StringAssert.Contains(originalContents, "EXPLANATORY-FORMAT-BUG-006",
            "FORMAT-BUG-006 regression: explanatory comment must remain on the first partial.");
        StringAssert.Contains(originalContents, "[Serializable]",
            "FORMAT-BUG-006 regression: attribute must remain on the first partial.");

        // The second partial (new file) must NOT carry any of those decorations.
        Assert.IsFalse(newContents.Contains("LICENSE-HEADER-FORMAT-BUG-006", StringComparison.Ordinal),
            $"FORMAT-BUG-006 regression: license header leaked into the new partial. New file:\n{newContents}");
        Assert.IsFalse(newContents.Contains("XMLDOC-FORMAT-BUG-006", StringComparison.Ordinal),
            $"FORMAT-BUG-006 regression: XML doc comment duplicated onto the new partial. New file:\n{newContents}");
        Assert.IsFalse(newContents.Contains("EXPLANATORY-FORMAT-BUG-006", StringComparison.Ordinal),
            $"FORMAT-BUG-006 regression: explanatory comment duplicated onto the new partial. New file:\n{newContents}");
        Assert.IsFalse(newContents.Contains("[Serializable]", StringComparison.Ordinal),
            $"FORMAT-BUG-006 regression: attribute duplicated onto the new partial. New file:\n{newContents}");

        // Sanity: the new partial must still hold the moved member and declare the partial type.
        StringAssert.Contains(newContents, "void Fetch",
            "split_class_preview must move the selected member into the new partial.");
        StringAssert.Contains(newContents, "partial class Dog",
            "split_class_preview must mark the new type as partial.");
    }

    [TestMethod]
    public async Task Split_Class_Preview_Trims_Orphan_Indent_Lines_Where_Members_Were_Removed()
    {
        // split-class-preview-orphan-indent regression:
        // Pre-fix, `split_class_preview` left orphan-indentation blank lines where the removed
        // members lived. RemoveNodes(KeepExteriorTrivia) preserves the leading whitespace of each
        // removed member, surfacing as lines containing nothing but four-space indentation. The
        // fix walks the modified type's trivia and strips WhitespaceTrivia sandwiched between two
        // EndOfLineTrivia tokens. Real indentation that precedes a token (i.e. inside preserved
        // members) is left alone.
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var dogFilePath = workspace.GetPath("SampleLib", "Dog.cs");

        // Use a Dog source with three members and a trailing third member to exercise the case
        // where a middle member is removed, leaving an orphan-indent blank line in its place.
        const string DogSource = "namespace SampleLib;\n"
            + "\n"
            + "public class Dog : IAnimal\n"
            + "{\n"
            + "    public string Name => \"Dog\";\n"
            + "\n"
            + "    public string Speak() => \"Woof\";\n"
            + "\n"
            + "    public void Fetch(string item)\n"
            + "    {\n"
            + "        System.Console.WriteLine($\"Fetching {item}\");\n"
            + "    }\n"
            + "\n"
            + "    public void Sleep() => System.Console.WriteLine(\"zzz\");\n"
            + "}\n";
        await File.WriteAllTextAsync(dogFilePath, DogSource, CancellationToken.None);
        await workspace.LoadAsync(CancellationToken.None);

        var preview = await ClassSplitOrchestrator.PreviewSplitClassAsync(
            workspace.WorkspaceId,
            dogFilePath,
            "Dog",
            ["Fetch"],
            "Dog.Behavior.cs",
            CancellationToken.None);

        // The preview diff for the original file must not contain any added lines that are
        // entirely whitespace (`^\+\s+$` after trimming the leading `+`). Such lines are the
        // exact symptom this initiative addresses.
        var originalDiff = preview.Changes.First(change =>
            string.Equals(change.FilePath, dogFilePath, StringComparison.OrdinalIgnoreCase)).UnifiedDiff;
        var addedLines = originalDiff.Split('\n')
            .Select(line => line.TrimEnd('\r'))
            .Where(line => line.StartsWith('+') && !line.StartsWith("+++", StringComparison.Ordinal))
            .ToArray();
        var orphanIndentAddedLines = addedLines
            .Where(line => line.Length > 1 && line[1..].Length > 0 && line[1..].All(char.IsWhiteSpace))
            .ToArray();
        Assert.AreEqual(
            0,
            orphanIndentAddedLines.Length,
            $"split-class-preview-orphan-indent regression: post-split diff must not add orphan-indent blank lines. Offending lines:\n{string.Join("\n", orphanIndentAddedLines.Select(line => $"  '{line}'"))}\nFull diff:\n{originalDiff}");

        // Apply the preview and re-inspect the persisted file: it must contain no whitespace-only
        // lines where the Fetch method used to be.
        var applyResult = await CompositeApplyOrchestrator.ApplyCompositeAsync(preview.PreviewToken, CompositeAdmission.AdmitAll, CancellationToken.None);
        Assert.IsTrue(applyResult.Success, applyResult.Error);

        var originalContents = await File.ReadAllTextAsync(dogFilePath, CancellationToken.None);
        var orphanLines = originalContents.Split('\n')
            .Select(line => line.TrimEnd('\r'))
            .Where(line => line.Length > 0 && line.All(char.IsWhiteSpace))
            .ToArray();
        Assert.AreEqual(
            0,
            orphanLines.Length,
            $"split-class-preview-orphan-indent regression: applied file must not contain whitespace-only lines. File:\n{originalContents}");

        // Sanity: the moved member must be gone from the original and the preserved members must
        // still be intact (so we know the trim did not chew anything important).
        Assert.IsFalse(originalContents.Contains("void Fetch", StringComparison.Ordinal),
            "Fetch must be removed from the original partial.");
        StringAssert.Contains(originalContents, "public string Speak()",
            "Speak must remain on the original partial.");
        StringAssert.Contains(originalContents, "public void Sleep()",
            "Sleep must remain on the original partial.");
    }

    [TestMethod]
    public async Task Split_Class_Preview_Puts_Each_Member_Comment_On_One_Side_Only()
    {
        // Comments above the last #region/#if directive belong to the file; the member's documentation
        // and the comments after that directive (or trailing the member) travel with it.
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var dogFilePath = workspace.GetPath("SampleLib", "Dog.cs");
        var newFilePath = workspace.GetPath("SampleLib", "Dog.Behavior.cs");

        const string DogSource = "namespace SampleLib;\n"
            + "\n"
            + "public class Dog : IAnimal\n"
            + "{\n"
            + "    public string Name => \"Dog\";\n"
            + "\n"
            + "    public string Speak() => \"Woof\";\n"
            + "\n"
            + "    // BANNER-COMMENT\n"
            + "    #region Tricks\n"
            + "\n"
            + "    /// <summary>DOC-COMMENT</summary>\n"
            + "    // OWN-COMMENT\n"
            + "    /* BLOCK-COMMENT */\n"
            + "    public void Fetch() { } // TRAILING-COMMENT\n"
            + "\n"
            + "    #endregion\n"
            + "}\n";
        await File.WriteAllTextAsync(dogFilePath, DogSource, CancellationToken.None);
        await workspace.LoadAsync(CancellationToken.None);

        var preview = await ClassSplitOrchestrator.PreviewSplitClassAsync(
            workspace.WorkspaceId, dogFilePath, "Dog", ["Fetch"], "Dog.Behavior.cs", CancellationToken.None);
        var applyResult = await CompositeApplyOrchestrator.ApplyCompositeAsync(preview.PreviewToken, CompositeAdmission.AdmitAll, CancellationToken.None);
        Assert.IsTrue(applyResult.Success, applyResult.Error);

        var original = await File.ReadAllTextAsync(dogFilePath, CancellationToken.None);
        var moved = await File.ReadAllTextAsync(newFilePath, CancellationToken.None);
        var both = $"Original:\n{original}\nNew:\n{moved}";

        StringAssert.Contains(original, "// BANNER-COMMENT", both);
        Assert.DoesNotContain("BANNER-COMMENT", moved, both);
        foreach (var owned in new[] { "DOC-COMMENT", "OWN-COMMENT", "BLOCK-COMMENT", "TRAILING-COMMENT" })
        {
            Assert.DoesNotContain(owned, original, both);
            Assert.AreEqual(1, moved.Split(owned).Length - 1, $"{owned}\n{both}");
        }
    }

    [TestMethod]
    public async Task Extract_And_Wire_Interface_Preview_And_Apply_Rewrites_Di_Registration()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        AddProjectToCopiedSolution(workspace.RootPath, "Contracts", "net10.0");
        var appProjectFile = workspace.GetPath("SampleApp", "SampleApp.csproj");
        InjectProjectReference(appProjectFile, "..\\SampleLib\\SampleLib.csproj");
        InjectProjectReference(appProjectFile, "..\\Contracts\\Contracts.csproj");
        AddDependencyInjectionReferences(workspace, "SampleApp");
        var registrationsFile = workspace.GetPath("SampleApp", "ServiceRegistration.cs");
        File.WriteAllText(
            registrationsFile,
            "using Microsoft.Extensions.DependencyInjection;\nusing SampleLib;\n\npublic static class ServiceRegistration\n{\n    public static void AddServices(IServiceCollection services)\n    {\n        services.AddSingleton<AnimalService>();\n    }\n}\n");

        var sourceFilePath = workspace.GetPath("SampleLib", "AnimalService.cs");
        var interfaceFilePath = workspace.GetPath("Contracts", "IAnimalService.cs");
        var libraryProjectFile = workspace.GetPath("SampleLib", "SampleLib.csproj");
        var originalLibraryProject = await File.ReadAllTextAsync(libraryProjectFile);
        InterfaceRouteTestBase.UseAcyclicAnimalServiceSignature(workspace);
        await workspace.LoadAsync(CancellationToken.None);

        var preview = await ExtractAndWireOrchestrator.PreviewExtractAndWireInterfaceAsync(
            workspace.WorkspaceId,
            sourceFilePath,
            "AnimalService",
            "IAnimalService",
            "Contracts",
            updateDiRegistrations: true,
            CancellationToken.None);

        var projectDiff = preview.Changes.Single(change => change.FilePath == libraryProjectFile).UnifiedDiff;
        StringAssert.Contains(projectDiff, "+    <ProjectReference Include=\"");
        StringAssert.Contains(projectDiff, "Contracts.csproj\"");
        Assert.AreEqual(originalLibraryProject, await File.ReadAllTextAsync(libraryProjectFile));
        var applyResult = await CompositeApplyOrchestrator.ApplyCompositeAsync(preview.PreviewToken, CompositeAdmission.AdmitAll, CancellationToken.None);
        Assert.IsTrue(applyResult.Success, applyResult.Error);
        Assert.IsTrue(File.Exists(interfaceFilePath));
        CollectionAssert.AreEquivalent(preview.Changes.Select(change => change.FilePath).ToArray(), applyResult.AppliedFiles.ToArray());
        var appliedLibraryProject = await File.ReadAllTextAsync(libraryProjectFile);
        Assert.AreEqual(projectDiff, RoslynMcp.Roslyn.Helpers.DiffGenerator.GenerateUnifiedDiff(
            originalLibraryProject, appliedLibraryProject, libraryProjectFile));

        var registrationsContents = await File.ReadAllTextAsync(registrationsFile, CancellationToken.None);
        Assert.IsTrue(registrationsContents.Contains("AddSingleton<global::Contracts.IAnimalService, AnimalService>()", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Extract_And_Wire_Interface_Preview_Rewrites_Qualified_Aliased_Spaced_Factory_Keyed_And_TryAdd_Registrations_And_Compiles()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        AddProjectToCopiedSolution(workspace.RootPath, "Contracts", "net10.0");
        var appProjectFile = workspace.GetPath("SampleApp", "SampleApp.csproj");
        InjectProjectReference(appProjectFile, "..\\SampleLib\\SampleLib.csproj");
        InjectProjectReference(appProjectFile, "..\\Contracts\\Contracts.csproj");
        AddDependencyInjectionReferences(workspace, "SampleApp");
        var registrationsFile = workspace.GetPath("SampleApp", "ServiceRegistration.cs");
        File.WriteAllText(
            registrationsFile,
            """
            using Microsoft.Extensions.DependencyInjection;
            using Microsoft.Extensions.DependencyInjection.Extensions;
            using AnimalAlias = SampleLib.AnimalService;
            using static LocalDiExtensions;

            public static class LocalDiExtensions
            {
                public static IServiceCollection AddTransient<T>(IServiceCollection services) => services;
                public static IServiceCollection AddTransient<TService, TImplementation>(IServiceCollection services) => services;
            }

            public static class ServiceRegistration
            {
                public static void AddServices(IServiceCollection services)
                {
                    services.AddScoped<SampleLib.AnimalService>();
                    services.AddTransient<global::SampleLib.AnimalService>();
                    services.AddSingleton<AnimalAlias>();
                    services.AddScoped< SampleLib.AnimalService >();
                    services.AddTransient<
                        SampleLib.AnimalService
                    >();
                    services.AddSingleton<SampleLib.AnimalService>(_ => new SampleLib.AnimalService());
                    services.AddKeyedScoped<SampleLib.AnimalService>("primary");
                    services.TryAddScoped<SampleLib.AnimalService>();
                    services.TryAddTransient<SampleLib.AnimalService>(_ => new SampleLib.AnimalService());
                    services.TryAddKeyedSingleton<SampleLib.AnimalService>("keyed");
                    ServiceCollectionServiceExtensions.AddScoped<SampleLib.AnimalService>(services);
                    AddTransient<SampleLib.AnimalService>(services);
                }
            }
            """);

        var sourceFilePath = workspace.GetPath("SampleLib", "AnimalService.cs");
        InterfaceRouteTestBase.UseAcyclicAnimalServiceSignature(workspace);
        await workspace.LoadAsync(CancellationToken.None);

        var preview = await ExtractAndWireOrchestrator.PreviewExtractAndWireInterfaceAsync(
            workspace.WorkspaceId,
            sourceFilePath,
            "AnimalService",
            "IAnimalService",
            "Contracts",
            updateDiRegistrations: true,
            CancellationToken.None);

        var applyResult = await CompositeApplyOrchestrator.ApplyCompositeAsync(preview.PreviewToken, CompositeAdmission.AdmitAll, CancellationToken.None);
        Assert.IsTrue(applyResult.Success, applyResult.Error);

        var updated = (await File.ReadAllTextAsync(registrationsFile, CancellationToken.None)).ReplaceLineEndings("\n");
        StringAssert.Contains(updated, "services.AddScoped<global::Contracts.IAnimalService, SampleLib.AnimalService>();");
        StringAssert.Contains(updated, "services.AddTransient<global::Contracts.IAnimalService, global::SampleLib.AnimalService>();");
        StringAssert.Contains(updated, "services.AddSingleton<global::Contracts.IAnimalService, AnimalAlias>();");
        StringAssert.Contains(updated, "services.AddScoped< global::Contracts.IAnimalService, SampleLib.AnimalService >();");
        StringAssert.Contains(updated, "services.AddTransient<\n            global::Contracts.IAnimalService, SampleLib.AnimalService\n        >();");
        StringAssert.Contains(updated, "services.AddSingleton<global::Contracts.IAnimalService, SampleLib.AnimalService>(_ => new SampleLib.AnimalService());");
        StringAssert.Contains(updated, "services.AddKeyedScoped<global::Contracts.IAnimalService, SampleLib.AnimalService>(\"primary\");");
        StringAssert.Contains(updated, "services.TryAddScoped<global::Contracts.IAnimalService, SampleLib.AnimalService>();");
        StringAssert.Contains(updated, "services.TryAddTransient<SampleLib.AnimalService>(_ => new SampleLib.AnimalService());");
        StringAssert.Contains(updated, "services.TryAddKeyedSingleton<global::Contracts.IAnimalService, SampleLib.AnimalService>(\"keyed\");");
        StringAssert.Contains(updated, "ServiceCollectionServiceExtensions.AddScoped<global::Contracts.IAnimalService, SampleLib.AnimalService>(services);");
        StringAssert.Contains(updated, "AddTransient<global::Contracts.IAnimalService, SampleLib.AnimalService>(services);");

        await workspace.ReloadAsync(CancellationToken.None);
        await TestInfrastructure.InterfaceExtractionTestContext.AssertCompilesAsync(
            WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId));
    }

    [TestMethod]
    public async Task Extract_And_Wire_Interface_Preview_Preserves_Comments_Literals_Disabled_Blocks_Instance_Overload_And_Unrelated_Same_Name_Methods_And_Types()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        AddProjectToCopiedSolution(workspace.RootPath, "Contracts", "net10.0");
        var appProjectFile = workspace.GetPath("SampleApp", "SampleApp.csproj");
        InjectProjectReference(appProjectFile, "..\\SampleLib\\SampleLib.csproj");
        InjectProjectReference(appProjectFile, "..\\Contracts\\Contracts.csproj");
        AddDependencyInjectionReferences(workspace, "SampleApp");
        var registrationsFile = workspace.GetPath("SampleApp", "ServiceRegistration.cs");
        File.WriteAllText(
            registrationsFile,
            """
            using Microsoft.Extensions.DependencyInjection;
            using SampleLib;

            namespace OtherNs
            {
                public class AnimalService { }
            }

            public class CustomRegistry
            {
                public void AddScoped<T>() { }
            }

            public static class ServiceRegistration
            {
                public static void AddServices(IServiceCollection services, CustomRegistry other)
                {
                    // services.AddSingleton<AnimalService>();
                    /* services.AddScoped<AnimalService>(); */
                    var literal = "services.AddSingleton<AnimalService>();";
            #if false
                    services.AddSingleton<AnimalService>();
            #endif
                    services.AddSingleton<AnimalService>(new AnimalService());
                    other.AddScoped<AnimalService>();
                    services.AddScoped<OtherNs.AnimalService>();
                    services.AddScoped<SampleLib.AnimalService>();
                    _ = literal;
                }
            }
            """);

        var sourceFilePath = workspace.GetPath("SampleLib", "AnimalService.cs");
        InterfaceRouteTestBase.UseAcyclicAnimalServiceSignature(workspace);
        await workspace.LoadAsync(CancellationToken.None);

        var preview = await ExtractAndWireOrchestrator.PreviewExtractAndWireInterfaceAsync(
            workspace.WorkspaceId,
            sourceFilePath,
            "AnimalService",
            "IAnimalService",
            "Contracts",
            updateDiRegistrations: true,
            CancellationToken.None);

        var applyResult = await CompositeApplyOrchestrator.ApplyCompositeAsync(preview.PreviewToken, CompositeAdmission.AdmitAll, CancellationToken.None);
        Assert.IsTrue(applyResult.Success, applyResult.Error);

        var updated = (await File.ReadAllTextAsync(registrationsFile, CancellationToken.None)).ReplaceLineEndings("\n");
        StringAssert.Contains(updated, "// services.AddSingleton<AnimalService>();");
        StringAssert.Contains(updated, "/* services.AddScoped<AnimalService>(); */");
        StringAssert.Contains(updated, "var literal = \"services.AddSingleton<AnimalService>();\";");
        StringAssert.Contains(updated, "#if false\n        services.AddSingleton<AnimalService>();\n#endif");
        StringAssert.Contains(updated, "services.AddSingleton<AnimalService>(new AnimalService());");
        StringAssert.Contains(updated, "other.AddScoped<AnimalService>();");
        StringAssert.Contains(updated, "services.AddScoped<OtherNs.AnimalService>();");
        StringAssert.Contains(updated, "services.AddScoped<global::Contracts.IAnimalService, SampleLib.AnimalService>();");

        await workspace.ReloadAsync(CancellationToken.None);
        await TestInfrastructure.InterfaceExtractionTestContext.AssertCompilesAsync(
            WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId));
    }

    [TestMethod]
    public async Task Extract_And_Wire_Interface_Preview_Declines_When_Type_Already_Implements_Same_Named_Interface()
    {
        // extract-and-wire-interface-duplicate-cross-project regression:
        // When the target type already implements an interface with the same simple name — even
        // from a different project — extract_and_wire_interface_preview must decline immediately
        // with a structured message pointing the caller at extract_interface_cross_project_preview.
        // Pre-fix, the orchestrator delegated to CrossProjectRefactoringService which either
        // produced a duplicate base-type declaration or hit an unrelated file-exists conflict.
        await using var workspace = CreateIsolatedWorkspaceCopy();

        // Create a Contracts project that already declares IAnimalService.
        AddProjectToCopiedSolution(workspace.RootPath, "Contracts", "net10.0");
        var existingInterfaceFile = workspace.GetPath("Contracts", "IAnimalService.cs");
        File.WriteAllText(
            existingInterfaceFile,
            "namespace Contracts;\n\npublic interface IAnimalService\n{\n    System.Collections.Generic.List<SampleLib.IAnimal> GetAllAnimals();\n}\n");

        // Wire SampleLib to already implement IAnimalService from Contracts.
        var sampleLibProjectFile = workspace.GetPath("SampleLib", "SampleLib.csproj");
        InjectProjectReference(sampleLibProjectFile, "..\\Contracts\\Contracts.csproj");
        var sourceFilePath = workspace.GetPath("SampleLib", "AnimalService.cs");
        File.WriteAllText(
            sourceFilePath,
            "using System.Collections.Generic;\nusing Contracts;\n\nnamespace SampleLib;\n\npublic class AnimalService : IAnimalService\n{\n    public List<IAnimal> GetAllAnimals()\n    {\n        return [new Dog(), new Cat()];\n    }\n    public void MakeThemSpeak(System.Collections.Generic.IEnumerable<IAnimal> animals) { }\n    public int CountAnimals(List<IAnimal> animals) => animals.Count;\n    public int CountAnimals(System.Collections.Generic.IEnumerable<IAnimal> animals) => 0;\n}\n");

        await workspace.LoadAsync(CancellationToken.None);

        // Attempting to extract IAnimalService again must produce a structured rejection.
        var ex = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() =>
            ExtractAndWireOrchestrator.PreviewExtractAndWireInterfaceAsync(
                workspace.WorkspaceId,
                sourceFilePath,
                "AnimalService",
                "IAnimalService",
                "Contracts",
                updateDiRegistrations: false,
                CancellationToken.None));

        StringAssert.Contains(ex.Message, "already implements an interface with the requested name and arity (project 'Contracts')",
            $"extract_and_wire_interface_preview must report the duplicate interface. Actual message: {ex.Message}");
        // "AnimalService" is also the tail of "IAnimalService", so this covers the type and interface names.
        Assert.IsFalse(ex.Message.Contains("AnimalService", StringComparison.Ordinal),
            $"the refusal must not echo caller input. Actual message: {ex.Message}");
        StringAssert.Contains(ex.Message, "extract_interface_cross_project_preview",
            $"rejection message must point at extract_interface_cross_project_preview. Actual message: {ex.Message}");
    }

    [TestMethod]
    public async Task Extract_And_Wire_Interface_Preview_Allows_A_Same_Named_Interface_Of_Another_Arity()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        AddProjectToCopiedSolution(workspace.RootPath, "Contracts", "net10.0");
        File.WriteAllText(workspace.GetPath("Contracts", "IAnimalServiceOfT.cs"),
            "namespace Contracts;\n\npublic interface IAnimalService<T> { }\n");
        InjectProjectReference(workspace.GetPath("SampleLib", "SampleLib.csproj"), "..\\Contracts\\Contracts.csproj");
        var sourceFilePath = workspace.GetPath("SampleLib", "AnimalService.cs");
        File.WriteAllText(sourceFilePath,
            "using Contracts;\n\nnamespace SampleLib;\n\npublic class AnimalService : IAnimalService<int>\n{\n    public int Count() => 0;\n}\n");
        await workspace.LoadAsync(CancellationToken.None);

        var preview = await ExtractAndWireOrchestrator.PreviewExtractAndWireInterfaceAsync(
            workspace.WorkspaceId, sourceFilePath, "AnimalService", "IAnimalService", "Contracts",
            updateDiRegistrations: false, CancellationToken.None);

        Assert.IsFalse(string.IsNullOrEmpty(preview.PreviewToken), preview.Description);
    }

    [TestMethod]
    [DataRow(true, "<PackageReference Include=\"Legacy.Package\" VersionOverride=\"1.2.0\" />", "VersionOverride")]
    [DataRow(true, "<PackageReference Include=\"Legacy.Package\"><VersionOverride>1.2.0</VersionOverride></PackageReference>", "VersionOverride")]
    [DataRow(false, "<PackageReference Include=\"Legacy.Package\" VersionOverride=\"1.2.0\"><Version>1.0.0</Version></PackageReference>", "Version")]
    public async Task Migrate_Package_Preview_Leaves_NewVersion_As_The_Only_Version_On_The_Replacement(
        bool central, string reference, string expectedName)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var projectPath = workspace.GetPath("SampleLib", "SampleLib.csproj");
        var projectXml = XDocument.Load(projectPath);
        if (!central)
        {
            projectXml.Root!.Add(new XElement("PropertyGroup", new XElement("ManagePackageVersionsCentrally", "false")));
        }

        projectXml.Root!.Add(new XElement("ItemGroup", XElement.Parse(reference)));
        projectXml.Save(projectPath);
        InjectCentralPackageVersion(workspace.GetPath("Directory.Packages.props"), "Legacy.Package", "1.0.0");
        await workspace.LoadAsync(CancellationToken.None);

        var preview = await PackageMigrationOrchestrator.PreviewMigratePackageAsync(
            workspace.WorkspaceId, "Legacy.Package", "Modern.Package", "2.5.0", CancellationToken.None);
        var applyResult = await CompositeApplyOrchestrator.ApplyCompositeAsync(preview.PreviewToken, CompositeAdmission.AdmitAll, CancellationToken.None);
        Assert.IsTrue(applyResult.Success, applyResult.Error);

        var replacement = XDocument.Load(projectPath).Descendants("PackageReference")
            .Single(element => (string?)element.Attribute("Include") == "Modern.Package");
        var versions = replacement.Attributes().Select(a => (Name: a.Name.LocalName, a.Value))
            .Concat(replacement.Elements().Select(e => (Name: e.Name.LocalName, e.Value)))
            .Where(metadata => metadata.Name is "Version" or "VersionOverride")
            .ToArray();
        CollectionAssert.AreEqual(new[] { (expectedName, "2.5.0") }, versions, replacement.ToString());
    }

    [TestMethod]
    // Release group holds the only other new reference in most rows, so it never covers an unconditional old one.
    [DataRow(false, "Modern.Package", """
        <ItemGroup Condition="'$(TargetFramework)'=='net9.0'">
          <PackageReference Include="Legacy.Package" Version="1.0.0" PrivateAssets="all" />
        </ItemGroup>
        <ItemGroup Condition="'$(TargetFramework)'=='net10.0'">
          <PackageReference Include="Legacy.Package" Version="1.1.0" Condition="'$(OS)'=='Windows_NT'" ExcludeAssets="build" />
          <PackageReference Update="Legacy.Package" Version="1.2.0" />
        </ItemGroup>
        <ItemGroup Condition="'$(Configuration)'=='Release'">
          <PackageReference Update="Legacy.Package" PrivateAssets="all" />
        </ItemGroup>
        """, """
        <ItemGroup Condition="'$(TargetFramework)'=='net9.0'">
          <PackageReference Include="Modern.Package" Version="2.5.0" PrivateAssets="all" />
        </ItemGroup>
        <ItemGroup Condition="'$(TargetFramework)'=='net10.0'">
          <PackageReference Include="Modern.Package" Version="2.5.0" Condition="'$(OS)'=='Windows_NT'" ExcludeAssets="build" />
          <PackageReference Update="Modern.Package" />
        </ItemGroup>
        <ItemGroup Condition="'$(Configuration)'=='Release'">
          <PackageReference Update="Modern.Package" PrivateAssets="all" />
        </ItemGroup>
        """, null, DisplayName = "conditioned includes and updates are renamed in place")]
    [DataRow(false, "Modern.Package", """
        <ItemGroup Condition="'$(TargetFramework)'=='net9.0'">
          <PackageReference Include="Modern.Package" Version="2.5.0" />
        </ItemGroup>
        <ItemGroup Condition="'$(TargetFramework)'=='net10.0'">
          <PackageReference Include="Legacy.Package" Version="1.0.0" />
          <PackageReference Update="Legacy.Package" PrivateAssets="all" />
        </ItemGroup>
        """, """
        <ItemGroup Condition="'$(TargetFramework)'=='net9.0'">
          <PackageReference Include="Modern.Package" Version="2.5.0" />
        </ItemGroup>
        <ItemGroup Condition="'$(TargetFramework)'=='net10.0'">
          <PackageReference Include="Modern.Package" Version="2.5.0" />
          <PackageReference Update="Modern.Package" PrivateAssets="all" />
        </ItemGroup>
        """, "different condition", DisplayName = "new reference under another condition does not cover")]
    [DataRow(false, "Modern.Package", """
        <ItemGroup Condition="'$(TargetFramework)'=='net9.0'">
          <PackageReference Include="Modern.Package" Version="2.5.0" />
          <PackageReference Update="Legacy.Package" PrivateAssets="all" />
        </ItemGroup>
        <ItemGroup Condition="'$(TargetFramework)'=='net10.0'">
          <PackageReference Include="Legacy.Package" Version="1.0.0" />
        </ItemGroup>
        """, """
        <ItemGroup Condition="'$(TargetFramework)'=='net9.0'">
          <PackageReference Include="Modern.Package" Version="2.5.0" />
          <PackageReference Update="Legacy.Package" PrivateAssets="all" />
        </ItemGroup>
        <ItemGroup Condition="'$(TargetFramework)'=='net10.0'">
          <PackageReference Include="Modern.Package" Version="2.5.0" />
        </ItemGroup>
        """, "different condition", DisplayName = "covered update is left alone")]
    [DataRow(false, "Modern.Package", """
        <Choose>
          <When Condition="'$(TargetFramework)'=='net10.0'">
            <ItemGroup>
              <PackageReference Include="Legacy.Package" Version="1.0.0" />
            </ItemGroup>
          </When>
          <Otherwise>
            <ItemGroup>
              <PackageReference Include="Modern.Package" Version="2.5.0" />
            </ItemGroup>
          </Otherwise>
        </Choose>
        """, """
        <Choose>
          <When Condition="'$(TargetFramework)'=='net10.0'">
            <ItemGroup>
              <PackageReference Include="Modern.Package" Version="2.5.0" />
            </ItemGroup>
          </When>
          <Otherwise>
            <ItemGroup>
              <PackageReference Include="Modern.Package" Version="2.5.0" />
            </ItemGroup>
          </Otherwise>
        </Choose>
        """, "different condition", DisplayName = "Otherwise does not cover When")]
    [DataRow(false, "Modern.Package", """
        <ItemGroup>
          <PackageReference Include="Modern.Package" Version="2.0.0" />
        </ItemGroup>
        <ItemGroup Condition="'$(TargetFramework)'=='net10.0'">
          <PackageReference Include="Legacy.Package" Version="1.0.0" />
        </ItemGroup>
        """, """
        <ItemGroup>
          <PackageReference Include="Modern.Package" Version="2.0.0" />
        </ItemGroup>
        """, "Removed 'Legacy.Package' only", DisplayName = "covered include is removed")]
    [DataRow(false, "Legacy.Package", """
        <ItemGroup Condition="'$(TargetFramework)'=='net10.0'">
          <PackageReference Include="Legacy.Package" Version="1.0.0" PrivateAssets="all" />
        </ItemGroup>
        """, """
        <ItemGroup Condition="'$(TargetFramework)'=='net10.0'">
          <PackageReference Include="Legacy.Package" Version="2.5.0" PrivateAssets="all" />
        </ItemGroup>
        """, null, DisplayName = "same id is a version bump")]
    [DataRow(false, "Modern.Package", """
        <ItemGroup>
          <PackageReference Include="Legacy.Package" Version="1.0.0" />
        </ItemGroup>
        <ItemGroup Condition="'$(Configuration)'=='Release'">
          <PackageReference Update="Legacy.Package" PrivateAssets="all" />
          <PackageReference Include="Modern.Package" Version="2.5.0" />
        </ItemGroup>
        """, """
        <ItemGroup>
          <PackageReference Include="Modern.Package" Version="2.5.0" />
        </ItemGroup>
        <ItemGroup Condition="'$(Configuration)'=='Release'">
          <PackageReference Update="Modern.Package" PrivateAssets="all" />
          <PackageReference Include="Modern.Package" Version="2.5.0" />
        </ItemGroup>
        """, "different condition", DisplayName = "update of a renamed include follows it")]
    [DataRow(false, "Modern.Package", """
        <ItemGroup Condition="'$(Configuration)'=='Release'">
          <PackageReference Include="Modern.Package" Version="2.5.0" />
          <PackageReference Include="Legacy.Package" Version="1.0.0" />
        </ItemGroup>
        <ItemGroup>
          <PackageReference Update="Legacy.Package" PrivateAssets="all" />
        </ItemGroup>
        """, """
        <ItemGroup Condition="'$(Configuration)'=='Release'">
          <PackageReference Include="Modern.Package" Version="2.5.0" />
        </ItemGroup>
        <ItemGroup>
          <PackageReference Update="Modern.Package" PrivateAssets="all" />
        </ItemGroup>
        """, "different condition", DisplayName = "uncovered update is renamed when its include is removed")]
    [DataRow(true, "Legacy.Package", """
        <ItemGroup>
          <PackageReference Include="Legacy.Package" />
          <PackageReference Include="Other.Package" />
        </ItemGroup>
        """, """
        <ItemGroup>
          <PackageReference Include="Legacy.Package" />
          <PackageReference Include="Other.Package" />
        </ItemGroup>
        """, null, DisplayName = "same id central bump keeps the declaration")]
    [DataRow(false, "Modern.Package", """
        <ItemGroup>
          <PackageReference Include="Legacy.Package" Version="1.0.0" />
        </ItemGroup>
        <ItemGroup Condition="'$(TargetFramework)'=='net48'">
          <PackageReference Remove="Legacy.Package" />
          <PackageReference Include="Modern.Package" Version="2.5.0" />
        </ItemGroup>
        """, """
        <ItemGroup>
          <PackageReference Include="Modern.Package" Version="2.5.0" />
        </ItemGroup>
        <ItemGroup Condition="'$(TargetFramework)'=='net48'">
          <PackageReference Remove="Modern.Package" />
          <PackageReference Include="Modern.Package" Version="2.5.0" />
        </ItemGroup>
        """, "different condition", DisplayName = "remove follows the renamed include")]
    [DataRow(false, "Modern.Package", """
        <ItemGroup Condition="'$(Configuration)'=='Release'">
          <PackageReference Include="Modern.Package" Version="2.5.0" />
        </ItemGroup>
        <ItemGroup Condition="'$(TargetFramework)'=='net48'">
          <PackageReference Remove="Legacy.Package" />
        </ItemGroup>
        <ItemGroup>
          <PackageReference Include="Legacy.Package" Version="1.0.0" />
        </ItemGroup>
        """, """
        <ItemGroup Condition="'$(Configuration)'=='Release'">
          <PackageReference Include="Modern.Package" Version="2.5.0" />
        </ItemGroup>
        <ItemGroup Condition="'$(TargetFramework)'=='net48'">
          <PackageReference Remove="Legacy.Package" />
        </ItemGroup>
        <ItemGroup>
          <PackageReference Include="Modern.Package" Version="2.5.0" />
        </ItemGroup>
        """, "different condition", DisplayName = "remove ahead of the include is untouched")]
    [DataRow(false, "Modern.Package", """
        <ItemGroup Condition="'$(Configuration)'=='Release'">
          <PackageReference Include="Modern.Package" Version="2.5.0" />
        </ItemGroup>
        <ItemGroup>
          <PackageReference Include="Legacy.Package" Version="1.0.0" />
        </ItemGroup>
        <ItemGroup Condition="'$(TargetFramework)'=='net48'">
          <PackageReference Remove="Legacy.Package" />
        </ItemGroup>
        """, null, null, DisplayName = "remove after both references is refused")]
    public async Task Migrate_Package_Preview_Renames_Old_Items_In_Place(
        bool central, string newPackageId, string before, string? after, string? warningFragment)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var projectPath = workspace.GetPath("SampleLib", "SampleLib.csproj");
        var propsPath = workspace.GetPath("Directory.Packages.props");
        XDocument Project(string body) => XDocument.Parse(
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework>" +
            (central ? "" : "<ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>") +
            "</PropertyGroup>" + body + "</Project>");
        await File.WriteAllTextAsync(projectPath, Project(before).ToString(), CancellationToken.None);
        if (central)
        {
            var props = XDocument.Load(propsPath);
            props.Root!.Add(new XElement("ItemGroup", new XElement("PackageVersion",
                new XAttribute("Include", "Legacy.Package"), new XAttribute("Version", "1.0.0"), new XAttribute("Label", "keep"))));
            props.Save(propsPath);
        }

        await workspace.LoadAsync(CancellationToken.None);
        Task<RefactoringPreviewDto> PreviewAsync() => PackageMigrationOrchestrator.PreviewMigratePackageAsync(
            workspace.WorkspaceId, "Legacy.Package", newPackageId, "2.5.0", CancellationToken.None);

        if (after is null)
        {
            var refusal = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(PreviewAsync);
            StringAssert.Contains(refusal.Message, "cannot be migrated safely");
            return;
        }

        var preview = await PreviewAsync();
        var applyResult = await CompositeApplyOrchestrator.ApplyCompositeAsync(preview.PreviewToken, CompositeAdmission.AdmitAll, CancellationToken.None);
        Assert.IsTrue(applyResult.Success, applyResult.Error);

        var actual = XDocument.Load(projectPath);
        Assert.IsTrue(XNode.DeepEquals(actual, Project(after)), actual.ToString());
        if (warningFragment is null)
        {
            Assert.IsNull(preview.Warnings, string.Join(" | ", preview.Warnings ?? []));
        }
        else
        {
            StringAssert.Contains(string.Join(" | ", preview.Warnings ?? []), warningFragment);
        }

        if (central)
        {
            var declaration = XDocument.Load(propsPath).Descendants("PackageVersion")
                .Single(element => (string?)element.Attribute("Include") == newPackageId);
            Assert.AreEqual("2.5.0", (string?)declaration.Attribute("Version"));
            Assert.AreEqual("keep", (string?)declaration.Attribute("Label"), declaration.ToString());
        }
    }

    private static void InjectPackageReference(string projectFilePath, string packageId)
    {
        var projectXml = XDocument.Load(projectFilePath, LoadOptions.PreserveWhitespace);
        var itemGroup = projectXml.Root?.Elements("ItemGroup").FirstOrDefault(element => element.Elements("PackageReference").Any())
            ?? new XElement("ItemGroup");
        if (itemGroup.Parent is null)
        {
            projectXml.Root?.Add(itemGroup);
        }

        itemGroup.Add(new XElement("PackageReference", new XAttribute("Include", packageId)));
        projectXml.Save(projectFilePath, SaveOptions.DisableFormatting);
    }

    private static void InjectAnalyzerOnlyPackageReference(string projectFilePath, string packageId)
    {
        // migrate-package-preview-misses-analyzer-only-references: an analyzer-only PackageReference
        // carries asset-isolation children — `<PrivateAssets>all</PrivateAssets>` so the assets do
        // not flow transitively to consumers, and `<IncludeAssets>` enumerating the asset kinds
        // (including `analyzers`) that the reference participates in. The replacement built by
        // `migrate_package_preview` must preserve both child elements verbatim.
        var projectXml = XDocument.Load(projectFilePath, LoadOptions.PreserveWhitespace);
        var itemGroup = projectXml.Root?.Elements("ItemGroup").FirstOrDefault(element => element.Elements("PackageReference").Any())
            ?? new XElement("ItemGroup");
        if (itemGroup.Parent is null)
        {
            projectXml.Root?.Add(itemGroup);
        }

        itemGroup.Add(new XElement(
            "PackageReference",
            new XAttribute("Include", packageId),
            new XElement("PrivateAssets", "all"),
            new XElement("IncludeAssets", "runtime; build; native; contentfiles; analyzers; buildtransitive")));
        projectXml.Save(projectFilePath, SaveOptions.DisableFormatting);
    }

    private static void InjectCentralPackageVersion(string packagesPropsPath, string packageId, string version)
    {
        var propsXml = XDocument.Load(packagesPropsPath, LoadOptions.PreserveWhitespace);
        var itemGroup = propsXml.Root?.Elements("ItemGroup").FirstOrDefault(element => element.Elements("PackageVersion").Any())
            ?? new XElement("ItemGroup");
        if (itemGroup.Parent is null)
        {
            propsXml.Root?.Add(itemGroup);
        }

        itemGroup.Add(new XElement("PackageVersion", new XAttribute("Include", packageId), new XAttribute("Version", version)));
        propsXml.Save(packagesPropsPath, SaveOptions.DisableFormatting);
    }

    private static void InjectProjectReference(string projectFilePath, string relativeProjectPath)
    {
        var projectXml = XDocument.Load(projectFilePath, LoadOptions.PreserveWhitespace);
        var itemGroup = projectXml.Root?.Elements("ItemGroup").FirstOrDefault(element => element.Elements("ProjectReference").Any())
            ?? new XElement("ItemGroup");
        if (itemGroup.Parent is null)
        {
            projectXml.Root?.Add(itemGroup);
        }

        itemGroup.Add(new XElement("ProjectReference", new XAttribute("Include", relativeProjectPath)));
        projectXml.Save(projectFilePath, SaveOptions.DisableFormatting);
    }

}

/// <summary>Denies the current user reading one file or listing one directory until disposed.</summary>
internal sealed class ReadDenial : IDisposable
{
    private readonly Action _restore;

    private ReadDenial(Action restore) => _restore = restore;

    public static ReadDenial Apply(string path)
    {
        var denial = new ReadDenial(OperatingSystem.IsWindows() ? DenyAccess(path) : ClearMode(path));
        try
        {
            if (Directory.Exists(path))
                _ = Directory.GetFileSystemEntries(path);
            else
                File.OpenRead(path).Dispose();
        }
        catch (UnauthorizedAccessException)
        {
            return denial;
        }

        denial.Dispose();
        Assert.Inconclusive($"The current user can read '{path}' despite the denial.");
        return null!;
    }

    public void Dispose() => _restore();

    [SupportedOSPlatform("windows")]
    private static Action DenyAccess(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        // FileSystemRights.ReadData and ListDirectory are the same bit.
        var rule = new FileSystemAccessRule(identity.User!, FileSystemRights.ReadData, AccessControlType.Deny);
        if (Directory.Exists(path))
        {
            var directory = new DirectoryInfo(path);
            var security = directory.GetAccessControl();
            security.AddAccessRule(rule);
            directory.SetAccessControl(security);
            return () =>
            {
                security.RemoveAccessRule(rule);
                directory.SetAccessControl(security);
            };
        }

        var file = new FileInfo(path);
        var fileSecurity = file.GetAccessControl();
        fileSecurity.AddAccessRule(rule);
        file.SetAccessControl(fileSecurity);
        return () =>
        {
            fileSecurity.RemoveAccessRule(rule);
            file.SetAccessControl(fileSecurity);
        };
    }

    [UnsupportedOSPlatform("windows")]
    private static Action ClearMode(string path)
    {
        var mode = File.GetUnixFileMode(path);
        File.SetUnixFileMode(path, UnixFileMode.None);
        return () => File.SetUnixFileMode(path, mode);
    }
}
