using System.Text.Json.Nodes;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using RoslynMcp.Host.Stdio.Diagnostics;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// Configured-root coverage for caller-influenced paths that services read, probe or write, observed
/// on the raw tool surface. Every "outside" file is a synthetic fixture in a per-test temp directory.
/// </summary>
[DoNotParallelize] // apply_with_verify revalidation reads the process-global SecurityOptionsSnapshot.
[TestClass]
public sealed class SanctionedPathSkipWireTests : IsolatedWorkspaceTestBase
{
    private const string OutsideText = "outside the configured roots";

    private static readonly string[] InterfaceTools =
    [
        "extract_interface_cross_project_preview",
        "extract_and_wire_interface_preview",
        "dependency_inversion_preview",
    ];

    private readonly List<string> _outsideDirectories = [];
    private readonly List<string> _links = [];

    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    [TestCleanup]
    public void CleanupOutsideFixtures()
    {
        // Links go first so a recursive delete never walks through one.
        foreach (var link in _links)
        {
            if (Directory.Exists(link))
                Directory.Delete(link);
        }

        foreach (var directory in _outsideDirectories)
            DeleteDirectoryIfExists(directory);
    }

    [TestMethod]
    [DataRow("2025-11-25")]
    [DataRow("2026-07-28")]
    public async Task ScaffoldTest_OutsideReference_IsSkippedWithTheSameWarningWhetherOrNotItExists(string version)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var outside = CreateOutsideDirectory();
        var existing = await WriteMarkerFixtureAsync(outside, "OutsideTests.cs", "Outside");
        var linkInside = CreateLink(workspace.GetPath("SampleLib.Tests", "Linked"), outside);
        await using var session = await StartAsync(workspace.RootPath, workspace.SolutionPath, version);

        var warnings = new List<string>();
        foreach (var reference in new[] { existing, Path.Combine(outside, "MissingTests.cs"), Path.Combine(linkInside, "OutsideTests.cs") })
        {
            var reply = await session.ScaffoldTestAsync(reference);
            Assert.IsFalse(reply.IsError, reply.Raw);
            Assert.IsFalse(reply.Raw.Contains("OutsideMarkerBase", StringComparison.Ordinal), reply.Raw);
            var skipped = reply.Warnings.Where(w => w.Contains(OutsideText, StringComparison.Ordinal)).ToArray();
            Assert.IsNotEmpty(skipped, reply.Raw);
            Assert.IsFalse(reply.Warnings.Any(w => w.Contains("not found on disk", StringComparison.Ordinal)), reply.Raw);
            warnings.Add(string.Join("|", skipped));
        }

        Assert.AreEqual(warnings[0], warnings[1]);
        Assert.AreEqual(warnings[0], warnings[2]);
    }

    [TestMethod]
    public async Task ScaffoldTest_InsideReference_AbsoluteOrRelative_StillShapesTheScaffold()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var inside = await WriteMarkerFixtureAsync(workspace.GetPath("SampleLib.Tests"), "InsideTests.cs", "Inside");
        await using var session = await StartAsync(workspace.RootPath, workspace.SolutionPath);

        foreach (var reference in new[] { inside, Path.GetRelativePath(Environment.CurrentDirectory, inside) })
        {
            var reply = await session.ScaffoldTestAsync(reference);
            Assert.IsFalse(reply.IsError, reply.Raw);
            StringAssert.Contains(reply.Raw, "InsideMarkerBase");
            Assert.IsFalse(reply.Raw.Contains(OutsideText, StringComparison.Ordinal), reply.Raw);
        }
    }

    [TestMethod]
    public async Task FilesReachedThroughALinkInsideTheRoot_KeepCallerPathsForMatchingAndOutput()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var shared = Path.Combine(workspace.RootPath, "linked-target");
        Directory.CreateDirectory(shared);
        await File.WriteAllTextAsync(Path.Combine(shared, "InsideTests.cs"), """
            using System.Text;
            using Microsoft.VisualStudio.TestTools.UnitTesting;

            namespace SampleLib.Tests;

            [TestClass]
            public class InsideTests : InsideMarkerBase { }

            public class InsideMarkerBase { }
            """);
        File.SetLastWriteTimeUtc(Path.Combine(shared, "InsideTests.cs"), DateTime.UtcNow.AddDays(1));
        await File.WriteAllTextAsync(Path.Combine(shared, "LinkedPragma.cs"),
            "#pragma warning disable CS0168\nclass LinkedPragma { }\n#pragma warning restore CS0168\n");
        // Linked before the load, so the project compiles both files under their link paths.
        var link = CreateLink(workspace.GetPath("SampleLib.Tests", "Linked"), shared);
        await using var session = await StartAsync(workspace.RootPath, workspace.SolutionPath);

        foreach (var reference in new[] { Path.Combine(link, "InsideTests.cs"), null })
        {
            var reply = await session.ScaffoldTestAsync(reference);
            Assert.IsFalse(reply.IsError, reply.Raw);
            StringAssert.Contains(reply.Raw, "InsideMarkerBase");
            // The unused sibling using is dropped only when the link path matched the compilation tree.
            Assert.IsFalse(reply.Raw.Contains("using System.Text;", StringComparison.Ordinal), reply.Raw);
            Assert.IsFalse(reply.Raw.Contains(OutsideText, StringComparison.Ordinal), reply.Raw);
        }

        var linkedPragma = Path.Combine(link, "LinkedPragma.cs");
        var verify = await session.VerifyPragmaAsync(linkedPragma, 2);
        Assert.IsFalse(verify.IsError, verify.Raw);
        Assert.IsTrue(verify.Payload["suppresses"]!.GetValue<bool>(), verify.Raw);
        Assert.AreEqual(Path.GetFullPath(linkedPragma), verify.Payload["filePath"]!.GetValue<string>(), verify.Raw);
    }

    [TestMethod]
    public async Task InferredSiblingsBehindADirectoryLink_AreNotRead()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var outside = CreateOutsideDirectory();
        var existing = await WriteMarkerFixtureAsync(outside, "OutsideTests.cs", "Outside");
        File.SetLastWriteTimeUtc(existing, DateTime.UtcNow.AddDays(1));
        await using var session = await StartAsync(workspace.RootPath, workspace.SolutionPath);
        CreateLink(workspace.GetPath("SampleLib.Tests", "Linked"), outside);

        var single = await session.ScaffoldTestAsync(referenceTestFile: null);
        var first = await session.CallAsync("scaffold_first_test_file_preview", new()
        {
            ["serviceMetadataName"] = "SampleLib.Dog",
            ["testProjectName"] = "SampleLib.Tests",
        });

        foreach (var reply in new[] { single, first })
        {
            Assert.IsFalse(reply.IsError, reply.Raw);
            Assert.IsFalse(reply.Raw.Contains("OutsideMarkerBase", StringComparison.Ordinal), reply.Raw);
            Assert.IsTrue(reply.Warnings.Any(w => w.Contains(OutsideText, StringComparison.Ordinal)), reply.Raw);
        }
    }

    [TestMethod]
    [DataRow("2025-11-25")]
    [DataRow("2026-07-28")]
    public async Task VerifyPragma_OutsideFile_IsNotRead(string version)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var outside = CreateOutsideDirectory();
        var existing = Path.Combine(outside, "Outside.cs");
        await File.WriteAllTextAsync(existing,
            "#pragma warning disable CS0168\nclass Outside { }\n#pragma warning restore CS0168\n");
        await using var session = await StartAsync(workspace.RootPath, workspace.SolutionPath, version);

        var replies = new List<JsonObject>();
        foreach (var path in new[] { existing, Path.Combine(outside, "Missing.cs") })
        {
            var reply = await session.VerifyPragmaAsync(path, 2);
            Assert.IsFalse(reply.IsError, reply.Raw);
            Assert.IsFalse(reply.Payload["suppresses"]!.GetValue<bool>(), reply.Raw);
            Assert.IsNull(reply.Payload["disableLine"], reply.Raw);
            Assert.IsNull(reply.Payload["restoreLine"], reply.Raw);
            Assert.IsNull(reply.Payload["diagnosticFiresAtLine"], reply.Raw);
            StringAssert.Contains(reply.Payload["reason"]!.GetValue<string>(), OutsideText);
            Assert.AreEqual("outside-configured-roots",
                reply.Payload["diagnosticFiresAtLineUnavailableReason"]!.GetValue<string>(), reply.Raw);
            replies.Add(reply.Payload);
        }

        Assert.AreEqual(replies[0]["reason"]!.GetValue<string>(), replies[1]["reason"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task SplitService_OutsideHostRegistrationFile_IsSkippedWithoutScanOrNotFoundWarning()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var outside = CreateOutsideDirectory();
        var existing = Path.Combine(outside, "Registrations.cs");
        await File.WriteAllTextAsync(existing, "services.AddTransient<SplitTarget>(); // OUTSIDE-MARKER-LINE\n");
        var insideRegistration = workspace.GetPath("SampleLib", "InsideRegistrations.cs");
        await File.WriteAllTextAsync(insideRegistration, "// services.AddTransient<SplitTarget>();\n");
        var source = await WriteSplitSourceAsync(workspace.RootPath);
        await using var session = await StartAsync(workspace.RootPath, workspace.SolutionPath);

        var warnings = new List<string>();
        foreach (var host in new[] { existing, Path.Combine(outside, "Missing.cs") })
        {
            var reply = await session.SplitAsync(source, "SplitTargetPart", host);
            Assert.IsFalse(reply.IsError, reply.Raw);
            Assert.IsFalse(reply.Raw.Contains("OUTSIDE-MARKER-LINE", StringComparison.Ordinal), reply.Raw);
            Assert.IsFalse(reply.Raw.Contains("InsideRegistrations", StringComparison.Ordinal), reply.Raw);
            Assert.IsFalse(reply.Warnings.Any(w => w.Contains("DI registration for", StringComparison.Ordinal)), reply.Raw);
            var skipped = reply.Warnings.Where(w => w.Contains(OutsideText, StringComparison.Ordinal)).ToArray();
            Assert.HasCount(1, skipped, reply.Raw);
            warnings.Add(skipped[0]);
        }

        Assert.AreEqual(warnings[0], warnings[1]);
    }

    [TestMethod]
    public async Task SplitService_OutsideHostRegistrationFile_StillRewritesTheSourceFileRegistration()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var outside = CreateOutsideDirectory();
        var source = await WriteSplitSourceAsync(workspace.RootPath);
        await File.AppendAllTextAsync(source,
            "\npublic static class SourceRegistrations\n{\n    public static void Add(IServiceCollection services)\n    {\n        services.AddTransient<SplitTarget>();\n    }\n}\n");
        await using var session = await StartAsync(workspace.RootPath, workspace.SolutionPath);

        var reply = await session.SplitAsync(source, "SplitTargetPart", Path.Combine(outside, "Missing.cs"));

        Assert.IsFalse(reply.IsError, reply.Raw);
        Assert.HasCount(1, reply.Warnings.Where(w => w.Contains(OutsideText, StringComparison.Ordinal)).ToArray(), reply.Raw);
        Assert.IsTrue(reply.Raw.Contains("AddTransient\\u003CSplitTargetPart", StringComparison.Ordinal)
            || reply.Raw.Contains("AddTransient<SplitTargetPart", StringComparison.Ordinal), reply.Raw);
    }

    [TestMethod]
    public async Task SplitService_LinkedRegistrationFileOutsideRoots_IsNotRewritten()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var outside = CreateOutsideDirectory();
        var linked = Path.Combine(outside, "LinkedRegistrations.cs");
        await File.WriteAllTextAsync(linked,
            "namespace SampleLib;\n\npublic sealed class Shim { public void AddTransient<T>() { } }\n\n" +
            "public static class OutsideRegistrations\n{\n    public static void Add(Shim services)\n    {\n        services.AddTransient<SplitTarget>(); // OUTSIDE-MARKER-LINE\n    }\n}\n");
        var projectPath = workspace.GetPath("SampleLib", "SampleLib.csproj");
        var project = XDocument.Load(projectPath);
        project.Root!.Add(new XElement("ItemGroup", new XElement("Compile",
            new XAttribute("Include", linked), new XAttribute("Link", "LinkedRegistrations.cs"))));
        project.Save(projectPath);
        var source = await WriteSplitSourceAsync(workspace.RootPath);
        await using var session = await StartAsync(workspace.RootPath, workspace.SolutionPath);

        var reply = await session.SplitAsync(source, "SplitTargetPart", hostRegistrationFile: null);

        Assert.IsFalse(reply.IsError, reply.Raw);
        Assert.HasCount(1, reply.Warnings.Where(w => w.Contains(OutsideText, StringComparison.Ordinal)).ToArray(), reply.Raw);
        Assert.IsFalse(reply.Raw.Contains("OUTSIDE-MARKER-LINE", StringComparison.Ordinal), reply.Raw);
    }

    [TestMethod]
    public async Task SplitService_WithHost_DoesNotScanALinkedFileOutsideRootsForTryAdd()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var outside = CreateOutsideDirectory();
        var linked = Path.Combine(outside, "LinkedTryAdd.cs");
        await File.WriteAllTextAsync(linked,
            "namespace SampleLib;\n\npublic sealed class TryShim { public void TryAddSingleton<T>() { } }\n\n" +
            "public static class OutsideTryAdd\n{\n    public static void Add(TryShim services)\n    {\n        services.TryAddSingleton<SplitTarget>(); // OUTSIDE-MARKER-LINE\n    }\n}\n");
        var projectPath = workspace.GetPath("SampleLib", "SampleLib.csproj");
        var project = XDocument.Load(projectPath);
        project.Root!.Add(new XElement("ItemGroup", new XElement("Compile",
            new XAttribute("Include", linked), new XAttribute("Link", "LinkedTryAdd.cs"))));
        project.Save(projectPath);
        var source = await WriteSplitSourceAsync(workspace.RootPath);
        var host = Path.Combine(workspace.RootPath, "SampleLib", "ChosenHost.cs");
        await File.WriteAllTextAsync(host, "namespace SampleLib;\n\npublic static class ChosenHost { }\n");
        await using var session = await StartAsync(workspace.RootPath, workspace.SolutionPath);

        var reply = await session.SplitAsync(source, "SplitTargetPart", host);

        Assert.IsFalse(reply.IsError, reply.Raw);
        Assert.IsFalse(reply.Warnings.Any(w => w.Contains(OutsideText, StringComparison.Ordinal)), reply.Raw);
        Assert.IsFalse(reply.Raw.Contains("LinkedTryAdd", StringComparison.Ordinal), reply.Raw);
    }

    [TestMethod]
    public async Task SplitService_OutsidePartitionDestination_RefusesIdenticallyWhetherOrNotItExists()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var outside = CreateOutsideDirectory();
        await File.WriteAllTextAsync(Path.Combine(outside, "Existing.cs"), "class Existing { }\n");
        var source = await WriteSplitSourceAsync(workspace.RootPath);

        var link = CreateLink(workspace.GetPath("SampleLib", "LinkedOut"), outside);
        await File.WriteAllTextAsync(
            Path.Combine(outside, "SplitTarget.cs"),
            "namespace SampleLib;\n\npublic sealed class SplitTarget\n{\n    public int Add(int a, int b) => a + b;\n}\n");
        var linkedSource = Path.Combine(link, "SplitTarget.cs");

        await using var session = await StartAsync(workspace.RootPath, workspace.SolutionPath);

        // (a) Outside absolute/relative path strings as partitionTypeName are refused by identifier validation.
        var forms = new Func<string, string>[]
        {
            name => Path.Combine(outside, name),
            name => Path.GetRelativePath(Path.GetDirectoryName(source)!, Path.Combine(outside, name)),
        };
        foreach (var form in forms)
        {
            var existing = await session.SplitAsync(source, form("Existing"), hostRegistrationFile: null);
            var missing = await session.SplitAsync(source, form("Missing"), hostRegistrationFile: null);
            Assert.IsTrue(existing.IsError, existing.Raw);
            Assert.IsTrue(missing.IsError, missing.Raw);
            Assert.AreEqual(Refusal(existing), Refusal(missing));
            StringAssert.Contains(Refusal(missing), "valid C# identifier");
            Assert.IsFalse(missing.Raw.Contains("previewToken", StringComparison.Ordinal), missing.Raw);
        }

        // (b) Valid C# identifiers whose destination resolves through an outside directory link are refused by sanctioned-root validation.
        var linkedExisting = await session.SplitAsync(linkedSource, "Existing", hostRegistrationFile: null);
        var linkedMissing = await session.SplitAsync(linkedSource, "Missing", hostRegistrationFile: null);
        Assert.IsTrue(linkedExisting.IsError, linkedExisting.Raw);
        Assert.IsTrue(linkedMissing.IsError, linkedMissing.Raw);
        Assert.AreEqual(Refusal(linkedExisting), Refusal(linkedMissing));
        StringAssert.Contains(Refusal(linkedMissing), "sanctioned");
        Assert.IsFalse(linkedMissing.Raw.Contains("previewToken", StringComparison.Ordinal), linkedMissing.Raw);

        Assert.IsFalse(File.Exists(Path.Combine(outside, "Missing.cs")));
    }

    [TestMethod]
    public Task SplitClass_OutsideNewFile_RefusesIdenticallyWhetherOrNotItExists() =>
        AssertOutsideWriteDestinationRefusesIdenticallyAsync(
            (session, source, destination) => session.CallAsync("split_class_preview", new()
            {
                ["filePath"] = source,
                ["typeName"] = "SplitTarget",
                ["memberNames"] = new[] { "Add" },
                ["newFileName"] = destination + ".cs",
            }));

    [TestMethod]
    public async Task InterfacePreviews_OutsideDestination_RefuseIdenticallyWhetherOrNotItExists()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var (source, contracts) = await PrepareInterfaceFixtureAsync(workspace.RootPath);
        var outside = CreateOutsideDirectory();
        await File.WriteAllTextAsync(Path.Combine(outside, "Existing.cs"), "class Existing { }\n");
        await using var session = await StartAsync(workspace.RootPath, workspace.SolutionPath);

        var forms = new Func<string, string>[]
        {
            name => Path.Combine(outside, name),
            name => "IFoo//../" + Path.GetRelativePath(contracts, Path.Combine(outside, name)),
        };
        foreach (var tool in InterfaceTools)
        {
            foreach (var form in forms)
            {
                var existing = await session.ExtractAsync(tool, source, form("Existing"));
                var missing = await session.ExtractAsync(tool, source, form("Missing"));
                Assert.IsTrue(existing.IsError, $"{tool}: {existing.Raw}");
                Assert.IsTrue(missing.IsError, $"{tool}: {missing.Raw}");
                Assert.AreEqual(Refusal(existing), Refusal(missing), tool);
                Assert.IsFalse(missing.Raw.Contains("previewToken", StringComparison.Ordinal), missing.Raw);
            }
        }
    }

    [TestMethod]
    public async Task InterfacePreviews_NonPlainNameResolvingToAnExistingFileInsideRoots_StillRefuse()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var (source, contracts) = await PrepareInterfaceFixtureAsync(workspace.RootPath);
        var existing = Path.Combine(contracts, "Existing.cs");
        const string content = "namespace Contracts; public class OtherPlaceholder { }\n";
        await File.WriteAllTextAsync(existing, content);
        await using var session = await StartAsync(workspace.RootPath, workspace.SolutionPath);

        foreach (var tool in InterfaceTools)
        {
            var nonPlain = await session.ExtractAsync(tool, source, "IFoo//../Existing");
            Assert.IsTrue(nonPlain.IsError, $"{tool}: {nonPlain.Raw}");
            StringAssert.Contains(nonPlain.Raw, "Provide a valid C# identifier for interfaceName", tool);
            Assert.AreEqual(content, await File.ReadAllTextAsync(existing), tool);

            var validCollision = await session.ExtractAsync(tool, source, "Existing");
            Assert.IsTrue(validCollision.IsError, $"{tool}: {validCollision.Raw}");
            StringAssert.Contains(validCollision.Raw, "Target interface file already exists", tool);
            Assert.AreEqual(content, await File.ReadAllTextAsync(existing), tool);
        }
    }

    [TestMethod]
    public async Task ApplyWithVerify_PreviewWithAnOutsideWritePath_IsRefused()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var source = workspace.GetPath("SampleLib", "Pair.cs");
        await File.WriteAllTextAsync(source,
            "namespace SampleLib;\n\npublic class PairFirst { }\n\npublic class PairSecond { }\n");
        var target = Path.Combine(CreateOutsideDirectory(), "PairSecond.cs");
        var previous = SecurityOptionsSnapshot.Value;
        SecurityOptionsSnapshot.Value = new SecurityOptions { SanctionedRoots = [workspace.RootPath] };
        try
        {
            await using var session = await StartAsync(workspace.RootPath, workspace.SolutionPath);
            var preview = await session.CallAsync("move_type_to_file_preview", new()
            {
                ["sourceFilePath"] = source,
                ["typeName"] = "PairSecond",
                ["targetFilePath"] = target,
            });
            Assert.IsFalse(preview.IsError, preview.Raw);

            var applied = await session.CallAsync("apply_with_verify", new()
            {
                ["previewToken"] = preview.Payload["previewToken"]!.GetValue<string>(),
            }, includeWorkspaceId: false);

            Assert.IsTrue(applied.IsError, applied.Raw);
            StringAssert.Contains(applied.Raw, "sanctioned");
            Assert.IsFalse(File.Exists(target), applied.Raw);
        }
        finally
        {
            SecurityOptionsSnapshot.Value = previous;
        }
    }

    [TestMethod]
    public async Task ScaffoldTest_FailOpenWithoutRoots_StillReadsTheReference()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var reference = await WriteMarkerFixtureAsync(CreateOutsideDirectory(), "OutsideTests.cs", "Outside");
        await using var session = await StartAsync(
            new SecurityOptions { PathValidationFailOpen = true }, workspace.SolutionPath);

        var reply = await session.ScaffoldTestAsync(reference);

        Assert.IsFalse(reply.IsError, reply.Raw);
        StringAssert.Contains(reply.Raw, "OutsideMarkerBase");
    }

    [TestMethod]
    public async Task ScaffoldTest_ExpansionGrant_StillReadsASiblingDirectoryReference()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var sibling = Path.Combine(Path.GetDirectoryName(workspace.RootPath)!,
            Path.GetFileName(workspace.RootPath) + "-sibling");
        Directory.CreateDirectory(sibling);
        _outsideDirectories.Add(sibling);
        var reference = await WriteMarkerFixtureAsync(sibling, "SiblingTests.cs", "Sibling");
        await using var session = await StartAsync(
            new SecurityOptions { SanctionedRoots = [workspace.RootPath], AllowRootExpansion = true },
            workspace.SolutionPath,
            expandSanctionedRoots: true);

        var reply = await session.ScaffoldTestAsync(reference);

        Assert.IsFalse(reply.IsError, reply.Raw);
        StringAssert.Contains(reply.Raw, "SiblingMarkerBase");
    }

    /// <summary>
    /// Sends an absolute and a relative destination (without extension) outside the roots, once where
    /// the file exists and once where it does not.
    /// </summary>
    private async Task AssertOutsideWriteDestinationRefusesIdenticallyAsync(
        Func<Session, string, string, Task<Reply>> preview)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var outside = CreateOutsideDirectory();
        await File.WriteAllTextAsync(Path.Combine(outside, "Existing.cs"), "class Existing { }\n");
        var source = await WriteSplitSourceAsync(workspace.RootPath);
        await using var session = await StartAsync(workspace.RootPath, workspace.SolutionPath);

        var forms = new Func<string, string>[]
        {
            name => Path.Combine(outside, name),
            name => Path.GetRelativePath(Path.GetDirectoryName(source)!, Path.Combine(outside, name)),
        };
        foreach (var form in forms)
        {
            var existing = await preview(session, source, form("Existing"));
            var missing = await preview(session, source, form("Missing"));
            Assert.IsTrue(existing.IsError, existing.Raw);
            Assert.IsTrue(missing.IsError, missing.Raw);
            Assert.AreEqual(Refusal(existing), Refusal(missing));
            StringAssert.Contains(Refusal(missing), "sanctioned");
            Assert.IsFalse(missing.Raw.Contains("previewToken", StringComparison.Ordinal), missing.Raw);
        }

        Assert.IsFalse(File.Exists(Path.Combine(outside, "Missing.cs")));
    }

    private string CreateOutsideDirectory()
    {
        var path = Path.Combine(TestTempRoot.Current, "outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        _outsideDirectories.Add(path);
        return path;
    }

    private string CreateLink(string linkPath, string targetPath)
    {
        if (OperatingSystem.IsWindows())
            WindowsDirectoryJunction.Create(linkPath, targetPath);
        else
            Directory.CreateSymbolicLink(linkPath, targetPath);
        // Cleanup runs in order, and a link must go before the directory that holds or backs it.
        _links.Add(linkPath);
        return linkPath;
    }

    private static async Task<string> WriteMarkerFixtureAsync(string directory, string fileName, string marker)
    {
        var path = Path.Combine(directory, fileName);
        await File.WriteAllTextAsync(path, $$"""
            using Microsoft.VisualStudio.TestTools.UnitTesting;

            namespace SampleLib.Tests;

            [TestClass]
            public class {{marker}}Tests : {{marker}}MarkerBase
            {
                [TestMethod]
                public void {{marker}}MarkerMethod() { }
            }

            // The scaffolder takes its pattern from the first class, so the base type follows it.
            public class {{marker}}MarkerBase { }
            """);
        return path;
    }

    private static async Task<string> WriteSplitSourceAsync(string rootPath)
    {
        var path = Path.Combine(rootPath, "SampleLib", "SplitTarget.cs");
        await File.WriteAllTextAsync(path,
            "namespace SampleLib;\n\npublic class SplitTarget\n{\n    public int Add(int value) => value + 1;\n}\n");
        return path;
    }

    private static async Task<(string Source, string Contracts)> PrepareInterfaceFixtureAsync(string rootPath)
    {
        AddProjectToCopiedSolution(rootPath, "Contracts", "net10.0");
        var source = Path.Combine(rootPath, "SampleLib", "Calculator.cs");
        await File.WriteAllTextAsync(source,
            "namespace SampleLib;\n\npublic class Calculator\n{\n    public int Add(int value) => value + 1;\n}\n");
        return (source, Path.Combine(rootPath, "Contracts"));
    }

    private static string Refusal(Reply reply) =>
        $"{reply.Payload["category"]?.GetValue<string>()}: {reply.Payload["message"]?.GetValue<string>()}";

    private static Task<Session> StartAsync(string root, string solutionPath, string? version = null) =>
        StartAsync(new SecurityOptions { SanctionedRoots = [root] }, solutionPath, version);

    private static async Task<Session> StartAsync(
        SecurityOptions options, string solutionPath, string? version = null, bool expandSanctionedRoots = false)
    {
        var harness = await ProductionParityMcpHarness.CreateAsync("sanctioned-path-skip", version,
            services => services.AddSingleton(options));
        var loaded = await harness.Client.CallToolAsync("workspace_load",
            new Dictionary<string, object?>
            {
                ["path"] = solutionPath,
                ["autoRestore"] = false,
                ["expandSanctionedRoots"] = expandSanctionedRoots,
            },
            cancellationToken: CancellationToken.None);
        var text = loaded.Content.OfType<TextContentBlock>().Single().Text;
        Assert.IsFalse(loaded.IsError == true, text);
        return new Session(harness, JsonNode.Parse(text)!["workspaceId"]!.GetValue<string>());
    }

    private sealed record Reply(bool IsError, JsonObject Payload, string Raw)
    {
        public IReadOnlyList<string> Warnings =>
            Payload["warnings"] is JsonArray warnings ? [.. warnings.Select(w => w!.GetValue<string>())] : [];
    }

    private sealed class Session(InMemoryMcpClientServerHarness harness, string workspaceId) : IAsyncDisposable
    {
        public async Task<Reply> CallAsync(
            string tool, Dictionary<string, object?> arguments, bool includeWorkspaceId = true)
        {
            if (includeWorkspaceId)
                arguments["workspaceId"] = workspaceId;
            var result = await harness.Client.CallToolAsync(tool, arguments, cancellationToken: CancellationToken.None);
            var raw = result.Content.OfType<TextContentBlock>().Single().Text;
            Console.WriteLine($"OBSERVED tool={tool} response={raw}");
            return new Reply(result.IsError == true, JsonNode.Parse(raw)!.AsObject(), raw);
        }

        public Task<Reply> ScaffoldTestAsync(string? referenceTestFile) => CallAsync("scaffold_test_preview", new()
        {
            ["testProjectName"] = "SampleLib.Tests",
            ["targetTypeName"] = "Dog",
            ["referenceTestFile"] = referenceTestFile,
        });

        public Task<Reply> VerifyPragmaAsync(string filePath, int line) => CallAsync("verify_pragma_suppresses", new()
        {
            ["filePath"] = filePath,
            ["line"] = line,
            ["diagnosticId"] = "CS0168",
        });

        public Task<Reply> SplitAsync(string sourceFilePath, string partitionTypeName, string? hostRegistrationFile) =>
            CallAsync("split_service_with_di_preview", new()
            {
                ["sourceFilePath"] = sourceFilePath,
                ["sourceType"] = "SplitTarget",
                ["partitions"] = new[] { new { typeName = partitionTypeName, memberNames = new[] { "Add" } } },
                ["hostRegistrationFile"] = hostRegistrationFile,
            });

        public Task<Reply> ExtractAsync(string tool, string filePath, string interfaceName) => CallAsync(tool, new()
        {
            ["filePath"] = filePath,
            ["typeName"] = "Calculator",
            ["interfaceName"] = interfaceName,
            [tool == "dependency_inversion_preview" ? "interfaceProjectName" : "targetProjectName"] = "Contracts",
        });

        public ValueTask DisposeAsync() => harness.DisposeAsync();
    }
}
