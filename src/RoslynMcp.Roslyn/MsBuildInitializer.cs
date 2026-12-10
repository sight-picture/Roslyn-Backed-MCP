using Microsoft.Build.Locator;
using Microsoft.Extensions.Logging;
using RoslynMcp.Core.Services;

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
    /// so in-process evaluation uses the SDK that compiles and builds the workspace. When that
    /// directory pins an SDK the host cannot resolve, registration falls back to the SDK the server
    /// resolves outside any workspace, and the load proceeds so the BuildHost reports the pin.
    /// Safe to call multiple times; subsequent calls are no-ops.
    /// </summary>
    /// <param name="loadedPath">The solution or project file being opened.</param>
    /// <param name="logger">Receives a warning when the workspace's SDK pin cannot be resolved.</param>
    public static void EnsureInitializedForWorkspaceLoad(string loadedPath, ILogger logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(loadedPath);
        ArgumentNullException.ThrowIfNull(logger);
        RegisterOnce(() =>
        {
            var workspaceDirectory = Path.GetDirectoryName(Path.GetFullPath(loadedPath))
                ?? throw InvalidOperationErrors.Internal("The loaded workspace path has no containing directory.");
            VisualStudioInstance? instance;
            try
            {
                instance = FirstSdkInstance(workspaceDirectory);
            }
            catch (InvalidOperationException unresolvedPin)
            {
                // The SDK resolver rejected the workspace's global.json. Register what the server
                // resolves outside any workspace; the BuildHost then reports the pin (unresolvedSdk).
                logger.LogWarning(
                    "The workspace's .NET SDK could not be resolved for in-process MSBuild ({Reason}); registering the server's default SDK instead",
                    unresolvedPin.Message);
                instance = FirstSdkInstance(AppContext.BaseDirectory);
            }

            MSBuildLocator.RegisterInstance(instance ?? throw new InvalidOperationException(NoInstancesMessage));
        });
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
