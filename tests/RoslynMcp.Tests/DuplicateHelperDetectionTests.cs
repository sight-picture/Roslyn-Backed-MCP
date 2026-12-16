using System.Net.Http;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// Unit tests for <see cref="UnusedCodeAnalyzer.FindDuplicateHelpersAsync"/>. Uses an
/// in-memory <see cref="AdhocWorkspace"/> seeded with the BCL reference set so that
/// semantic-model binding reaches <c>System.String</c>, <c>System.ArgumentException</c>,
/// etc. — the detector needs to see that a delegation target lives in a non-source
/// assembly to flag a helper as a library reinvention.
/// </summary>
[TestClass]
public sealed class DuplicateHelperDetectionTests
{
    private readonly List<UnusedCodeAnalyzerTestHarness> _harnesses = [];

    [TestCleanup]
    public async Task CleanupAsync()
    {
        try
        {
            await CleanupFailureCollector.RunAsync(
                "Failed to dispose analyzer fixtures.",
                _harnesses.Select(harness => CleanupFailureCollector.FromAction(harness.Dispose)).ToArray());
        }
        finally
        {
            _harnesses.Clear();
        }
    }

    private const string WorkspaceId = "dup-helper-test-ws";

    [TestMethod]
    public async Task FindDuplicateHelpers_ExpressionBodiedDelegateToBcl_IsDetected()
    {
        // The canonical shape from the initiative: an internal static class whose only
        // method is an expression-bodied forwarder into a BCL primitive.
        const string source = """
            namespace Sample;
            internal static class StringHelper
            {
                public static bool IsNullOrWhiteSpace(string s) => string.IsNullOrWhiteSpace(s);
            }
            """;

        var analyzer = BuildAnalyzerWithSource(source);

        var hits = await analyzer.FindDuplicateHelpersAsync(
            WorkspaceId,
            new DuplicateHelperAnalysisOptions(),
            default);

        Assert.AreEqual(1, hits.Count, "Expected a single hit for the BCL-forwarding helper.");
        var hit = hits[0];
        Assert.AreEqual("IsNullOrWhiteSpace", hit.SymbolName);
        Assert.AreEqual("StringHelper", hit.ContainingType);
        Assert.IsTrue(
            hit.CanonicalTarget.Contains("IsNullOrWhiteSpace", StringComparison.Ordinal),
            $"Canonical target should point at string.IsNullOrWhiteSpace; got '{hit.CanonicalTarget}'.");
        // BCL symbols live in System.Private.CoreLib on .NET Core / modern runtimes; the
        // assembly name is stable across test hosts. Loosely assert it's non-empty and
        // not the current (test) assembly.
        Assert.IsFalse(string.IsNullOrEmpty(hit.CanonicalTargetAssembly));
        Assert.AreNotEqual("TestAsm", hit.CanonicalTargetAssembly);
        Assert.AreEqual("high", hit.Confidence, "Expression-bodied single delegation is a high-confidence hit.");
    }

    [TestMethod]
    public async Task FindDuplicateHelpers_DomainSpecificWrapper_IsNotDetected()
    {
        // The negative half of the validation fixture: a helper that does real work
        // (composition, formatting) rather than a pure library-primitive re-wrap. The
        // body is larger than 2 statements and its final statement is a .NET method
        // call — but the body as a whole is NOT a re-wrap.
        const string source = """
            namespace Sample;
            internal static class StringHelper
            {
                public static string NormalizeForMyDomain(string s)
                {
                    var trimmed = s.Trim();
                    var lowered = trimmed.ToLowerInvariant();
                    var prefixed = "my-" + lowered;
                    return prefixed.Replace(' ', '-');
                }

                public static bool ObserveThenCheck(string s)
                {
                    System.GC.KeepAlive(s);
                    return string.IsNullOrWhiteSpace(s);
                }
            }
            """;

        var analyzer = BuildAnalyzerWithSource(source);

        var hits = await analyzer.FindDuplicateHelpersAsync(
            WorkspaceId,
            new DuplicateHelperAnalysisOptions(),
            default);

        Assert.AreEqual(0, hits.Count,
            "Multi-statement domain-specific wrappers must not be flagged as library reinventions. " +
            "Got: " + string.Join(", ", hits.Select(h => h.SymbolName)));
    }

    [TestMethod]
    public async Task FindDuplicateHelpers_NullGuardPlusDelegation_IsMediumConfidence()
    {
        // Two-statement shape — first is a guard (not itself an invocation), second is
        // the delegation. Conservative detection: flagged, but with medium confidence
        // since the helper adds a caller-friendly NRE-avoidance layer on top of the
        // BCL primitive.
        const string source = """
            namespace Sample;
            internal static class StringHelper
            {
                public static bool IsNullOrWhiteSpace(string s)
                {
                    if (s is null) return true;
                    return string.IsNullOrWhiteSpace(s);
                }
            }
            """;

        var analyzer = BuildAnalyzerWithSource(source);

        var hits = await analyzer.FindDuplicateHelpersAsync(
            WorkspaceId,
            new DuplicateHelperAnalysisOptions(),
            default);

        Assert.AreEqual(1, hits.Count);
        Assert.AreEqual("medium", hits[0].Confidence, "Two-statement guard + delegation is medium confidence.");
    }

    [TestMethod]
    public async Task FindDuplicateHelpers_PublicHelperOnPublicStaticClass_IsNotDetected()
    {
        // Effective accessibility = Public (method public on public static class). That's
        // a library-API surface, not a private reinvention — out of scope for this tool.
        const string source = """
            namespace Sample;
            public static class StringHelper
            {
                public static bool IsNullOrWhiteSpace(string s) => string.IsNullOrWhiteSpace(s);
            }
            """;

        var analyzer = BuildAnalyzerWithSource(source);

        var hits = await analyzer.FindDuplicateHelpersAsync(
            WorkspaceId,
            new DuplicateHelperAnalysisOptions(),
            default);

        Assert.AreEqual(0, hits.Count,
            "Public helpers on public static classes are library API, not reinventions.");
    }

    [TestMethod]
    public async Task FindDuplicateHelpers_HelperDelegatingToSameSolution_IsNotDetected()
    {
        // The delegation target must live in a non-source (referenced) assembly. A helper
        // whose body calls another symbol in the same solution is a legitimate internal
        // re-export, not a BCL/NuGet reinvention.
        const string source = """
            namespace Sample;
            internal static class Forwarder
            {
                public static int Double(int x) => InternalMath.Double(x);
            }
            internal static class InternalMath
            {
                public static int Double(int x) => x + x;
            }
            """;

        var analyzer = BuildAnalyzerWithSource(source);

        var hits = await analyzer.FindDuplicateHelpersAsync(
            WorkspaceId,
            new DuplicateHelperAnalysisOptions(),
            default);

        Assert.AreEqual(0, hits.Count,
            "Helpers delegating to same-solution targets must not be flagged.");
    }

    [TestMethod]
    public async Task FindDuplicateHelpers_HelperOnNonStaticClass_IsNotDetected()
    {
        // The detector gates on the containing type being `static class` — the idiomatic
        // helper shape. Methods on a regular (non-static) class are out of scope even if
        // they happen to be a single BCL delegation.
        const string source = """
            namespace Sample;
            internal class NotAHelper
            {
                public static bool IsNullOrWhiteSpace(string s) => string.IsNullOrWhiteSpace(s);
            }
            """;

        var analyzer = BuildAnalyzerWithSource(source);

        var hits = await analyzer.FindDuplicateHelpersAsync(
            WorkspaceId,
            new DuplicateHelperAnalysisOptions(),
            default);

        Assert.AreEqual(0, hits.Count,
            "Only methods on static helper classes are in scope.");
    }

    [TestMethod]
    public async Task FindDuplicateHelpers_ExtensionMethodForwardingToBcl_IsDetected()
    {
        // An extension method that forwards (on first-arg `this`) to the equivalent BCL
        // static. This is the most common "reinvented extension" shape.
        const string source = """
            namespace Sample;
            internal static class StringExtensions
            {
                public static bool IsBlank(this string s) => string.IsNullOrWhiteSpace(s);
            }
            """;

        var analyzer = BuildAnalyzerWithSource(source);

        var hits = await analyzer.FindDuplicateHelpersAsync(
            WorkspaceId,
            new DuplicateHelperAnalysisOptions(),
            default);

        Assert.AreEqual(1, hits.Count);
        Assert.AreEqual("IsBlank", hits[0].SymbolName);
        Assert.AreEqual("StringExtensions", hits[0].ContainingType);
    }

    [TestMethod]
    public async Task FindDuplicateHelpers_HttpClientForwarder_IsNotDetected_ByDefault()
    {
        const string source = """
            using System.Net.Http;
            using System.Threading.Tasks;
            namespace Sample;
            internal static class IntegrationTestHttpExtensions
            {
                public static Task<HttpResponseMessage> GetRelativeAsync(HttpClient client, string uri) => client.GetAsync(uri);
            }
            """;

        var analyzer = BuildAnalyzerWithSource(
            source,
            MetadataReference.CreateFromFile(typeof(HttpClient).Assembly.Location));

        var hits = await analyzer.FindDuplicateHelpersAsync(
            WorkspaceId,
            new DuplicateHelperAnalysisOptions(),
            default);

        Assert.AreEqual(0, hits.Count,
            "HttpClient delegation helpers should be filtered as framework glue by default.");
    }

    [TestMethod]
    public async Task FindDuplicateHelpers_HttpClientForwarder_IsDetected_WhenExclusionOff()
    {
        const string source = """
            using System.Net.Http;
            using System.Threading.Tasks;
            namespace Sample;
            internal static class IntegrationTestHttpExtensions
            {
                public static Task<HttpResponseMessage> GetRelativeAsync(HttpClient client, string uri) => client.GetAsync(uri);
            }
            """;

        var compileErrors = await GetCompilationErrorsAsync(
            source,
            MetadataReference.CreateFromFile(typeof(HttpClient).Assembly.Location));
        Assert.AreEqual(
            string.Empty,
            compileErrors,
            "In-memory fixture must compile so GetSymbolInfo binds HttpClient.GetAsync.");

        var analyzer = BuildAnalyzerWithSource(
            source,
            MetadataReference.CreateFromFile(typeof(HttpClient).Assembly.Location));

        var hits = await analyzer.FindDuplicateHelpersAsync(
            WorkspaceId,
            new DuplicateHelperAnalysisOptions { ExcludeFrameworkWrappers = false },
            default);

        Assert.AreEqual(1, hits.Count, "Opt-out should surface System.Net.Http glue forwarders again.");
        Assert.IsTrue(
            hits[0].CanonicalTarget.Contains("GetAsync", StringComparison.Ordinal),
            $"Expected HttpClient.GetAsync; got '{hits[0].CanonicalTarget}'.");
    }

    [TestMethod]
    [DataRow("Microsoft.AspNetCore", "External", true, false)]
    [DataRow("Microsoft.AspNetCore.Hosting", "External", true, false)]
    [DataRow("Microsoft.AspNetCoreX", "External", true, true)]
    [DataRow("External", "Microsoft.AspNetCore", true, false)]
    [DataRow("External", "Microsoft.AspNetCore.Hosting", true, false)]
    [DataRow("External", "Microsoft.AspNetCoreX", true, true)]
    [DataRow("External", "Microsoft.AspnetCore", true, true)]
    [DataRow("Microsoft.AspNetCore", "External", false, true)]
    [DataRow("External", "Microsoft.AspNetCore.Hosting", false, true)]
    public async Task FindDuplicateHelpers_FrameworkRoots_MatchOrdinalAssemblyOrNamespaceSegments(
        string assemblyName, string targetNamespace, bool excludeWrappers, bool expectHit)
    {
        var library = CreateMetadataReference($$"""
            namespace {{targetNamespace}};
            public static class Library { public static int Forward(int value) => value; }
            """, assemblyName);
        var source = $$"""
            internal static class Helpers
            {
                public static int Wrap(int value) => {{targetNamespace}}.Library.Forward(value);
                public static bool IsBlank(string value) => string.IsNullOrWhiteSpace(value);
            }
            """;
        Assert.AreEqual(string.Empty, await GetCompilationErrorsAsync(source, library));
        var analyzer = BuildAnalyzerWithSource(source, library);
        var hits = await analyzer.FindDuplicateHelpersAsync(
            WorkspaceId,
            new DuplicateHelperAnalysisOptions { ExcludeFrameworkWrappers = excludeWrappers },
            default);

        string[] expected = expectHit ? ["Wrap", "IsBlank"] : ["IsBlank"];
        CollectionAssert.AreEquivalent(expected, hits.Select(hit => hit.SymbolName).ToArray());
    }

    [TestMethod]
    public async Task FindDuplicateHelpers_FrameworkExtensionForwarders_AreNotDetected_ByDefault()
    {
        var frameworkReference = CreateMetadataReference("""
            namespace Serilog
            {
                public interface ILogger { }
            }

            namespace Serilog.Extensions.Hosting
            {
                public static class LoggerConfigurationExtensions
                {
                    public static void UseSerilog(object host, global::Serilog.ILogger logger) { }
                }
            }

            namespace Microsoft.Extensions.DependencyInjection
            {
                public sealed class CorsOptions { }
                public static class CorsServiceCollectionExtensions
                {
                    public static void AddCors(object services) { }
                }
            }

            namespace Microsoft.Extensions.Http.Resilience
            {
                public static class ResilienceHttpClientBuilderExtensions
                {
                    public static void AddStandardResilienceHandler(object builder) { }
                }
            }
            """);

        const string source = """
            using Microsoft.Extensions.DependencyInjection;
            using Microsoft.Extensions.Http.Resilience;
            using Serilog;
            using Serilog.Extensions.Hosting;

            namespace Sample;
            internal static class ApiHostBuilder
            {
                public static void ConfigureSerilog(object host, ILogger logger) => LoggerConfigurationExtensions.UseSerilog(host, logger);
                public static void ConfigureCors(object services) => CorsServiceCollectionExtensions.AddCors(services);
                public static void ConfigureResilience(object builder) => ResilienceHttpClientBuilderExtensions.AddStandardResilienceHandler(builder);
                public static bool IsBlank(string value) => string.IsNullOrWhiteSpace(value);
            }
            """;

        var compileErrors = await GetCompilationErrorsAsync(source, frameworkReference);
        Assert.AreEqual(string.Empty, compileErrors, "Framework-wrapper fixture must compile before duplicate-helper analysis runs.");

        var analyzer = BuildAnalyzerWithSource(source, frameworkReference);

        var hits = await analyzer.FindDuplicateHelpersAsync(
            WorkspaceId,
            new DuplicateHelperAnalysisOptions(),
            default);

        Assert.AreEqual(1, hits.Count, "Only the real BCL helper should remain after framework glue wrappers are filtered.");
        Assert.AreEqual("IsBlank", hits[0].SymbolName);
    }

    [TestMethod]
    public async Task FindDuplicateHelpers_OutermostCallEndingPipeline_IsNotDetected()
    {
        // Regression (find-duplicate-helpers-outermost-call-false-positive): the outermost
        // call is Enumerable.ToArray, but its receiver is a pipeline built from a
        // same-type call — the helper does real work and forwards none of its inputs.
        const string source = """
            using System.Linq;
            namespace Sample;
            internal static class EntryBuilder
            {
                public static string[] BuildEntries() => GetParameters().Where(p => p.Length > 0).Select(p => p.Trim()).ToArray();
                public static string[] BuildEntriesFrom(string[] items) => items.Where(p => p.Length > 0).ToArray();
                private static string[] GetParameters() => new[] { "a", " b " };
            }
            """;

        var hits = await FindHitsWithLinqAsync(source);

        Assert.AreEqual(0, hits.Count,
            "Pipeline-terminating calls must not read as re-wraps. Got: " + string.Join(", ", hits.Select(h => h.SymbolName)));
    }

    [TestMethod]
    public async Task FindDuplicateHelpers_TrueEnumerableReWrap_IsDetected_InStaticAndReducedForms()
    {
        const string source = """
            using System.Collections.Generic;
            using System.Linq;
            namespace Sample;
            internal static class SequenceHelper
            {
                public static T[] Materialize<T>(IEnumerable<T> x) => Enumerable.ToArray(x);
                public static T[] MaterializeReduced<T>(this IEnumerable<T> x) => x.ToArray();
            }
            """;

        var hits = await FindHitsWithLinqAsync(source);

        CollectionAssert.AreEquivalent(
            new[] { "Materialize", "MaterializeReduced" },
            hits.Select(h => h.SymbolName).ToArray());
        Assert.IsTrue(hits.All(h => h.CanonicalTarget.Contains("ToArray", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task FindDuplicateHelpers_ConstantOrUnforwardedArguments_AreNotDetected()
    {
        // Recorded choice: literal/constant arguments are NOT allowed extras. No existing
        // positive case needs them, and `s => s.Split(',')` specializes the target rather
        // than re-wrapping it. A helper that drops one of its parameters is likewise not
        // a pure forwarder.
        const string source = """
            namespace Sample;
            internal static class StringHelper
            {
                public static string[] SplitCsv(string s) => s.Split(',');
                public static bool IsBlankIgnoring(string s, int unused) => string.IsNullOrWhiteSpace(s);
                public static bool IsBlank(string s) => string.IsNullOrWhiteSpace(s);
            }
            """;

        var hits = await FindHitsWithLinqAsync(source);

        Assert.AreEqual(1, hits.Count, "Got: " + string.Join(", ", hits.Select(h => h.SymbolName)));
        Assert.AreEqual("IsBlank", hits[0].SymbolName);
    }

    private async Task<IReadOnlyList<DuplicateHelperDto>> FindHitsWithLinqAsync(string source)
    {
        var linqReference = MetadataReference.CreateFromFile(typeof(Enumerable).Assembly.Location);
        var compileErrors = await GetCompilationErrorsAsync(source, linqReference);
        Assert.AreEqual(string.Empty, compileErrors, "Fixture must compile so the operation tree binds.");

        var analyzer = BuildAnalyzerWithSource(source, linqReference);
        return await analyzer.FindDuplicateHelpersAsync(
            WorkspaceId,
            new DuplicateHelperAnalysisOptions(),
            default);
    }

    [TestMethod]
    public async Task FindDuplicateHelpers_BoundDelegations_PreserveTargetAndParameterCoverage()
    {
        var library = CreateMetadataReference("""
            public static class Library
            {
                public static long Pick(long n) => n;
                public static string Pick(string s) => s;
                public static T Identity<T>(T item) => item;
                public static int Optional(int n, int extra = 0) => n + extra;
                public static int Sum(params int[] values) => values.Length;
            }
            """);
        const string source = """
            internal static class Helpers
            {
                public static long Widen(int n) => Library.Pick(n);
                public static long Cast(int n) => Library.Pick((long)n);
                public static string Text(string s) => Library.Pick(s);
                public static int Generic(int n) => Library.Identity(n);
                public static int Default(int n) => Library.Optional(n);
                public static int Repeat(int a, int b) => Library.Sum(a, b, a);
                public static int Missing(int a, int b) => Library.Sum(a, a);
                public static int Extra(int n) => Library.Sum(n, 1);
                public static int Twice(int n) { Library.Pick(n); return Library.Identity(n); }
            }
            """;
        Assert.AreEqual(string.Empty, await GetCompilationErrorsAsync(source, library));
        var analyzer = BuildAnalyzerWithSource(source, library);
        var hits = await analyzer.FindDuplicateHelpersAsync(WorkspaceId, new DuplicateHelperAnalysisOptions(), default);

        CollectionAssert.AreEqual(
            new[]
            {
                ("Widen", "Library.Pick(long)"),
                ("Text", "Library.Pick(string)"),
                ("Generic", "Library.Identity<int>(int)"),
                ("Default", "Library.Optional(int, int)"),
                ("Repeat", "Library.Sum(params int[])")
            },
            hits.Select(hit => (hit.SymbolName, hit.CanonicalTarget)).ToArray());
        foreach (var hit in hits)
        {
            Assert.AreEqual("ExternalFramework", hit.CanonicalTargetAssembly);
            Assert.AreEqual("high", hit.Confidence);
        }
    }

    [TestMethod]
    public async Task FindDuplicateHelpers_LimitCapsResults()
    {
        // Confirm the `Limit` option clamps the result count even when more hits exist.
        const string source = """
            namespace Sample;
            internal static class StringHelper
            {
                public static bool IsBlankA(string s) => string.IsNullOrWhiteSpace(s);
                public static bool IsBlankB(string s) => string.IsNullOrWhiteSpace(s);
                public static bool IsBlankC(string s) => string.IsNullOrWhiteSpace(s);
            }
            """;

        var analyzer = BuildAnalyzerWithSource(source);

        var hits = await analyzer.FindDuplicateHelpersAsync(
            WorkspaceId,
            new DuplicateHelperAnalysisOptions { Limit = 2 },
            default);

        Assert.AreEqual(2, hits.Count, "Result count must be capped by Limit.");
        Assert.AreEqual("IsBlankA", hits[0].SymbolName);
        Assert.AreEqual("IsBlankB", hits[1].SymbolName);
    }

    /// <summary>
    /// Builds an <see cref="UnusedCodeAnalyzer"/> against a single-file AdhocWorkspace
    /// with the BCL reference loaded. The semantic model must bind <c>string</c>-rooted
    /// calls to <see cref="System.String"/> in <c>System.Private.CoreLib</c> for the
    /// detector's non-source-assembly check to fire.
    /// </summary>
    private UnusedCodeAnalyzer BuildAnalyzerWithSource(string source, params MetadataReference[] additionalMetadataReferences)
    {
        var workspace = CreateAdhocWorkspace(source, additionalMetadataReferences);
        var harness = new UnusedCodeAnalyzerTestHarness(WorkspaceId, workspace);
        _harnesses.Add(harness);
        return harness.Analyzer;
    }

    private static AdhocWorkspace CreateAdhocWorkspace(string source, params MetadataReference[] additionalMetadataReferences)
    {
        var metadataRefs = new List<MetadataReference>(1 + additionalMetadataReferences.Length)
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location)
        };

        if (additionalMetadataReferences.Length > 0)
        {
            var coreDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
            // System.Net.Http (and other satellite facades) need facades next to System.Private.CoreLib
            // in lightweight AdhocWorkspace fixtures (matches CS0012 chains in real solutions).
            foreach (var facade in new[]
                     {
                         "System.Runtime.dll",
                         "System.Private.Uri.dll",
                         "System.Net.Primitives.dll",
                     })
            {
                var path = Path.Combine(coreDir, facade);
                if (File.Exists(path))
                    metadataRefs.Add(MetadataReference.CreateFromFile(path));
            }
        }

        metadataRefs.AddRange(additionalMetadataReferences);

        return UnusedCodeAnalyzerTestHarness.CreateWorkspace(source, metadataRefs);
    }

    private static async Task<string> GetCompilationErrorsAsync(string source, params MetadataReference[] additionalMetadataReferences)
    {
        using var workspace = CreateAdhocWorkspace(source, additionalMetadataReferences);
        var project = workspace.CurrentSolution.Projects.First();
        var compilation = await project.GetCompilationAsync().ConfigureAwait(false);
        var errors = compilation!.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        return errors.Length == 0 ? string.Empty : string.Join(Environment.NewLine, errors.Select(d => d.ToString()));
    }

    private static MetadataReference CreateMetadataReference(string source, string assemblyName = "ExternalFramework")
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(source);
        var coreDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var references = new[]
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(Path.Combine(coreDir, "System.Runtime.dll")),
        };

        var compilation = CSharpCompilation.Create(
            assemblyName,
            [syntaxTree],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        using var stream = new MemoryStream();
        var emitResult = compilation.Emit(stream);
        if (!emitResult.Success)
        {
            var errors = string.Join(Environment.NewLine, emitResult.Diagnostics.Select(d => d.ToString()));
            Assert.Fail("External framework fixture failed to compile: " + errors);
        }

        return MetadataReference.CreateFromImage(stream.ToArray());
    }
}
