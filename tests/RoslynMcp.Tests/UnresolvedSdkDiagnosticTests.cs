using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// workspace-load-unresolved-sdk-diagnostic: <see cref="UnresolvedSdkDiagnostic.TryCreate"/> echoes
/// a requested SDK version and a pinning global.json to the client only after validating them, and
/// it never throws. Each test pins one refusal or normalization rule; the accepted self, ancestor
/// and descendant shapes are covered end to end by <see cref="WorkspaceUnresolvedSdkWireTests"/>.
/// </summary>
[TestClass]
public sealed class UnresolvedSdkDiagnosticTests
{
    private const string Version = "10.0.999";
    private const string SdkResolveFailureCode = "-2147450725";

    // Platform root (C:\ on Windows, / on Unix) so pure-string inputs are absolute on every image.
    private static readonly string Root = Path.GetPathRoot(Path.GetTempPath())!;

    [TestMethod]
    public void OtherHostfxrErrorCode_IsRefused()
    {
        var accepted = UnresolvedSdkDiagnostic.TryCreate(
            Message(Path.Combine(Root, "repo", "global.json"), errorCode: "-2147450730"),
            Path.Combine(Root, "repo", "App.slnx"),
            out var diagnostic);

        Assert.IsFalse(accepted, "Only hostfxr's SdkResolveFailure is labeled as an unresolved SDK.");
        Assert.IsNull(diagnostic);
    }

    [TestMethod]
    public void MalformedRequestedVersion_IsRefused()
    {
        var accepted = UnresolvedSdkDiagnostic.TryCreate(
            Message(Path.Combine(Root, "repo", "global.json"), version: Version + " <inject>"),
            Path.Combine(Root, "repo", "App.slnx"),
            out var diagnostic);

        Assert.IsFalse(accepted, "Only a version-shaped value is echoed to the client.");
        Assert.IsNull(diagnostic);
    }

    [TestMethod]
    public void ReportedFileNotGlobalJson_IsRefused()
    {
        var accepted = UnresolvedSdkDiagnostic.TryCreate(
            Message(Path.Combine(Root, "repo", "other.json")),
            Path.Combine(Root, "repo", "App.slnx"),
            out var diagnostic);

        Assert.IsFalse(accepted, "globalJson must name a global.json.");
        Assert.IsNull(diagnostic);
    }

    [TestMethod]
    public void SiblingTreePin_IsRefused()
    {
        // Pure strings: the lexical shape of a sibling tree, which is also what a junction, subst or
        // symlink mismatch between the loaded and reported paths produces. No real link is created.
        var accepted = UnresolvedSdkDiagnostic.TryCreate(
            Message(Path.Combine(Root, "real", "repo", "global.json")),
            Path.Combine(Root, "link", "repo", "App.slnx"),
            out var diagnostic);

        Assert.IsFalse(accepted, "A global.json outside the loaded directory's own tree must be refused.");
        Assert.IsNull(diagnostic);
    }

    [TestMethod]
    public void CrossRootPin_IsRefused()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Unix file systems have a single root, so no cross-root input exists.");
            return;
        }

        var accepted = UnresolvedSdkDiagnostic.TryCreate(
            Message(@"D:\b\global.json"),
            @"C:\a\App.slnx",
            out var diagnostic);

        Assert.IsFalse(accepted, "A global.json on another drive would echo an absolute path.");
        Assert.IsNull(diagnostic);
    }

    [TestMethod]
    public void ShortNameReportedDirectoryAndFile_Relativizes()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("8.3 short names are Windows-only.");
            return;
        }

        var directory = Path.Combine(TestTempRoot.Current, "unresolved-sdk-short-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(directory);
            var globalJson = Path.Combine(directory, "global.json");
            File.WriteAllText(globalJson, "{}");
            var shortGlobalJson = WindowsShortPathName.Get(globalJson);
            var shortDirectory = Path.GetDirectoryName(shortGlobalJson)!;
            if (string.Equals(Path.GetFileName(shortGlobalJson), "global.json", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetFileName(shortDirectory), Path.GetFileName(directory), StringComparison.OrdinalIgnoreCase))
            {
                Assert.Inconclusive("The temp volume does not generate 8.3 short names.");
                return;
            }

            // hostfxr may report the short form (GLOBAL~1.JSO under a short directory) while the
            // loaded path is the canonical long form.
            var accepted = UnresolvedSdkDiagnostic.TryCreate(
                Message(shortGlobalJson),
                Path.Combine(directory, "App.slnx"),
                out var diagnostic);

            Assert.IsTrue(accepted, $"Short reported path '{shortGlobalJson}' must relativize after 8.3 expansion.");
            Assert.AreEqual("global.json", diagnostic!.GlobalJson);
            Assert.AreEqual(Version, diagnostic.RequestedVersion);
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(directory);
        }
    }

    [TestMethod]
    public void CaseDifferentLoadedDirectoryAndFileName()
    {
        var accepted = UnresolvedSdkDiagnostic.TryCreate(
            Message(Path.Combine(Root, "repo", "GLOBAL.JSON")),
            Path.Combine(Root, "REPO", "App.slnx"),
            out var diagnostic);

        // Windows path identity is case-insensitive, so this is the loaded directory's own
        // global.json. On Unix these are different directories: ../repo/GLOBAL.JSON is refused.
        Assert.AreEqual(OperatingSystem.IsWindows(), accepted);
        if (accepted)
            Assert.AreEqual("GLOBAL.JSON", diagnostic!.GlobalJson);
        else
            Assert.IsNull(diagnostic);
    }

    [TestMethod]
    [DataRow("neither", DisplayName = "neither resolver line")]
    [DataRow("version-only", DisplayName = "Requested SDK version line only")]
    [DataRow("path-only", DisplayName = "global.json file line only")]
    public void MissingResolverLine_IsRefused(string shape)
    {
        var lines = new List<string> { Header(SdkResolveFailureCode) };
        if (shape == "version-only")
            lines.Add("Requested SDK version: " + Version);
        if (shape == "path-only")
            lines.Add("global.json file: " + Path.Combine(Root, "repo", "global.json"));

        var accepted = UnresolvedSdkDiagnostic.TryCreate(
            string.Join(Environment.NewLine, lines),
            Path.Combine(Root, "repo", "App.slnx"),
            out var diagnostic);

        Assert.IsFalse(accepted, $"{shape}: nothing is defaulted; both hostfxr lines are required.");
        Assert.IsNull(diagnostic);
    }

    [TestMethod]
    [DataRow("empty-loaded-path")]
    [DataRow("loaded-path-without-directory")]
    [DataRow("nul-in-reported-path")]
    [DataRow("empty-reported-path")]
    [DataRow("overlong-reported-path")]
    public void MalformedPathInput_ReturnsFalseWithoutThrowing(string shape)
    {
        var (reported, loaded) = shape switch
        {
            "empty-loaded-path" => (Path.Combine(Root, "repo", "global.json"), ""),
            "loaded-path-without-directory" => (Path.Combine(Root, "repo", "global.json"), "App.slnx"),
            "nul-in-reported-path" => (Path.Combine(Root, "a\0b", "global.json"), Path.Combine(Root, "a", "App.slnx")),
            "empty-reported-path" => ("", Path.Combine(Root, "repo", "App.slnx")),
            "overlong-reported-path" => (Path.Combine(Root, new string('a', 40000), "global.json"), Path.Combine(Root, "repo", "App.slnx")),
            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };

        var accepted = UnresolvedSdkDiagnostic.TryCreate(Message(reported), loaded, out var diagnostic);

        Assert.IsFalse(accepted, $"{shape}: an unusable path is refused, not thrown.");
        Assert.IsNull(diagnostic);
    }

    private static string Header(string errorCode) =>
        "An exception of type System.InvalidOperationException was thrown: Error while calling hostfxr function hostfxr_resolve_sdk2. " +
        $"Error code: {errorCode} Detailed error: A compatible .NET SDK was not found.";

    private static string Message(string reportedPath, string version = Version, string errorCode = SdkResolveFailureCode) =>
        string.Join(Environment.NewLine,
            Header(errorCode),
            "",
            "Requested SDK version: " + version,
            "global.json file: " + reportedPath);
}
