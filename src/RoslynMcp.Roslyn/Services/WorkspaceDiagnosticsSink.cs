using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.Extensions.Logging;
using RoslynMcp.Core.Models;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Roslyn.Services;

/// <summary>
/// Owns the bounded `ConcurrentQueue&lt;DiagnosticDto&gt;` for a single workspace session and
/// wires the <see cref="MSBuildWorkspace.WorkspaceFailed"/> handler that classifies and enqueues
/// each workspace-failure event. Extracted from <see cref="WorkspaceManager.LoadIntoSessionAsync"/>
/// so the diagnostics-sink concern is independently testable and the manager stays focused on
/// orchestration. Severity is normalized at ingress (via
/// <see cref="WorkspaceDiagnosticSeverityClassifier"/>) and once more after open, before the
/// session is published (<see cref="MarkSkippedProjectsAsync"/>), which preserves the contract
/// that <c>workspace_load</c>, <c>workspace_status</c>, <c>project_diagnostics</c>, and the
/// <c>roslyn://workspaces</c> resource all see the same severity.
/// </summary>
internal sealed class WorkspaceDiagnosticsSink
{
    private readonly ConcurrentQueue<DiagnosticDto> _queue = new();
    private readonly int _maxDiagnostics;

    public WorkspaceDiagnosticsSink(int maxDiagnostics)
    {
        _maxDiagnostics = maxDiagnostics;
    }

    public ConcurrentQueue<DiagnosticDto> Queue => _queue;

    public void AttachTo(MSBuildWorkspace workspace, string workspaceId, ILogger logger)
    {
        workspace.RegisterWorkspaceFailedHandler(args =>
        {
            var severity = WorkspaceDiagnosticSeverityClassifier.Classify(
                args.Diagnostic.Kind, args.Diagnostic.Message);
            var dto = new DiagnosticDto(
                Id: $"WORKSPACE_{args.Diagnostic.Kind}".ToUpperInvariant(),
                Message: args.Diagnostic.Message,
                Severity: severity,
                Category: "Workspace",
                FilePath: null,
                Location: null);
            _queue.Enqueue(dto);
            while (_queue.Count > _maxDiagnostics)
            {
                _queue.TryDequeue(out _);
            }

            logger.LogWarning(
                "Workspace {WorkspaceId} diagnostic {DiagnosticId} ({Severity})",
                workspaceId,
                dto.Id,
                dto.Severity);
        });
    }

    /// <summary>
    /// Downgrades the refusals of unsupported projects (see <see cref="UnsupportedProjectDiagnostic"/>)
    /// to Info severity and records the skipped project file, keeping queue order. Runs after the
    /// open: whether a skipped project is still needed depends on the loaded solution.
    /// </summary>
    public async Task MarkSkippedProjectsAsync(
        Solution loaded, string workspaceId, ILogger logger, CancellationToken ct)
    {
        var skipped = 0;
        for (var remaining = _queue.Count; remaining > 0 && _queue.TryDequeue(out var diagnostic); remaining--)
        {
            if (diagnostic.Id == "WORKSPACE_FAILURE"
                && await UnsupportedProjectDiagnostic.FindSkippedProjectPathAsync(diagnostic.Message, loaded, ct)
                    .ConfigureAwait(false) is { } projectPath)
            {
                diagnostic = diagnostic with { Severity = "Info", FilePath = projectPath };
                skipped++;
            }

            _queue.Enqueue(diagnostic);
        }

        if (skipped > 0)
        {
            logger.LogInformation(
                "Workspace {WorkspaceId}: reclassified {Count} unsupported-project diagnostic(s) as Info",
                workspaceId,
                skipped);
        }
    }
}
