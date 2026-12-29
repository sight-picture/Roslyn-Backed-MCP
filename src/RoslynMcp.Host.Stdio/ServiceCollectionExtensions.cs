using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using RoslynMcp.Core.Services;
using RoslynMcp.Host.Stdio.Diagnostics;
using RoslynMcp.Host.Stdio.Runtime;
using RoslynMcp.Host.Stdio.Security;
using RoslynMcp.Host.Stdio.Services;
using RoslynMcp.Host.Stdio.Tools;
using RoslynMcp.Roslyn;
using RoslynMcp.Roslyn.Services;

namespace RoslynMcp.Host.Stdio;

/// <summary>
/// Extension methods for registering Host.Stdio composition-root services
/// (host-bound options + the NuGet version checker pair). Shared between the
/// production <c>Program.cs</c> startup path and DI test fixtures so both stay
/// in lock-step — adding a new host-side singleton in one place means it lights
/// up for both production and tests automatically.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the host-side options bag + the NuGet version-checker pair
    /// (both <see cref="NuGetVersionChecker"/> as a concrete singleton AND
    /// <see cref="ILatestVersionProvider"/> bridged to the same instance).
    /// </summary>
    /// <param name="services">The service collection to register against.</param>
    /// <param name="workspaceManagerOptions">Pre-bound workspace-manager options (env-var resolved in production, defaults in tests).</param>
    /// <param name="validationServiceOptions">Pre-bound validation-service options.</param>
    /// <param name="previewStoreOptions">Pre-bound preview-store options.</param>
    /// <param name="executionGateOptions">Pre-bound execution-gate options.</param>
    /// <param name="securityOptions">Pre-bound security options.</param>
    /// <param name="scriptingServiceOptions">Pre-bound scripting-service options.</param>
    /// <param name="referenceResponsePager">Pre-bound reference response byte budget; defaults when omitted.</param>
    /// <returns>The same <paramref name="services"/> for chaining.</returns>
    /// <remarks>
    /// Dual <see cref="NuGetVersionChecker"/> / <see cref="ILatestVersionProvider"/>
    /// registration: tool methods inject the interface; some call sites resolve the
    /// concrete type. The factory binds both to the same singleton.
    /// </remarks>
    public static IServiceCollection AddRoslynMcpHostServices(
        this IServiceCollection services,
        WorkspaceManagerOptions workspaceManagerOptions,
        ValidationServiceOptions validationServiceOptions,
        PreviewStoreOptions previewStoreOptions,
        ExecutionGateOptions executionGateOptions,
        SecurityOptions securityOptions,
        ScriptingServiceOptions scriptingServiceOptions,
        ReferenceResponsePager? referenceResponsePager = null,
        DisambiguationResponsePager? disambiguationResponsePager = null)
    {
        services.AddSingleton(workspaceManagerOptions);
        services.AddSingleton(validationServiceOptions);
        services.AddSingleton(previewStoreOptions);
        services.AddSingleton(executionGateOptions);
        services.AddSingleton(securityOptions);
        services.AddSingleton<SanctionedPathValidator>(provider => async (workspaceId, path, ct) =>
        {
            var server = RequestMcpServerContext.Current
                ?? throw new PublicInvalidOperationException("Fork storage authorization requires an active MCP request. Retry workspace_fork_apply through the connected client.");
            return await ClientRootPathValidator.ValidatePathAgainstRootsAsync(server, path, ct,
                securityOptions: provider.GetRequiredService<SecurityOptions>(),
                expandSanctionedRoots: RootExpansionGrantRegistry.IsGranted(workspaceId)).ConfigureAwait(false);
        });
        services.AddSingleton(scriptingServiceOptions);
        services.AddSingleton(referenceResponsePager ?? ReferenceResponsePager.Default);
        services.AddSingleton(disambiguationResponsePager ?? DisambiguationResponsePager.Default);

        // Tool methods inject the interface directly. Defaults keep non-production composition
        // roots secret-safe and output-free; Program replaces the sink registration after it
        // parses the operator-selected observability option.
        services.TryAddSingleton<IServerObservabilitySink, DisabledServerObservabilitySink>();
        services.TryAddSingleton<ServerObservabilityReporter>();
        services.TryAddSingleton<IUnexpectedExceptionReporter>(static provider =>
            provider.GetRequiredService<ServerObservabilityReporter>());
        services.AddSingleton<ServerProcessMetadata>();

        services.AddHttpClient(NuGetVersionChecker.HttpClientName);
        services.AddSingleton(sp => new NuGetVersionChecker(
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetService<ILogger<NuGetVersionChecker>>()));
        services.AddSingleton<ILatestVersionProvider>(
            sp => sp.GetRequiredService<NuGetVersionChecker>());

        // workspace-cache-store-infrastructure: persistent on-disk cache for the heavy parts
        // of MSBuild evaluation (project graph + per-project metadata-reference list). Internal
        // service consumed by WorkspaceManager's live fast path; not exposed as an MCP tool.
        // Defaults to ~/.roslyn-mcp/cache/.
        services.AddSingleton<IWorkspaceCacheStore>(
            sp => new WorkspaceCacheStore(sp.GetService<ILogger<WorkspaceCacheStore>>()));

        services.AddRoslynServices();
        return services;
    }
}
