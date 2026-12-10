// Tests for the ServerSurfaceCatalogAnalyzer (RMCP001 / RMCP002). See
// analyzers/ServerSurfaceCatalogAnalyzer/ServerSurfaceCatalogAnalyzer.cs for the
// analyzer implementation; these tests isolate its three catalog-parity scenarios:
//
//   (a) attributed-but-missing-from-catalog  → expects RMCP001
//   (b) listed-but-not-attributed            → expects RMCP002
//   (c) all-matching                         → no diagnostics
//
// The runtime parity test (SurfaceCatalogTests.ServerSurfaceCatalog_CoversAllRegistered…)
// remains as a belt-and-braces assertion on the full server assembly; these tests
// isolate the analyzer itself against minimal, hand-written fixtures so regressions
// in its matching logic surface at the compile stage rather than at test-run.

using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RoslynMcp.Analyzers.ServerSurfaceCatalog;

namespace RoslynMcp.Tests;

[TestClass]
public sealed class ServerSurfaceCatalogAnalyzerTests
{
    [TestMethod]
    public void TestProject_RestoresExactNet80ReferencePackBeforeTestExecution()
    {
        var expectedPackage = ReferenceAssemblies.Net.Net80.ReferenceAssemblyPackage
            ?? throw new AssertFailedException("ReferenceAssemblies.Net.Net80 must declare a reference-pack package.");
        var testsRoot = Path.Combine(TestFixtureFileSystem.FindRepositoryRoot(), "tests");
        var testProject = XDocument.Load(Path.Combine(testsRoot, "RoslynMcp.Tests", "RoslynMcp.Tests.csproj"));
        var restoreProject = XDocument.Load(Path.Combine(testsRoot, "ReferencePackRestore", "ReferencePackRestore.csproj"));

        var packageDownload = PackageDownloadsOf(restoreProject, expectedPackage.Id).SingleOrDefault();
        Assert.IsNotNull(packageDownload,
            "ReferenceAssemblies.Net.Net80 must be restored before tests run; runtime download is not offline-safe.");
        Assert.AreEqual($"[{expectedPackage.Version}]", (string?)packageDownload.Attribute("Version"),
            "The restore-time package must match ReferenceAssemblies.Net.Net80's exact baseline.");

        // NU1505 guard: a .NETCoreApp project that downloads Microsoft.NETCore.App.Ref collides with the
        // SDK's implicit download of the same id whenever its targeting pack is not installed.
        Assert.IsFalse(PackageDownloadsOf(testProject, expectedPackage.Id).Any(),
            "The net10.0 test project must not download the reference pack itself (NU1505 on SDK roots without the net10 targeting pack).");
        Assert.AreEqual("netstandard2.0", restoreProject.Descendants("TargetFramework").SingleOrDefault()?.Value,
            "The restore-only project must target netstandard2.0, which has no implicit Microsoft.NETCore.App.Ref download.");
        Assert.IsFalse(restoreProject.Descendants("TargetFrameworks").Any(),
            "The restore-only project must declare a single netstandard2.0 target.");

        var restoreReference = testProject.Descendants("ProjectReference").SingleOrDefault(element =>
            ((string?)element.Attribute("Include"))?.Replace('\\', '/').EndsWith(
                "ReferencePackRestore/ReferencePackRestore.csproj", StringComparison.OrdinalIgnoreCase) == true);
        Assert.IsNotNull(restoreReference,
            "Restoring the test project alone must restore the reference pack through its project reference.");
        Assert.AreEqual("false", (string?)restoreReference.Attribute("ReferenceOutputAssembly"),
            "The restore-only project supplies no assembly to the tests.");

        static IEnumerable<XElement> PackageDownloadsOf(XDocument project, string packageId) =>
            project.Descendants("PackageDownload").Where(element => string.Equals(
                (string?)element.Attribute("Include"),
                packageId,
                StringComparison.OrdinalIgnoreCase));
    }

    // Minimal stand-ins for the ModelContextProtocol.Server attribute shapes — only
    // the surface the analyzer actually matches on (the Name named-argument). Using
    // real MCP types would pull in package metadata the analyzer-testing harness has
    // no reason to load; this keeps the test fixture hermetic.
    //
    // The fixtures place these stubs LAST — after any `using` directives — because
    // C# forbids `using` to follow a type declaration (CS1529).
    private const string McpAttributeStubs = """

        namespace ModelContextProtocol.Server
        {
            [System.AttributeUsage(System.AttributeTargets.Method)]
            public sealed class McpServerToolAttribute : System.Attribute
            {
                public string? Name { get; set; }
                public bool ReadOnly { get; set; }
                public bool Destructive { get; set; }
            }

            [System.AttributeUsage(System.AttributeTargets.Method)]
            public sealed class McpServerResourceAttribute : System.Attribute
            {
                public string? Name { get; set; }
            }

            [System.AttributeUsage(System.AttributeTargets.Method)]
            public sealed class McpServerPromptAttribute : System.Attribute
            {
                public string? Name { get; set; }
            }
        }
        """;

    [TestMethod]
    public async Task NoDiagnostics_WhenCatalogAndAttributesAgreeAcrossAllKinds()
    {
        var source = """
            using System.Collections.Generic;
            using ModelContextProtocol.Server;

            namespace RoslynMcp.Host.Stdio.Catalog
            {
                public sealed record SurfaceEntry(string Kind, string Name);

                public static class ServerSurfaceCatalog
                {
                    public static IReadOnlyList<SurfaceEntry> Tools { get; } =
                        new SurfaceEntry[]
                        {
                            Tool("alpha"),
                            Tool("beta"),
                        };

                    public static IReadOnlyList<SurfaceEntry> Resources { get; } =
                        new SurfaceEntry[]
                        {
                            Resource("res_alpha"),
                        };

                    public static IReadOnlyList<SurfaceEntry> Prompts { get; } =
                        new SurfaceEntry[]
                        {
                            Prompt("prompt_alpha"),
                        };

                    private static SurfaceEntry Tool(string name) => new("tool", name);
                    private static SurfaceEntry Resource(string name) => new("resource", name);
                    private static SurfaceEntry Prompt(string name) => new("prompt", name);
                }
            }

            namespace RoslynMcp.Host.Stdio.Tools
            {
                public static class Host
                {
                    [McpServerTool(Name = "alpha")] public static void Alpha() { }
                    [McpServerTool(Name = "beta")] public static void Beta() { }
                    [McpServerResource(Name = "res_alpha")] public static void ResAlpha() { }
                    [McpServerPrompt(Name = "prompt_alpha")] public static void PromptAlpha() { }
                }
            }
            """ + McpAttributeStubs;

        await VerifyAsync(source);
    }

    [TestMethod]
    public async Task RMCP001_WhenAttributedMethodHasNoCatalogEntry()
    {
        var source = """
            using System.Collections.Generic;
            using ModelContextProtocol.Server;

            namespace RoslynMcp.Host.Stdio.Catalog
            {
                public sealed record SurfaceEntry(string Kind, string Name);

                public static class ServerSurfaceCatalog
                {
                    public static IReadOnlyList<SurfaceEntry> Tools { get; } =
                        new SurfaceEntry[]
                        {
                            Tool("alpha"),
                        };

                    public static IReadOnlyList<SurfaceEntry> Resources { get; } =
                        System.Array.Empty<SurfaceEntry>();

                    public static IReadOnlyList<SurfaceEntry> Prompts { get; } =
                        System.Array.Empty<SurfaceEntry>();

                    private static SurfaceEntry Tool(string name) => new("tool", name);
                }
            }

            namespace RoslynMcp.Host.Stdio.Tools
            {
                public static class Host
                {
                    [McpServerTool(Name = "alpha")] public static void Alpha() { }
                    [{|#0:McpServerTool(Name = "beta")|}] public static void Beta() { }
                }
            }
            """ + McpAttributeStubs;

        var expected = new DiagnosticResult("RMCP001", DiagnosticSeverity.Warning)
            .WithLocation(0)
            .WithArguments("beta", "McpServerTool", "Tools");

        await VerifyAsync(source, expected);
    }

    [TestMethod]
    public async Task RMCP002_WhenCatalogEntryHasNoAttribute()
    {
        var source = """
            using System.Collections.Generic;
            using ModelContextProtocol.Server;

            namespace RoslynMcp.Host.Stdio.Catalog
            {
                public sealed record SurfaceEntry(string Kind, string Name);

                public static class ServerSurfaceCatalog
                {
                    public static IReadOnlyList<SurfaceEntry> Tools { get; } =
                        new SurfaceEntry[]
                        {
                            Tool("alpha"),
                            Tool({|#0:"ghost"|}),
                        };

                    public static IReadOnlyList<SurfaceEntry> Resources { get; } =
                        System.Array.Empty<SurfaceEntry>();

                    public static IReadOnlyList<SurfaceEntry> Prompts { get; } =
                        System.Array.Empty<SurfaceEntry>();

                    private static SurfaceEntry Tool(string name) => new("tool", name);
                }
            }

            namespace RoslynMcp.Host.Stdio.Tools
            {
                public static class Host
                {
                    [McpServerTool(Name = "alpha")] public static void Alpha() { }
                }
            }
            """ + McpAttributeStubs;

        var expected = new DiagnosticResult("RMCP002", DiagnosticSeverity.Warning)
            .WithLocation(0)
            .WithArguments("ghost", "Tools", "Tool");

        await VerifyAsync(source, expected);
    }

    [TestMethod]
    public async Task RMCP002_FiresPerKind_WhenResourceEntryIsOrphaned()
    {
        // Guards the kind-pairing arm: an orphan in Resources must say "McpServerResource",
        // not "McpServerTool", even when Tools is otherwise clean.
        var source = """
            using System.Collections.Generic;
            using ModelContextProtocol.Server;

            namespace RoslynMcp.Host.Stdio.Catalog
            {
                public sealed record SurfaceEntry(string Kind, string Name);

                public static class ServerSurfaceCatalog
                {
                    public static IReadOnlyList<SurfaceEntry> Tools { get; } =
                        System.Array.Empty<SurfaceEntry>();

                    public static IReadOnlyList<SurfaceEntry> Resources { get; } =
                        new SurfaceEntry[]
                        {
                            Resource({|#0:"orphan_res"|}),
                        };

                    public static IReadOnlyList<SurfaceEntry> Prompts { get; } =
                        System.Array.Empty<SurfaceEntry>();

                    private static SurfaceEntry Resource(string name) => new("resource", name);
                }
            }
            """ + McpAttributeStubs;

        var expected = new DiagnosticResult("RMCP002", DiagnosticSeverity.Warning)
            .WithLocation(0)
            .WithArguments("orphan_res", "Resources", "Resource");

        await VerifyAsync(source, expected);
    }

    [TestMethod]
    public async Task RMCP001_IsSuppressedOnlyForKindWithNonLiteralCatalogEntry()
    {
        var source = """
            using System.Collections.Generic;
            using ModelContextProtocol.Server;

            namespace RoslynMcp.Host.Stdio.Catalog
            {
                public sealed record SurfaceEntry(string Kind, string Name);

                public static class ServerSurfaceCatalog
                {
                    private static readonly string ToolName = "alpha";

                    public static IReadOnlyList<SurfaceEntry> Tools { get; } =
                        new SurfaceEntry[]
                        {
                            Tool(ToolName),
                        };

                    public static IReadOnlyList<SurfaceEntry> Resources { get; } =
                        System.Array.Empty<SurfaceEntry>();

                    public static IReadOnlyList<SurfaceEntry> Prompts { get; } =
                        System.Array.Empty<SurfaceEntry>();

                    private static SurfaceEntry Tool(string name) => new("tool", name);
                    private static SurfaceEntry Resource(string name) => new("resource", name);
                }
            }

            namespace RoslynMcp.Host.Stdio.Tools
            {
                public static class Host
                {
                    [McpServerTool(Name = "alpha")] public static void Alpha() { }
                    [{|#0:McpServerResource(Name = "missing_resource")|}] public static void MissingResource() { }
                }
            }
            """ + McpAttributeStubs;

        var expected = new DiagnosticResult("RMCP001", DiagnosticSeverity.Warning)
            .WithLocation(0)
            .WithArguments("missing_resource", "McpServerResource", "Resources");

        await VerifyAsync(source, expected);
    }

    private static async Task VerifyAsync(string source, params DiagnosticResult[] expected)
    {
        var test = new CSharpAnalyzerTest<ServerSurfaceCatalogAnalyzer, DefaultVerifier>
        {
            TestCode = source,
            ReferenceAssemblies = ReferenceAssemblies.Net.Net80,
        };
        test.ExpectedDiagnostics.AddRange(expected);
        await test.RunAsync();
    }
}
