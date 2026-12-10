using System.Runtime.InteropServices;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// msbuild-unavailable-error-field: when a failed MSBuild selection means "this installation has no SDK the
/// runtime can load". The wire behaviour on a synthesized installation is
/// <see cref="MsBuildRuntimeAgreementTests"/>.
/// </summary>
[TestClass]
public sealed class MsBuildUnavailableDiagnosticTests
{
    [TestMethod]
    [DataRow("11.0.1", "")]
    [DataRow("10.0.16", "11.0.101")]
    [DataRow("11.0.1", "99.0.100")]
    [DataRow("11.0.1", "11.1.100")]
    [DataRow("11.0.1", "NuGetFallbackFolder")]
    public void Create_WithNoSdkTheRuntimeCanLoad_NamesTheRuntimeBandSdk(string runtime, string sdkDirectories)
    {
        var version = Version.Parse(runtime);

        var diagnostic = MsBuildUnavailableDiagnostic.Create(version, Split(sdkDirectories));

        Assert.IsNotNull(diagnostic);
        Assert.AreEqual(runtime, diagnostic.RuntimeVersion);
        StringAssert.Contains(diagnostic.Remediation, $"Install the .NET {version.Major}.{version.Minor} SDK");
        StringAssert.Contains(diagnostic.Remediation, "DOTNET_ROLL_FORWARD");
        // The locator keeps its first failed search for dotnet, so a retry alone cannot work there.
        StringAssert.Contains(diagnostic.Remediation, "restart it after installing");
        Assert.IsFalse(diagnostic.Remediation.Contains("or lower", StringComparison.Ordinal), diagnostic.Remediation);
        Assert.AreEqual(-1, diagnostic.Remediation.IndexOfAny([':', '/', '\\']), diagnostic.Remediation);
    }

    [TestMethod]
    [DataRow("10.0.16", "10.0.405")]
    [DataRow("11.0.1", "10.0.405")]
    [DataRow("11.0.1", "11.0.100-rc.1.26500.1")]
    [DataRow("11.0.1", "NuGetFallbackFolder,10.0.405")]
    [DataRow("10.0.16", "10.0.405,11.0.101")]
    [DataRow("10.0.16", "11.0.101,10.0.405")]
    public void Create_WithAnSdkTheRuntimeCanLoad_ReturnsNull(string runtime, string sdkDirectories) =>
        Assert.IsNull(MsBuildUnavailableDiagnostic.Create(Version.Parse(runtime), Split(sdkDirectories)));

    [TestMethod]
    public void RuntimeDotnetRoot_IsTheInstallationOfTheRunningRuntime()
    {
        var root = MsBuildUnavailableDiagnostic.RuntimeDotnetRoot();
        var runtime = Path.TrimEndingDirectorySeparator(Path.GetFullPath(RuntimeEnvironment.GetRuntimeDirectory()));

        Assert.IsTrue(Directory.Exists(Path.Combine(root, "host", "fxr")), root);
        Assert.AreEqual(
            runtime,
            Path.GetFullPath(Path.Combine(root, "shared", "Microsoft.NETCore.App", Path.GetFileName(runtime))));
    }

    // 10.0.100 is loadable on every runtime this assembly can run on (net10.0 or later).
    [TestMethod]
    [DataRow("sdk/10.0.100", false)]
    [DataRow("", true)]
    [DataRow("sdk/NuGetFallbackFolder", true)]
    [DataRow("sdk/99.0.100", true)]
    public void AttachIfNoUsableSdk_ReadsTheSdkDirectoryOfTheGivenInstallation(string layout, bool expectAttached)
    {
        var dotnetRoot = Path.Combine(TestTempRoot.Current, nameof(MsBuildUnavailableDiagnosticTests), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dotnetRoot, layout));
        var failure = new InvalidOperationException("selection failed");

        MsBuildUnavailableDiagnostic.AttachIfNoUsableSdk(failure, dotnetRoot);

        var diagnostic = MsBuildUnavailableDiagnostic.From(failure);
        Assert.AreEqual(expectAttached, diagnostic is not null, layout);
        if (diagnostic is not null)
        {
            Assert.AreEqual(Environment.Version.ToString(3), diagnostic.RuntimeVersion);
        }
    }

    [TestMethod]
    public void AttachIfNoUsableSdk_WithAnSdkPathThatCannotBeEnumerated_AddsNothing()
    {
        var dotnetRoot = Path.Combine(TestTempRoot.Current, nameof(MsBuildUnavailableDiagnosticTests), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dotnetRoot);
        var sdk = Path.Combine(dotnetRoot, "sdk");
        // Off Windows a file in place of the directory reads as "not found", so a link to itself stands in.
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(sdk, "not a directory");
        }
        else
        {
            File.CreateSymbolicLink(sdk, sdk);
        }

        // The case under test is a read error, not a missing directory.
        Assert.ThrowsExactly<IOException>(() => Directory.EnumerateDirectories(sdk).ToArray());
        var failure = new InvalidOperationException("selection failed");

        MsBuildUnavailableDiagnostic.AttachIfNoUsableSdk(failure, dotnetRoot);

        Assert.IsNull(MsBuildUnavailableDiagnostic.From(failure));
    }

    private static string[] Split(string names) => names.Split(',', StringSplitOptions.RemoveEmptyEntries);
}
