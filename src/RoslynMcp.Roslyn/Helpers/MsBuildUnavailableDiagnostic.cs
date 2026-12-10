using System.Globalization;
using System.Runtime.InteropServices;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// Cause of a first workspace load that failed because the .NET installation running the server has no
/// SDK MSBuildLocator can offer to this runtime. The locator reports that as the same exception as an
/// unsatisfiable global.json pin, or as an empty result, so the cause is read from the installation's
/// <c>sdk</c> directory instead. Carried on the original exception (<see cref="Exception.Data"/>) so
/// its type, classification and server-only evidence stay unchanged. The tool error envelope surfaces
/// it as <c>msbuildUnavailable</c>.
/// </summary>
/// <param name="RuntimeVersion">The .NET runtime the server runs on.</param>
/// <param name="Remediation">Corrective action for the client. Carries no path.</param>
internal sealed record MsBuildUnavailableDiagnostic(string RuntimeVersion, string Remediation)
{
    private const string DataKey = "RoslynMcp.MsBuildUnavailableDiagnostic";

    /// <summary>
    /// Returns the diagnostic for <paramref name="runtime"/> when no entry of
    /// <paramref name="sdkDirectoryNames"/> is an SDK that runtime can load: MSBuildLocator drops every
    /// SDK whose major.minor is above the runtime's. A name that is not a version is ignored.
    /// </summary>
    internal static MsBuildUnavailableDiagnostic? Create(Version runtime, IEnumerable<string> sdkDirectoryNames)
    {
        foreach (var name in sdkDirectoryNames)
        {
            var parts = name.Split('.', '-');
            if (parts.Length >= 2 &&
                int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major) &&
                int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor) &&
                (major < runtime.Major || (major == runtime.Major && minor <= runtime.Minor)))
            {
                return null;
            }
        }

        var version = runtime.ToString(3);
        return new MsBuildUnavailableDiagnostic(
            version,
            $"The server runs on .NET {version}, and the .NET installation that runs it has no .NET SDK the server can load MSBuild from. " +
            $"Install the .NET {runtime.ToString(2)} SDK and load the workspace again, or, if DOTNET_ROLL_FORWARD is set for the server, remove it and restart the server. " +
            "If the server was not started with the dotnet command and neither PATH nor DOTNET_ROOT locates dotnet, " +
            "restart it after installing, with one of them pointing to that installation.");
    }

    /// <summary>The root of the .NET installation whose runtime this process runs on.</summary>
    internal static string RuntimeDotnetRoot() =>
        // The runtime directory is <root>/shared/Microsoft.NETCore.App/<version>/.
        Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));

    /// <summary>
    /// Stores the diagnostic on <paramref name="failure"/> when <paramref name="dotnetRoot"/> has no SDK
    /// the current runtime can load. An <c>sdk</c> directory that cannot be read leaves the exception
    /// untouched: the cause is not established.
    /// </summary>
    internal static void AttachIfNoUsableSdk(Exception failure, string dotnetRoot)
    {
        var sdkRoot = Path.Combine(dotnetRoot, "sdk");
        string[] names;
        try
        {
            names = Directory.EnumerateDirectories(sdkRoot).Select(static path => Path.GetFileName(path)).ToArray();
        }
        catch (DirectoryNotFoundException)
        {
            names = []; // A runtime-only installation has no sdk directory.
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return;
        }

        if (Create(Environment.Version, names) is { } diagnostic)
            failure.Data[DataKey] = diagnostic;
    }

    /// <summary>Returns the diagnostic <see cref="AttachIfNoUsableSdk"/> stored on <paramref name="ex"/>, if any.</summary>
    internal static MsBuildUnavailableDiagnostic? From(Exception ex) => ex.Data[DataKey] as MsBuildUnavailableDiagnostic;
}
