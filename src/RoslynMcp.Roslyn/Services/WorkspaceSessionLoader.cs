using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.ExceptionServices;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.Extensions.Logging;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Roslyn.Services;

/// <summary>
/// Creates a fresh <see cref="MSBuildWorkspace"/> with optional MSBuild global-property
/// overrides, attaches a <see cref="WorkspaceDiagnosticsSink"/> for workspace-failed events,
/// opens the requested solution or project, and retargets file-based analyzer references onto
/// the shadow-copy loader. Extracted from <see cref="WorkspaceManager.LoadIntoSessionAsync"/>
/// so the per-load workspace-construction concern is independently testable and the
/// manager retains the atomic swap-on-success pattern that
/// <c>autoreload-cascade-stdio-host-crash</c> depends on (readers always observe either the
/// prior loaded workspace OR the fully initialized new workspace, never a half-initialized
/// session).
/// </summary>
/// <remarks>
/// Not sealed so <c>WorkspaceSessionLoaderFailureTests</c> can derive a test double that
/// simulates a partial-load failure without touching disk. <c>InternalsVisibleTo</c> on
/// <c>RoslynMcp.Roslyn</c> exposes the type to the test assembly.
/// </remarks>
internal class WorkspaceSessionLoader
{
    internal const string SupportedPathCorrection = "Path must identify a solution (.sln/.slnx) or C# project (.csproj).";
    internal WorkspaceResourceDisposer? ResourceDisposerForTesting { get; set; }
    internal Func<CancellationToken, ValueTask<IWorkspaceAdmissionLifetime?>>? AdmissionFactoryForTesting { get; set; }
    internal Action<MSBuildWorkspace, AnalyzerReferenceIsolation.AnalyzerShadowLoaderLease>? AfterLeaseCreatedForTesting { get; set; }

    /// <summary>
    /// Creates a new <see cref="MSBuildWorkspace"/>, attaches the diagnostics sink, opens
    /// the supplied solution or project path, and retargets file-based analyzer references
    /// onto per-lease shadow-copy loaders. The caller owns disposal of the returned workspace
    /// AND analyzer-shadow lease on both success (transferred to the session) and failure
    /// (the manager's finally block disposes the partial workspace/lease if this method throws
    /// after returning, but the throw-before-return case is the loader's responsibility). The
    /// lease is never null: platforms/configurations where isolation cannot run get a no-op
    /// empty lease (analyzer-shadow-loader-lifecycle).
    /// </summary>
    public virtual async Task<(MSBuildWorkspace Workspace, AnalyzerReferenceIsolation.AnalyzerShadowLoaderLease Lease)> CreateAndOpenAsync(
        string workspaceId,
        string path,
        IDictionary<string, string>? globalProperties,
        WorkspaceDiagnosticsSink diagnostics,
        ILogger logger,
        CancellationToken ct)
    {
        // The first load decides the process's MSBuild: anchor it at the workspace's global.json,
        // as the BuildHost does, so in-process evaluation agrees with compilation.
        MsBuildInitializer.EnsureInitializedForWorkspaceLoad(path, logger);
        var forkConfig = ForkAdmissionMaterial.Find(path);
        IWorkspaceAdmissionLifetime? admissionExecution = AdmissionFactoryForTesting is { } admissionFactory
            ? await admissionFactory(ct).ConfigureAwait(false)
            : forkConfig is null ? null : await ForkAdmissionExecution.CreateAsync(forkConfig, null, TimeProvider.System, logger, ct).ConfigureAwait(false);
        MSBuildWorkspace? workspace = null;
        AnalyzerReferenceIsolation.AnalyzerShadowLoaderLease? analyzerLease = null;
        var returningWorkspace = false;
        var nativeStarted = false;
        Exception? primaryFailure = null;
        var disposer = ResourceDisposerForTesting ?? WorkspaceResourceDisposer.Default;
        List<Exception> CleanupOwnedResources() => WorkspaceResourceDisposer.DisposeOrdered(
            () =>
            {
                var abandoned = workspace;
                workspace = null;
                disposer.DisposeWorkspace(abandoned);
            },
            () =>
            {
                var abandoned = analyzerLease;
                analyzerLease = null;
                disposer.DisposeLease(abandoned);
            });
        try
        {
            var effectiveProperties = admissionExecution?.Properties(globalProperties) ?? globalProperties;
            // selfhosted-shadow-copy-analyzer-reference-test-fails: when caller passes MSBuild
            // global properties (e.g. Configuration=Release), thread them into MSBuildWorkspace
            // so ProjectReference OutputItemType="Analyzer" entries resolve against the right
            // bin/<config>/ tree. Without this, the default Configuration=Debug evaluation drops
            // analyzer references on Release-only checkouts (CI runners) because the Debug
            // TargetPath does not exist on disk.
            workspace = (effectiveProperties is { Count: > 0 })
                ? MSBuildWorkspace.Create(effectiveProperties)
                : MSBuildWorkspace.Create();
            // Kept apart from the bounded diagnostics sink, so eviction cannot hide a failure.
            var nativeFailures = new ConcurrentQueue<string>();
            if (admissionExecution is not null)
                workspace.RegisterWorkspaceFailedHandler(args =>
                {
                    if (args.Diagnostic.Kind == Microsoft.CodeAnalysis.WorkspaceDiagnosticKind.Failure)
                        nativeFailures.Enqueue(args.Diagnostic.Message);
                });
            if (globalProperties is { Count: > 0 })
            {
                logger.LogInformation(
                    "Workspace {WorkspaceId}: created MSBuildWorkspace with {Count} global property override(s)",
                    workspaceId,
                    globalProperties.Count);
            }

            diagnostics.AttachTo(workspace, workspaceId, logger);

            BuildWarningDiagnostics buildWarnings;
            var uiCulture = CultureInfo.CurrentUICulture;
            var binlogDirectory = BuildWarningDiagnostics.TryCreateLogDirectory();
            try
            {
                if (path.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) ||
                    path.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
                {
                    nativeStarted = true;
                    await BuildWarningDiagnostics.OpenSolutionAsync(workspace, path, binlogDirectory, ct)
                        .ConfigureAwait(false);
                }
                else if (path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    nativeStarted = true;
                    await BuildWarningDiagnostics.OpenProjectAsync(workspace, path, binlogDirectory, ct)
                        .ConfigureAwait(false);
                }
                else
                {
                    throw new PublicArgumentException(SupportedPathCorrection, nameof(path));
                }

                admissionExecution?.Complete();
                admissionExecution?.ThrowIfRefused();
                buildWarnings = !nativeFailures.IsEmpty || diagnostics.HasFailureErrors
                    ? BuildWarningDiagnostics.Read(binlogDirectory, uiCulture, ct)
                    : BuildWarningDiagnostics.Empty;
            }
            finally
            {
                BuildWarningDiagnostics.TryDeleteLogDirectory(binlogDirectory);
            }

            using var restoreWarnings = new RestoreWarningDiagnostics(
                workspace.CurrentSolution.Projects.Select(project => project.FilePath),
                MsBuildMetadataHelper.GetWorkspaceGlobalProperties(workspace));
            foreach (var message in nativeFailures)
            {
                switch (buildWarnings.Classify(message))
                {
                    case BuildEventClassification.Warning:
                        continue;
                    case BuildEventClassification.Error:
                        throw new PublicInvalidOperationException(
                            "The retained fork could not be loaded without native build errors. Correct the project build errors and retry.",
                            InvalidOperationErrors.Internal("The native fork load reported an invocation-local failure."));
                    case BuildEventClassification.Unknown:
                        if (WorkspaceDiagnosticSeverityClassifier.IsKnownSdkWarning(message))
                            continue;
                        if (restoreWarnings.IsRestoreWarning(message, ct))
                            continue;
                        if (await UnsupportedProjectDiagnostic.FindSkippedProjectPathAsync(message, workspace.CurrentSolution, ct)
                                .ConfigureAwait(false) is null)
                            throw new PublicInvalidOperationException(
                                "The retained fork could not be loaded without native build errors. Correct the project build errors and retry.",
                                InvalidOperationErrors.Internal("The native fork load reported an invocation-local failure."));
                        break;
                }
            }
            await diagnostics.ReclassifyAfterOpenAsync(
                    workspace.CurrentSolution, buildWarnings, restoreWarnings, workspaceId, logger, ct)
                .ConfigureAwait(false);

            analyzerLease = AnalyzerReferenceIsolation.RetargetFileReferencesToShadowLoader(
                workspace.CurrentSolution,
                workspaceId,
                logger);
            AfterLeaseCreatedForTesting?.Invoke(workspace, analyzerLease);
            if (analyzerLease.RetargetedReferenceCount > 0)
            {
                logger.LogInformation(
                    "Workspace {WorkspaceId}: retargeted {Count} analyzer reference(s) to shadow-copy loaders.",
                    workspaceId,
                    analyzerLease.RetargetedReferenceCount);
            }

            returningWorkspace = true;
            return (workspace, analyzerLease);
        }
        catch (Exception failure)
        {
            // Partial-load failure: dispose the half-initialized workspace (and any analyzer
            // shadow lease created before the throw — lease after workspace, so Roslyn has
            // released the analyzer references first) before propagating, so the caller does
            // not have to track ownership of a return-value-not-yet-handed-out.
            primaryFailure = failure;
            // An unresolvable global.json SDK pin surfaces only as BuildHost text; attach its
            // validated form for the tool error envelope without replacing the primary failure.
            ReportSafely(failure, () => UnresolvedSdkDiagnostic.Attach(failure, path));
            var cleanupFailures = new List<Exception>();
            if (!nativeStarted)
            {
                try { admissionExecution?.Complete(); }
                catch (Exception completionFailure)
                { cleanupFailures.Add(completionFailure); }
            }
            cleanupFailures.AddRange(CleanupOwnedResources());
            if (cleanupFailures.Count > 0)
            {
                var cleanupError = new AggregateException(cleanupFailures);
                failure.Data["WorkspaceSessionLoader.CleanupFailures"] = cleanupError;
                ReportSafely(failure, () => logger.LogError(cleanupError,
                    "Disposing resources after failed workspace load failed; the original load failure is preserved"));
            }
            throw;
        }
        finally
        {
            Exception? admissionCleanupFailure = null;
            try
            {
                admissionExecution?.Dispose();
            }
            catch (Exception failure) { admissionCleanupFailure = failure; }
            var warning = admissionExecution?.CleanupWarning;
            Exception? terminalFailure = null;
            List<Exception>? cleanupFailures = null;
            if (returningWorkspace && (admissionCleanupFailure is not null || warning is not null))
            {
                terminalFailure = admissionCleanupFailure;
                if (terminalFailure is null && warning is { } retainedWarning)
                    terminalFailure = InvalidOperationErrors.Internal(retainedWarning);
                cleanupFailures = CleanupOwnedResources();
            }
            var protectedFailure = primaryFailure ?? terminalFailure;
            if (admissionCleanupFailure is not null)
                ReportSafely(protectedFailure ?? admissionCleanupFailure,
                    () => logger.LogError(admissionCleanupFailure, "Disposing fork admission execution failed"));
            if (warning is not null && protectedFailure is { } warningFailure)
                ReportSafely(warningFailure, () => logger.LogWarning("{Warning}", warning));
            if (cleanupFailures is { Count: > 0 } && terminalFailure is { } cleanupTerminal)
            {
                var cleanupError = new AggregateException(cleanupFailures);
                cleanupTerminal.Data["WorkspaceSessionLoader.CleanupFailures"] = cleanupError;
                ReportSafely(cleanupTerminal, () => logger.LogError(cleanupError,
                    "Disposing resources after fork admission cleanup failed"));
            }
            if (terminalFailure is not null) ExceptionDispatchInfo.Capture(terminalFailure).Throw();
        }
    }

    private static void ReportSafely(Exception protectedFailure, Action report)
    {
        try { report(); }
        catch (Exception reportingFailure)
        {
            const string key = "WorkspaceSessionLoader.ReportingFailures";
            if (protectedFailure.Data[key] is not List<Exception> failures)
                protectedFailure.Data[key] = failures = [];
            failures.Add(reportingFailure);
        }
    }
}
