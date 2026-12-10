using Microsoft.Build.Locator;
using Microsoft.Extensions.Logging;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Roslyn;

/// <summary>
/// Ensures that MSBuild is registered with <see cref="MSBuildLocator"/> exactly once per process.
/// </summary>
/// <remarks>
/// Registration must happen before any Roslyn workspace types attempt to load build logic. This
/// class uses a double-checked lock to guarantee safe one-time initialization in multi-threaded
/// scenarios. The first caller decides which SDK's MSBuild is registered for the process lifetime:
/// <see cref="EnsureInitializedForWorkspaceLoad"/> anchors that choice at the workspace being opened,
/// <see cref="EnsureInitialized"/> at the process working directory.
/// </remarks>
public static class MsBuildInitializer
{
    private const string NoInstancesMessage = "No instances of MSBuild could be detected.";

    private static bool _initialized;
    private static readonly object _lock = new();

    /// <summary>
    /// Registers the default MSBuild instance (the SDK the process working directory resolves) if
    /// none has been registered yet. Safe to call multiple times; subsequent calls are no-ops.
    /// </summary>
    public static void EnsureInitialized() => RegisterOnce(static () => MSBuildLocator.RegisterDefaults());

    /// <summary>
    /// Registers the MSBuild of the SDK that <paramref name="loadedPath"/>'s directory resolves
    /// (its <c>global.json</c>, as the Roslyn BuildHost resolves it) if none has been registered yet,
    /// so in-process evaluation uses the SDK that compiles and builds the workspace. When no SDK
    /// resolves from that directory (typically a global.json pin the host cannot satisfy), registration
    /// falls back to the SDK the server resolves outside any workspace, and the load proceeds so the
    /// BuildHost reports the pin.
    /// Safe to call multiple times; subsequent calls are no-ops.
    /// </summary>
    /// <param name="loadedPath">The solution or project file being opened.</param>
    /// <param name="logger">Receives a fixed warning (no resolver text) when no SDK resolves from the workspace directory.</param>
    public static void EnsureInitializedForWorkspaceLoad(string loadedPath, ILogger logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(loadedPath);
        ArgumentNullException.ThrowIfNull(logger);
        RegisterOnce(() =>
        {
            var workspaceDirectory = Path.GetDirectoryName(Path.GetFullPath(loadedPath))
                ?? throw InvalidOperationErrors.Internal("The loaded workspace path has no containing directory.");
            VisualStudioInstance instance;
            try
            {
                instance = SelectSdkInstance(workspaceDirectory, logger);
            }
            catch (InvalidOperationException noInstance)
            {
                // Only a failed selection: RegisterInstance's own refusals say nothing about installed SDKs.
                MsBuildUnavailableDiagnostic.AttachIfNoUsableSdk(noInstance, MsBuildUnavailableDiagnostic.RuntimeDotnetRoot());
                throw;
            }

            MSBuildLocator.RegisterInstance(instance);
        });
    }

    private static VisualStudioInstance SelectSdkInstance(string workspaceDirectory, ILogger logger)
    {
        VisualStudioInstance? instance;
        try
        {
            instance = FirstSdkInstance(workspaceDirectory);
        }
        catch (InvalidOperationException)
        {
            // The SDK resolver failed from the workspace directory (typically a global.json pin it
            // cannot satisfy). Register what the server resolves outside any workspace; the BuildHost
            // then reports a pin as unresolvedSdk, and any other resolver failure recurs below.
            // Fixed text only: the resolver's message carries absolute paths, and operator logs never
            // include exception text (docs/stdio-client-integration.md).
            logger.LogWarning(
                "Could not resolve a .NET SDK from the workspace directory; registering MSBuild from the server's directory instead.");
            instance = FirstSdkInstance(AppContext.BaseDirectory);
        }

        return instance ?? throw InvalidOperationErrors.Internal(NoInstancesMessage);
    }

    private static VisualStudioInstance? FirstSdkInstance(string workingDirectory) =>
        MSBuildLocator.QueryVisualStudioInstances(new VisualStudioInstanceQueryOptions
        {
            DiscoveryTypes = DiscoveryType.DotNetSdk,
            WorkingDirectory = workingDirectory,
        }).FirstOrDefault();

    private static void RegisterOnce(Action register)
    {
        if (_initialized) return;
        lock (_lock)
        {
            if (_initialized) return;
            if (!MSBuildLocator.IsRegistered)
            {
                register();
            }
            _initialized = true;
        }
    }
}
