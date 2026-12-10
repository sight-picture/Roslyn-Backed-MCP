using System.Text.RegularExpressions;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// Validated cause of a workspace open that failed because the workspace's global.json pins a .NET
/// SDK the server's .NET host cannot resolve. The MSBuildWorkspace BuildHost reports that failure
/// only as text inside its exception; this type extracts the requested version and the pinning
/// global.json from that text, keeps only values that pass validation, and carries them on the
/// original exception (<see cref="Exception.Data"/>) so the exception's type, classification and
/// server-only evidence stay unchanged. The tool error envelope surfaces it as <c>unresolvedSdk</c>.
/// </summary>
/// <param name="RequestedVersion">SDK version the global.json requests (version-shaped only).</param>
/// <param name="GlobalJson">
/// The pinning global.json relative to the loaded solution or project directory, with <c>/</c>
/// separators. Never absolute: it is the loaded directory itself, an ancestor, or a descendant.
/// </param>
/// <param name="Remediation">Corrective action for the client.</param>
internal sealed partial record UnresolvedSdkDiagnostic(string RequestedVersion, string GlobalJson, string Remediation)
{
    private const string DataKey = "RoslynMcp.UnresolvedSdkDiagnostic";

    // hostfxr's SdkResolveFailure status (0x8000809B) as the BuildHost's MSBuild Locator prints it.
    // The Locator literal "Error code: " is not localized.
    private const string SdkResolveFailureMarker = "Error code: -2147450725";

    // hostfxr native resolver lines, matched at line start.
    private const string RequestedVersionPrefix = "Requested SDK version: ";
    private const string GlobalJsonPrefix = "global.json file: ";

    private const string GlobalJsonFileName = "global.json";

    [GeneratedRegex(@"^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex SdkVersionRegex();

    /// <summary>
    /// Validates <paramref name="message"/> as a hostfxr SDK-resolution failure for
    /// <paramref name="loadedPath"/>. Total: returns <see langword="false"/> for any input it cannot
    /// validate (another error, a missing or malformed resolver line, a global.json outside the
    /// loaded directory's own tree, an unusable path) and never throws.
    /// </summary>
    internal static bool TryCreate(string message, string loadedPath, out UnresolvedSdkDiagnostic? diagnostic)
    {
        diagnostic = null;
        if (!message.Contains(SdkResolveFailureMarker, StringComparison.Ordinal))
            return false;

        string? requestedVersion = null;
        string? reportedPath = null;
        foreach (var rawLine in message.Split('\n'))
        {
            var line = rawLine.EndsWith('\r') ? rawLine[..^1] : rawLine;
            if (requestedVersion is null && line.StartsWith(RequestedVersionPrefix, StringComparison.Ordinal))
                requestedVersion = line[RequestedVersionPrefix.Length..];
            else if (reportedPath is null && line.StartsWith(GlobalJsonPrefix, StringComparison.Ordinal))
                reportedPath = line[GlobalJsonPrefix.Length..];
        }

        // Nothing is defaulted: both resolver lines must be present.
        if (requestedVersion is null || reportedPath is null)
            return false;
        if (!SdkVersionRegex().IsMatch(requestedVersion))
            return false;

        string relative;
        try
        {
            // GetRelativePath runs GetFullPath on both arguments, which expands 8.3 short names and
            // normalizes separators; on Windows it compares case-insensitively.
            relative = Path.GetRelativePath(Path.GetDirectoryName(loadedPath)!, reportedPath);
        }
        catch (Exception e) when (e is ArgumentException or IOException)
        {
            // Not a validated path (null or empty directory, empty path, embedded NUL, too long):
            // refuse, which leaves the released envelope unchanged.
            return false;
        }

        // A different root (another drive) would echo an absolute path.
        if (Path.IsPathRooted(relative))
            return false;

        // Native separator only: '\' is a legal file-name character on Unix.
        var segments = relative.Split(Path.DirectorySeparatorChar);
        if (!string.Equals(segments[^1], GlobalJsonFileName, FileSystemPath.Comparison))
            return false;

        // Self or ancestor (all "..") or descendant (no ".."). A mix is a sibling tree, or the lexical
        // shape of a link mismatch, and is refused.
        var directories = segments.AsSpan(0, segments.Length - 1);
        var ancestors = 0;
        foreach (var segment in directories)
        {
            if (segment == "..")
                ancestors++;
        }
        if (ancestors != 0 && ancestors != directories.Length)
            return false;

        var globalJson = string.Join('/', segments);
        diagnostic = new UnresolvedSdkDiagnostic(
            requestedVersion,
            globalJson,
            $"The global.json at '{globalJson}' (relative to the loaded solution or project directory) requests .NET SDK {requestedVersion}, " +
            "which the server's .NET host cannot resolve. Install that SDK on the server machine, or change sdk.version or " +
            "sdk.rollForward in that global.json to an installed SDK, then load or reload the workspace again.");
        return true;
    }

    /// <summary>
    /// Stores the validated diagnostic on <paramref name="failure"/> when its message validates for
    /// <paramref name="loadedPath"/>; otherwise leaves the exception untouched.
    /// </summary>
    internal static void Attach(Exception failure, string loadedPath)
    {
        if (TryCreate(failure.Message, loadedPath, out var diagnostic))
            failure.Data[DataKey] = diagnostic;
    }

    /// <summary>Returns the diagnostic <see cref="Attach"/> stored on <paramref name="ex"/>, if any.</summary>
    internal static UnresolvedSdkDiagnostic? From(Exception ex) => ex.Data[DataKey] as UnresolvedSdkDiagnostic;
}
