using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using RoslynMcp.Roslyn;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// net10-host-msbuild-locator-sdk-11-workspaces: the server's in-process MSBuild (evaluation tools,
/// restore planning) must come from the SDK that the Roslyn BuildHost uses to compile the workspace.
/// MSBuildLocator only offers SDKs whose major is at most the running runtime's major, so the host
/// rolls forward to the newest installed runtime (<c>RollForward=LatestMajor</c>) and anchors the first
/// registration at the loaded workspace's <c>global.json</c>, as the BuildHost does. Registration is
/// process-wide and this test process has already registered, so every agreement test launches a fresh
/// production host.
/// </summary>
[TestClass]
public sealed class MsBuildRuntimeAgreementTests
{
    private const string ExpectRuntimeMajorVariable = "ROSLYNMCP_EXPECT_RUNTIME_MAJOR";

    // Unresolvable on every machine: feature band 9, patch 99, with roll-forward disabled.
    private const string UnresolvableSdk = "10.0.999";

    private const string ReleasedInternalErrorMessage =
        "An unexpected internal error occurred. Retry once; if the failure repeats, report the correlation ID to the server operator.";

    private const string FallbackWarning =
        "Could not resolve a .NET SDK from the workspace directory; registering MSBuild from the server's directory instead.";

    // Fragments of hostfxr's resolver message (InvalidOperationException.Message from MSBuildLocator).
    private static readonly string[] ResolverTextMarkers = ["hostfxr", "Requested SDK version", "A compatible .NET SDK was not found"];

    private static readonly TimeSpan WorkspaceCallTimeout = TimeSpan.FromMinutes(4);

    private static readonly Regex LanguageVersionPattern = new(@"Language version: (?<version>[0-9]+\.[0-9]+)", RegexOptions.CultureInvariant);

    /// <summary>
    /// T1: with the server cwd in an unpinned workspace, the in-process SDK is the one <c>dotnet</c>
    /// resolves there (the newest installed), and the in-process <c>LangVersion</c> equals the language
    /// version the compiler reports, after the load and after an explicit reload. Red on a runtime-10
    /// host wherever an SDK of a higher major is installed.
    /// </summary>
    [TestMethod]
    [Timeout(600000)]
    public async Task InProcessEvaluation_AgreesWithCompilation_AfterLoadAndReload()
    {
        var root = NewRoot();
        var fixtureDirectory = Path.Combine(root, "fixture");
        Directory.CreateDirectory(fixtureDirectory);
        var resolvedSdk = (await RunDotnetAsync(fixtureDirectory, "--version")).Trim();
        var major = SdkMajor(resolvedSdk);
        var project = WriteVersionProbeProject(fixtureDirectory, major);

        await using var host = await StartHostAsync(root, workingDirectory: fixtureDirectory);
        var workspaceId = await LoadAsync(host, project, id: 2);

        await AssertInProcessAgreesWithCompilerAsync(host, workspaceId, firstId: 3, expectedSdk: null, expectedMajor: major, "after load");

        var (reloadFailed, reload) = await host.CallToolAsync(
            6, "workspace_reload", Arguments(("workspaceId", workspaceId)), WorkspaceCallTimeout);
        using (reload)
        {
            Assert.IsFalse(reloadFailed, $"workspace_reload failed: {reload.RootElement}");
        }

        await AssertInProcessAgreesWithCompilerAsync(host, workspaceId, firstId: 7, expectedSdk: null, expectedMajor: major, "after reload");
    }

    /// <summary>
    /// T1b: the first registration honours the loaded workspace's <c>global.json</c> even when the server
    /// cwd is elsewhere, as the BuildHost does. Without the workspace anchor a rolled-forward host would
    /// register the newest SDK and disagree with the BuildHost.
    /// </summary>
    [TestMethod]
    [Timeout(600000)]
    public async Task InProcessEvaluation_HonoursWorkspaceGlobalJson_WhenServerCwdIsOutside()
    {
        var root = NewRoot();
        var outside = Path.Combine(root, "cwd-outside");
        Directory.CreateDirectory(outside);
        var installed = ParseInstalledSdks(await RunDotnetAsync(outside, "--list-sdks"));
        var majors = installed.Select(static sdk => sdk.Major).Distinct().OrderDescending().ToArray();
        if (majors.Length < 2)
        {
            Assert.Inconclusive($"Needs SDKs of two majors to pin the lower one; installed: {string.Join(", ", installed)}.");
        }

        // The newest SDK of the next-lower major: the case where the newest major would otherwise win.
        var pinned = installed.Where(sdk => sdk.Major == majors[1]).Max()!;
        var pinnedText = pinned.ToString();
        var fixtureDirectory = Path.Combine(root, "fixture");
        Directory.CreateDirectory(fixtureDirectory);
        File.WriteAllText(
            Path.Combine(fixtureDirectory, "global.json"),
            "{\"sdk\":{\"version\":\"" + pinnedText + "\",\"rollForward\":\"disable\"}}");
        var project = WriteVersionProbeProject(fixtureDirectory, pinned.Major);

        await using var host = await StartHostAsync(root, workingDirectory: outside);
        var workspaceId = await LoadAsync(host, project, id: 2);

        await AssertInProcessAgreesWithCompilerAsync(host, workspaceId, firstId: 3, expectedSdk: pinnedText, expectedMajor: pinned.Major, "pinned, cwd outside");
    }

    /// <summary>
    /// T1c (SDK-floor lane): when <see cref="ExpectRuntimeMajorVariable"/> is set, this testhost must run on
    /// that runtime major (or later) and register MSBuild from an SDK of that major. Proves the floor step
    /// really rolled forward. Inconclusive elsewhere.
    /// </summary>
    [TestMethod]
    public void FloorRuntime_RollsForwardToExpectedMajor()
    {
        var expected = Environment.GetEnvironmentVariable(ExpectRuntimeMajorVariable);
        if (string.IsNullOrWhiteSpace(expected))
        {
            Assert.Inconclusive($"{ExpectRuntimeMajorVariable} is not set; only the SDK-floor lane asserts the rolled runtime.");
        }

        var expectedMajor = int.Parse(expected, NumberStyles.None, CultureInfo.InvariantCulture);
        Assert.IsGreaterThanOrEqualTo(expectedMajor, Environment.Version.Major,
            $"The testhost runs on runtime {Environment.Version}; expected major {expectedMajor} or later.");

        MsBuildInitializer.EnsureInitialized();
        var msbuild = RegisteredMsBuildLocation().Replace('\\', '/');
        StringAssert.Contains(msbuild, $"/sdk/{expectedMajor}.",
            $"In-process Microsoft.Build must come from an SDK {expectedMajor} install; loaded from {msbuild}.");
    }

    /// <summary>
    /// T1d: on the process's first load, a workspace whose <c>global.json</c> pins an SDK the host cannot
    /// resolve still returns the released InternalError envelope plus <c>unresolvedSdk</c>, whatever the
    /// server cwd. The anchored registration query rejects the pin; registration falls back to the server's
    /// own SDK, with a fixed warning that carries no resolver text or path, so the BuildHost reports the pin.
    /// </summary>
    [TestMethod]
    [Timeout(600000)]
    [DataRow("outside")]
    [DataRow("inside")]
    public async Task FirstLoad_UnresolvablePin_KeepsUnresolvedSdkEnvelope(string serverCwd)
    {
        var root = NewRoot();
        var fixtureRoot = Path.Combine(root, "fixture");
        var projectDirectory = Path.Combine(fixtureRoot, "App");
        Directory.CreateDirectory(projectDirectory);
        File.WriteAllText(Path.Combine(projectDirectory, "App.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        File.WriteAllText(Path.Combine(projectDirectory, "Class1.cs"), "namespace App; public sealed class Class1 { }");
        var solution = Path.Combine(fixtureRoot, "App.slnx");
        File.WriteAllText(solution, "<Solution><Project Path=\"App/App.csproj\" /></Solution>");
        File.WriteAllText(Path.Combine(fixtureRoot, "global.json"),
            "{\"sdk\":{\"version\":\"" + UnresolvableSdk + "\",\"rollForward\":\"disable\"}}");
        var outside = Path.Combine(root, "cwd-outside");
        Directory.CreateDirectory(outside);
        var workingDirectory = serverCwd switch
        {
            "outside" => outside,
            "inside" => fixtureRoot,
            _ => throw new ArgumentOutOfRangeException(nameof(serverCwd)),
        };

        await using var host = await StartHostAsync(root, workingDirectory);
        var (isError, payload) = await host.CallToolAsync(
            2,
            "workspace_load",
            Arguments(("path", Path.GetFullPath(solution)), ("prewarm", false), ("autoRestore", false)),
            WorkspaceCallTimeout);
        using (payload)
        {
            var envelope = payload.RootElement;
            var json = envelope.GetRawText();
            Assert.IsTrue(isError, $"[{serverCwd}] expected isError=true: {json}");
            Assert.AreEqual("InternalError", envelope.GetProperty("category").GetString(), $"[{serverCwd}] {json}");
            Assert.AreEqual("workspace_load", envelope.GetProperty("tool").GetString(), $"[{serverCwd}] {json}");
            Assert.AreEqual(ReleasedInternalErrorMessage, envelope.GetProperty("message").GetString(), $"[{serverCwd}] {json}");
            Assert.IsTrue(envelope.TryGetProperty("unresolvedSdk", out var sdk), $"[{serverCwd}] missing unresolvedSdk: {json}");
            Assert.AreEqual(UnresolvableSdk, sdk.GetProperty("requestedVersion").GetString(), $"[{serverCwd}] {json}");
            Assert.AreEqual("global.json", sdk.GetProperty("globalJson").GetString(), $"[{serverCwd}] {json}");
        }

        // The fallback is never silent, and its warning is a fixed sentence: operator logs never carry
        // exception text (the stdio integration guide's observability contract), and the resolver's text holds
        // absolute paths.
        // Wait for the fallback warning, or any resolver text, then drain stderr before judging it.
        _ = await host.Stderr.WaitForMatchAsync(
            line => line.Contains(FallbackWarning, StringComparison.Ordinal) ||
                    ResolverTextMarkers.Any(marker => line.Contains(marker, StringComparison.OrdinalIgnoreCase)),
            "the MSBuild registration fallback warning",
            TimeSpan.FromSeconds(20));
        await host.StopAsync();
        var stderr = host.Stderr.Snapshot();
        foreach (var line in stderr)
        {
            // The pinning global.json's absolute path is what the resolver text carries; the host's own
            // content-root line legitimately names the working directory.
            foreach (var leak in ResolverTextMarkers.Append(Path.Combine(fixtureRoot, "global.json")))
            {
                Assert.IsFalse(line.Contains(leak, StringComparison.OrdinalIgnoreCase),
                    $"[{serverCwd}] stderr leaked SDK resolver text or the global.json path ('{leak}'): {line}");
            }
        }

        Assert.IsTrue(stderr.Any(line => line.Contains(FallbackWarning, StringComparison.Ordinal)),
            $"[{serverCwd}] the registration fallback must log its fixed warning: {string.Join(" | ", stderr)}");
    }

    private static async Task AssertInProcessAgreesWithCompilerAsync(
        StdioHostLaunch host,
        string workspaceId,
        int firstId,
        string? expectedSdk,
        int expectedMajor,
        string label)
    {
        var projectName = "VersionProbe";
        var sdk = await EvaluatePropertyAsync(host, workspaceId, projectName, "NETCoreSdkVersion", firstId);
        var langVersion = await EvaluatePropertyAsync(host, workspaceId, projectName, "LangVersion", firstId + 1);
        var (_, compile) = await host.CallToolAsync(
            firstId + 2, "compile_check", Arguments(("workspaceId", workspaceId)), WorkspaceCallTimeout);
        string compileText;
        using (compile)
        {
            compileText = compile.RootElement.GetRawText();
        }

        var compilerLanguage = LanguageVersionPattern.Match(compileText);
        Assert.IsTrue(compilerLanguage.Success, $"{label}: compile_check reported no CS8304 language version: {compileText}");
        Assert.IsNotNull(sdk, $"{label}: NETCoreSdkVersion did not evaluate.");
        if (expectedSdk is not null)
        {
            Assert.AreEqual(expectedSdk, sdk, $"{label}: in-process MSBuild must come from the workspace's pinned SDK.");
        }

        Assert.AreEqual(expectedMajor, SdkMajor(sdk),
            $"{label}: in-process MSBuild came from SDK {sdk}, but the workspace resolves an SDK {expectedMajor}.");
        Assert.AreEqual(compilerLanguage.Groups["version"].Value, langVersion,
            $"{label}: in-process LangVersion (SDK {sdk}) must equal the compiler's language version.");
    }

    private static async Task<string?> EvaluatePropertyAsync(
        StdioHostLaunch host, string workspaceId, string projectName, string propertyName, int id)
    {
        var (isError, payload) = await host.CallToolAsync(
            id,
            "evaluate_msbuild_property",
            Arguments(("workspaceId", workspaceId), ("projectName", projectName), ("propertyName", propertyName)),
            WorkspaceCallTimeout);
        using (payload)
        {
            Assert.IsFalse(isError, $"evaluate_msbuild_property {propertyName} failed: {payload.RootElement}");
            var value = payload.RootElement.GetProperty("evaluatedValue");
            return value.ValueKind == JsonValueKind.Null ? null : value.GetString();
        }
    }

    private static async Task<string> LoadAsync(StdioHostLaunch host, string path, int id)
    {
        var (isError, payload) = await host.CallToolAsync(
            id,
            "workspace_load",
            Arguments(("path", path), ("prewarm", false), ("autoRestore", true)),
            WorkspaceCallTimeout);
        using (payload)
        {
            Assert.IsFalse(isError, $"workspace_load failed: {payload.RootElement}");
            return payload.RootElement.GetProperty("workspaceId").GetString()!;
        }
    }

    private static async Task<StdioHostLaunch> StartHostAsync(string root, string workingDirectory)
    {
        var host = StdioHostLaunch.Start(
            Path.Combine(root, "state"),
            workingDirectory,
            sinkValue: "disabled",
            new Dictionary<string, string> { ["ROSLYNMCP_SANCTIONED_ROOTS"] = root });
        try
        {
            await StdioHostLaunch.WaitForLineAsync(host.Stderr, "Startup surface:");
            await host.InitializeAsync();
            return host;
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    private static string WriteVersionProbeProject(string directory, int major)
    {
        var project = Path.Combine(directory, "VersionProbe.csproj");
        File.WriteAllText(project,
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net" +
            major.ToString(CultureInfo.InvariantCulture) +
            ".0</TargetFramework></PropertyGroup></Project>");
        // CS8304 makes the compiler report the language version it actually uses.
        File.WriteAllText(Path.Combine(directory, "V.cs"), "namespace P;\n#error version\npublic class C { }\n");
        return Path.GetFullPath(project);
    }

    private static string NewRoot()
    {
        var root = Path.Combine(TestTempRoot.Current, nameof(MsBuildRuntimeAgreementTests), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return Path.GetFullPath(root);
    }

    private static int SdkMajor(string sdkVersion) =>
        int.Parse(sdkVersion.AsSpan(0, sdkVersion.IndexOf('.', StringComparison.Ordinal)), NumberStyles.None, CultureInfo.InvariantCulture);

    /// <summary>GA SDKs from <c>dotnet --list-sdks</c> ("11.0.101 [path]"); previews are skipped.</summary>
    private static List<Version> ParseInstalledSdks(string listing) =>
        listing.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static line => line.Split(' ', 2)[0])
            .Select(static text => Version.TryParse(text, out var version) ? version : null)
            .OfType<Version>()
            .ToList();

    private static async Task<string> RunDotnetAsync(string workingDirectory, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo("dotnet", arguments)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));
        Assert.AreEqual(0, process.ExitCode, $"dotnet {arguments} failed: {await stderr}");
        return await stdout;
    }

    private static Dictionary<string, object?> Arguments(params (string Name, object? Value)[] values) =>
        values.ToDictionary(static value => value.Name, static value => value.Value, StringComparer.Ordinal);

    // Separate, non-inlined: touching an MSBuild type in the method that registers MSBuild would load
    // Microsoft.Build before MSBuildLocator can redirect it.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string RegisteredMsBuildLocation() => typeof(Microsoft.Build.Evaluation.Project).Assembly.Location;
}
