using System.Text;

using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// The server ships on two install surfaces that drift apart silently, in both directions:
/// v1.29.0 and v1.34.2 refreshed the Layer 1 global tool and left the Layer 2 plugin cache
/// stale, and v4.1.2 refreshed Layer 2 while Layer 1 sat a release behind because the
/// global-tool update was documented as optional. These tests pin the contract that
/// <c>/release-cut</c> Step 6 refreshes both and proves it with
/// <c>eng/verify-install-layers.ps1</c>, and cover the verifier's own comparison logic.
/// </summary>
[TestClass]
public sealed class InstallLayerRefreshContractTests
{
    private const string VerifierInvocation = "pwsh -NoProfile -File eng/verify-install-layers.ps1";

    [TestMethod]
    public void ReleaseCutSkill_RefreshesBothLayersAndProvesThem()
    {
        var skill = ReadSkill("release-cut");

        StringAssert.Contains(
            skill,
            "just tool-update",
            "Step 6 must refresh the Layer 1 global tool, not leave it to the maintainer.");
        StringAssert.Contains(
            skill,
            "eng/update-claude-plugin.ps1",
            "Step 6 must refresh the Layer 2 plugin cache.");
        StringAssert.Contains(
            skill,
            VerifierInvocation,
            "Step 6 must prove both layers with the install-layer verifier.");

        Assert.IsFalse(
            skill.Contains("global-tool update is optional", StringComparison.OrdinalIgnoreCase),
            "The Layer 1 refresh must not be documented as optional again.");
    }

    [TestMethod]
    public void MaintainerUpdateSkill_TreatsGlobalToolRefreshAsRequired()
    {
        var skill = ReadSkill("update");

        StringAssert.Contains(skill, "just tool-update");
        StringAssert.Contains(skill, VerifierInvocation);
        Assert.IsFalse(
            skill.Contains("Optional standalone global tool", StringComparison.OrdinalIgnoreCase),
            "The maintainer /update skill must not restore the optional global-tool step.");
    }

    [TestMethod]
    [DataRow("4.1.2", "4.1.2", "4.1.2", null, DisplayName = "both layers current")]
    [DataRow("5.2.0-preview.1", "5.2.0-preview.1", "5.2.0-preview.1", null, DisplayName = "both prerelease layers current")]
    [DataRow("4.1.2", "4.1.1", "4.1.2", "Layer 1 (global tool) is at 4.1.1, expected 4.1.2", DisplayName = "layer 1 stale")]
    [DataRow("4.1.2", "4.1.2", "4.1.1", "has no 4.1.2 directory; found: 4.1.1", DisplayName = "layer 2 stale")]
    public async Task VerifyInstallLayers_FailsWhenEitherLayerLagsTheRelease(
        string expectedVersion,
        string layer1Version,
        string cachedVersion,
        string? expectedFailure)
    {
        var cacheRoot = CreateCacheRootWith(cachedVersion);
        try
        {
            var result = await RunVerifierAsync(expectedVersion, cacheRoot, layer1Version);

            if (expectedFailure is null)
            {
                Assert.AreEqual(0, result.ExitCode, result.AllOutput);
                StringAssert.Contains(result.AllOutput, $"Install layers current at {expectedVersion}:");
            }
            else
            {
                Assert.AreEqual(1, result.ExitCode, result.AllOutput);
                StringAssert.Contains(result.AllOutput, "INSTALL LAYER DRIFT DETECTED");
                StringAssert.Contains(result.AllOutput, expectedFailure);
                Assert.IsFalse(result.AllOutput.Contains(layer1Version == expectedVersion ? "Layer 1" : "Layer 2", StringComparison.Ordinal), result.AllOutput);
            }
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(cacheRoot);
        }
    }

    [TestMethod]
    public async Task VerifyInstallLayers_FailsWhenLayer2RetainsAStaleVersionDirectory()
    {
        const string expectedVersion = "4.1.2";
        var cacheRoot = CreateCacheRootWith(expectedVersion);
        try
        {
            // The updater prunes old directories; a leftover means the refresh did not complete.
            Directory.CreateDirectory(Path.Combine(cacheRoot, "4.1.1"));

            var result = await RunVerifierAsync(expectedVersion, cacheRoot, expectedVersion);

            Assert.AreEqual(1, result.ExitCode, result.AllOutput);
            StringAssert.Contains(result.AllOutput, "INSTALL LAYER DRIFT DETECTED");
            StringAssert.Contains(result.AllOutput, "Layer 2 (plugin cache) still holds stale version directories: 4.1.1");
            Assert.IsFalse(result.AllOutput.Contains("Layer 1", StringComparison.Ordinal), result.AllOutput);
            Assert.IsFalse(result.AllOutput.Contains("plugin.json", StringComparison.Ordinal), result.AllOutput);
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(cacheRoot);
        }
    }

    [TestMethod]
    [DataRow(false, "is missing", DisplayName = "manifest is missing")]
    [DataRow(true, "is not a file", DisplayName = "manifest path is a directory")]
    public async Task VerifyInstallLayers_RequiresAManifestFile(bool directoryAtManifestPath, string reason)
    {
        const string expectedVersion = "5.2.0";
        var cacheRoot = CreateCacheRootWith(expectedVersion);
        try
        {
            var manifestPath = GetManifestPath(cacheRoot, expectedVersion);
            File.Delete(manifestPath);
            if (directoryAtManifestPath)
            {
                Directory.CreateDirectory(manifestPath);
            }

            var result = await RunVerifierAsync(expectedVersion, cacheRoot, expectedVersion);

            AssertManifestFailure(result, manifestPath, expectedVersion, reason);
            Assert.IsFalse(result.AllOutput.Contains("Layer 1", StringComparison.Ordinal), result.AllOutput);
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(cacheRoot);
        }
    }

    [TestMethod]
    public async Task VerifyInstallLayers_ReportsUnreadableManifest()
    {
        const string expectedVersion = "5.2.0";
        var cacheRoot = CreateCacheRootWith(expectedVersion);
        try
        {
            var manifestPath = GetManifestPath(cacheRoot, expectedVersion);
            using var stream = File.Open(manifestPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

            var result = await RunVerifierAsync(expectedVersion, cacheRoot, expectedVersion);

            AssertManifestFailure(result, manifestPath, expectedVersion, "could not be read");
            Assert.IsFalse(result.AllOutput.Contains("Layer 1", StringComparison.Ordinal), result.AllOutput);
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(cacheRoot);
        }
    }

    [TestMethod]
    [DataRow("""{"version":"manifest-parse-fixture-9351" trailing}""", "is not valid JSON", "manifest-parse-fixture-9351", DisplayName = "malformed JSON")]
    [DataRow("""{"version":"manifest-encoding-fixture-7651\uD800"}""", "is not valid JSON", "manifest-encoding-fixture-7651", DisplayName = "invalid string encoding")]
    [DataRow("", "is not valid JSON", null, DisplayName = "empty manifest")]
    [DataRow("""{}""", "must have exactly one top-level 'version' property", null, DisplayName = "missing version")]
    [DataRow("""{"Version":"5.2.0"}""", "must have exactly one top-level 'version' property", null, DisplayName = "wrong version property case")]
    [DataRow("""{"version":"5.2.0","version":"5.2.0"}""", "must have exactly one top-level 'version' property", null, DisplayName = "duplicate version")]
    [DataRow("""{"version":null}""", "version must be a nonblank string", null, DisplayName = "null version")]
    [DataRow("""{"version":""}""", "version must be a nonblank string", null, DisplayName = "empty version")]
    [DataRow("""{"version":" \t"}""", "version must be a nonblank string", null, DisplayName = "blank version")]
    [DataRow("""{"version":5.2}""", "version must be a nonblank string", null, DisplayName = "numeric version")]
    [DataRow("""{"version":["5.2.0"]}""", "version must be a nonblank string", null, DisplayName = "array version")]
    [DataRow("""[{"version":"5.2.0"}]""", "must contain a JSON object", null, DisplayName = "array root")]
    [DataRow("""{"version":"manifest-version-fixture-7139\r\nline"}""", "has an unverifiable version", "manifest-version-fixture-7139", DisplayName = "version with control characters")]
    [DataRow("""{"version":"5.2.\u00AD0"}""", "has an unverifiable version", "5.2.\u00AD0", DisplayName = "symbol ignored by linguistic equality")]
    [DataRow("""{"version":"5.1.0\n"}""", "has an unverifiable version", "5.1.0", DisplayName = "numeric version with terminal newline")]
    public async Task VerifyInstallLayers_ReportsUnverifiableManifest(
        string manifest,
        string reason,
        string? undisclosedValue)
    {
        const string expectedVersion = "5.2.0";
        var cacheRoot = CreateCacheRootWith(expectedVersion);
        try
        {
            var manifestPath = GetManifestPath(cacheRoot, expectedVersion);
            File.WriteAllText(manifestPath, manifest);

            var result = await RunVerifierAsync(expectedVersion, cacheRoot, expectedVersion);

            if (undisclosedValue is not null)
            {
                AssertManifestValueIsUndisclosed(result, undisclosedValue);
                AssertManifestValueIsUndisclosed(result, manifest);
            }

            AssertManifestFailure(result, manifestPath, expectedVersion, reason);
            Assert.IsFalse(result.AllOutput.Contains("Layer 1", StringComparison.Ordinal), result.AllOutput);
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(cacheRoot);
        }
    }

    [TestMethod]
    public async Task VerifyInstallLayers_RejectsUndecodableManifestBytes()
    {
        const string expectedVersion = "5.2.0";
        const string sentinel = "manifest-byte-fixture-7621";
        var cacheRoot = CreateCacheRootWith(expectedVersion);
        try
        {
            var manifestPath = GetManifestPath(cacheRoot, expectedVersion);
            File.WriteAllBytes(manifestPath,
            [
                .. "{\"description\":\""u8,
                .. Encoding.UTF8.GetBytes(sentinel),
                0xFF,
                .. "\",\"version\":\"5.2.0\"}"u8,
            ]);

            var result = await RunVerifierAsync(expectedVersion, cacheRoot, expectedVersion);

            AssertManifestValueIsUndisclosed(result, sentinel);
            AssertManifestFailure(result, manifestPath, expectedVersion, "is not valid JSON");
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(cacheRoot);
        }
    }

    [TestMethod]
    [DataRow("utf-8", "EFBBBF", "5.2.0-preview.1", DisplayName = "UTF-8 BOM")]
    [DataRow("utf-16", "FFFE", "5.2.0-preview.1", DisplayName = "UTF-16 LE BOM")]
    [DataRow("utf-16BE", "FEFF", "5.2.0-preview.1", DisplayName = "UTF-16 BE BOM")]
    [DataRow("utf-32", "FFFE0000", "5.2.0-preview.1", DisplayName = "UTF-32 LE BOM")]
    [DataRow("utf-32BE", "0000FEFF", "5.2.0-preview.1", DisplayName = "UTF-32 BE BOM")]
    [DataRow("utf-8", "", "5.2.0-PREVIEW.1", DisplayName = "prerelease manifest matches case-insensitively")]
    public async Task VerifyInstallLayers_AcceptsValidManifestEncodingsAndPrereleaseCasing(
        string encodingName,
        string bomHex,
        string manifestVersion)
    {
        const string expectedVersion = "5.2.0-preview.1";
        var cacheRoot = CreateCacheRootWith(expectedVersion);
        try
        {
            var manifestPath = GetManifestPath(cacheRoot, expectedVersion);
            var manifest = Encoding.GetEncoding(encodingName).GetBytes($"{{\"version\":\"{manifestVersion}\"}}");
            File.WriteAllBytes(manifestPath, [.. Convert.FromHexString(bomHex), .. manifest]);

            var result = await RunVerifierAsync(expectedVersion, cacheRoot, expectedVersion);

            Assert.AreEqual(0, result.ExitCode, result.AllOutput);
            StringAssert.Contains(result.AllOutput, $"Install layers current at {expectedVersion}:");
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(cacheRoot);
        }
    }

    [TestMethod]
    public async Task VerifyInstallLayers_ReportsStaleNumericManifestVersion()
    {
        const string expectedVersion = "5.2.0";
        var cacheRoot = CreateCacheRootWith(expectedVersion);
        try
        {
            var manifestPath = GetManifestPath(cacheRoot, expectedVersion);
            File.WriteAllText(manifestPath, """{"version":"5.1.0"}""");

            var result = await RunVerifierAsync(expectedVersion, cacheRoot, expectedVersion);

            Assert.AreEqual(1, result.ExitCode, result.AllOutput);
            StringAssert.Contains(result.AllOutput, "INSTALL LAYER DRIFT DETECTED");
            StringAssert.Contains(result.AllOutput, "Layer 2 cached plugin.json reports 5.1.0, expected 5.2.0.");
            Assert.IsFalse(result.AllOutput.Contains("Layer 1", StringComparison.Ordinal), result.AllOutput);
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(cacheRoot);
        }
    }

    private static void AssertManifestFailure(
        PwshScriptResult result,
        string manifestPath,
        string expectedVersion,
        string reason)
    {
        Assert.AreEqual(1, result.ExitCode, result.AllOutput);
        StringAssert.Contains(result.AllOutput, $"INSTALL LAYER DRIFT DETECTED (expected {expectedVersion})");
        StringAssert.Contains(result.AllOutput, $"Layer 2 cached plugin.json at '{manifestPath}' {reason}. Expected version {expectedVersion}.");
    }

    private static void AssertManifestValueIsUndisclosed(PwshScriptResult result, string value)
    {
        Assert.IsFalse(result.StdOut.Contains(value, StringComparison.Ordinal), result.StdOut);
        Assert.IsFalse(result.StdErr.Contains(value, StringComparison.Ordinal), result.StdErr);
        Assert.IsFalse(result.AllOutput.Contains(value, StringComparison.Ordinal), result.AllOutput);
    }

    [TestMethod]
    [DataRow("release-cut")]
    [DataRow("update")]
    public void LockHolderGuidance_IdentifiesTheHolderByParentage(string skillName)
    {
        // The v4.2.0 cut found all three tool-store holders parented to codex.exe, not to
        // Claude Code. Guidance that assumes the holder is this session's own server sends
        // the maintainer to restart Claude Code -- a no-op that leaves Layer 1 stale.
        var skill = ReadSkill(skillName);

        StringAssert.Contains(
            skill,
            "ParentProcessId",
            "Lock-holder guidance must identify the owning agent by parent process.");
        StringAssert.Contains(
            skill,
            "codex.exe",
            "Guidance must cover the other-agent case observed on the v4.2.0 cut.");
        Assert.IsFalse(
            skill.Contains("Expect the lock holder to be your own MCP server", StringComparison.Ordinal),
            "The holder must not be documented as presumptively this session's server.");
    }

    [TestMethod]
    [TestCategory("Process")]
    [DataRow(false, DisplayName = "failed tool query with valid manifest")]
    [DataRow(true, DisplayName = "failed tool query with invalid manifest")]
    public async Task VerifyInstallLayers_FailedToolQuery_ReportsUnverifiableRatherThanNotInstalled(bool invalidManifest)
    {
        // A failed 'dotnet tool list' proves nothing about what is installed. Reporting
        // "is not installed" sends the caller to 'just tool-update', which cannot fix a
        // broken dotnet resolution -- witnessed on the v4.2.0 cut, where a user-local SDK
        // ahead of the global.json-pinned one made the verifier deny an installed 4.2.0.
        const string expectedVersion = "4.2.0";
        var cacheRoot = CreateCacheRootWith(expectedVersion);
        var stubDirectory = CreateFailingDotnetStub();
        try
        {
            var manifestPath = GetManifestPath(cacheRoot, expectedVersion);
            if (invalidManifest)
            {
                File.WriteAllText(manifestPath, "{");
            }

            var result = await RunVerifierWithStubbedDotnetAsync(expectedVersion, cacheRoot, stubDirectory);

            Assert.AreEqual(1, result.ExitCode, result.AllOutput);
            StringAssert.Contains(
                result.AllOutput,
                "Layer 1 (global tool) could not be determined",
                "A failed query must be reported as unverifiable.");
            if (invalidManifest)
            {
                AssertManifestFailure(result, manifestPath, expectedVersion, "is not valid JSON");
            }
            else
            {
                StringAssert.Contains(result.AllOutput, "INSTALL LAYER DRIFT DETECTED");
                Assert.IsFalse(result.AllOutput.Contains("Layer 2", StringComparison.Ordinal), result.AllOutput);
            }

            Assert.IsFalse(
                result.AllOutput.Contains("is not installed", StringComparison.Ordinal),
                $"A failed query must never be reported as absence. Output:{Environment.NewLine}{result.AllOutput}");
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(cacheRoot);
            TestFixtureFileSystem.DeleteDirectoryIfExists(stubDirectory);
        }
    }

    [TestMethod]
    [TestCategory("Process")]
    public async Task VerifyInstallLayers_SucceedingToolQueryWithoutPackage_ReportsNotInstalled()
    {
        // The genuine-absence path must survive the unverifiable-vs-absent split above.
        const string expectedVersion = "4.2.0";
        var cacheRoot = CreateCacheRootWith(expectedVersion);
        var stubDirectory = CreateEmptyToolListDotnetStub();
        try
        {
            var result = await RunVerifierWithStubbedDotnetAsync(expectedVersion, cacheRoot, stubDirectory);

            Assert.AreEqual(1, result.ExitCode, result.AllOutput);
            StringAssert.Contains(
                result.AllOutput,
                "is not installed",
                "A successful query that lists no package is genuine absence.");
            StringAssert.Contains(result.AllOutput, "INSTALL LAYER DRIFT DETECTED");
            Assert.IsFalse(result.AllOutput.Contains("Layer 2", StringComparison.Ordinal), result.AllOutput);
            Assert.IsFalse(
                result.AllOutput.Contains("could not be determined", StringComparison.Ordinal),
                $"A successful query must not be reported as unverifiable. Output:{Environment.NewLine}{result.AllOutput}");
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(cacheRoot);
            TestFixtureFileSystem.DeleteDirectoryIfExists(stubDirectory);
        }
    }

    private static string CreateCacheRootWith(string version)
    {
        var cacheRoot = Path.Combine(
            Path.GetTempPath(),
            $"roslynmcp-install-layers-[{Guid.NewGuid():N}]");
        var manifestPath = GetManifestPath(cacheRoot, version);
        Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
        File.WriteAllText(manifestPath, $"{{\"version\":\"{version}\"}}");
        return cacheRoot;
    }

    private static string GetManifestPath(string cacheRoot, string version) =>
        Path.Combine(cacheRoot, version, ".claude-plugin", "plugin.json");

    private static string CreateFailingDotnetStub() => CreateDotnetStub(
        exitCode: 1,
        "A compatible .NET SDK was not found.");

    private static string CreateEmptyToolListDotnetStub() => CreateDotnetStub(
        exitCode: 0,
        "Package Id      Version      Commands",
        "---------------------------------------",
        "dotnet-ef       10.0.5       dotnet-ef");

    /// <summary>
    /// Writes a stub that shadows the real <c>dotnet</c> on PATH. The script must be named
    /// and marked so the host's own PATH lookup resolves it: a <c>.cmd</c> on Windows, and
    /// an executable extensionless <c>dotnet</c> on Unix. A Windows-only stub silently lets
    /// the real dotnet run on Linux, which is a test that proves nothing.
    /// </summary>
    private static string CreateDotnetStub(int exitCode, params string[] outputLines)
    {
        var stubDirectory = Path.Combine(
            Path.GetTempPath(),
            $"roslynmcp-dotnet-stub-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stubDirectory);

        var script = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            script.Add("@echo off");
            foreach (var line in outputLines)
            {
                script.Add($"echo {line}");
            }

            script.Add($"exit /b {exitCode}");
            File.WriteAllLines(Path.Combine(stubDirectory, "dotnet.cmd"), script);
        }
        else
        {
            script.Add("#!/bin/sh");
            foreach (var line in outputLines)
            {
                script.Add($"echo '{line}'");
            }

            script.Add($"exit {exitCode}");

            var stubPath = Path.Combine(stubDirectory, "dotnet");
            File.WriteAllLines(stubPath, script);
            File.SetUnixFileMode(
                stubPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return stubDirectory;
    }

    private static Task<PwshScriptResult> RunVerifierWithStubbedDotnetAsync(
        string expectedVersion,
        string pluginCacheRoot,
        string stubDirectory)
    {
        var repositoryRoot = TestFixtureFileSystem.FindRepositoryRoot();

        // Prepend rather than replace: pwsh itself is resolved through PATH.
        var stubbedPath = stubDirectory + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");

        return PwshScriptRunner.RunAsync(
            [
                "-NoProfile",
                "-File",
                Path.Combine(repositoryRoot, "eng", "verify-install-layers.ps1"),
                "-ExpectedVersion",
                expectedVersion,
                "-RepositoryRoot",
                repositoryRoot,
                "-PluginCacheRoot",
                pluginCacheRoot,
            ],
            environment: new Dictionary<string, string?> { ["PATH"] = stubbedPath },
            timeout: TimeSpan.FromSeconds(60),
            description: "install-layer verifier with stubbed dotnet");
    }

    private static string ReadSkill(string skillName) => File.ReadAllText(
        Path.Combine(
            TestFixtureFileSystem.FindRepositoryRoot(),
            ".claude",
            "skills",
            skillName,
            "SKILL.md"));

    private static Task<PwshScriptResult> RunVerifierAsync(
        string expectedVersion,
        string pluginCacheRoot,
        string layer1Version)
    {
        var repositoryRoot = TestFixtureFileSystem.FindRepositoryRoot();
        return PwshScriptRunner.RunAsync(
            [
                "-NoProfile",
                "-File",
                Path.Combine(repositoryRoot, "eng", "verify-install-layers.ps1"),
                "-ExpectedVersion",
                expectedVersion,
                "-RepositoryRoot",
                repositoryRoot,
                "-PluginCacheRoot",
                pluginCacheRoot,
                "-Layer1Version",
                layer1Version,
            ],
            timeout: TimeSpan.FromSeconds(60),
            description: "install-layer verifier");
    }
}
