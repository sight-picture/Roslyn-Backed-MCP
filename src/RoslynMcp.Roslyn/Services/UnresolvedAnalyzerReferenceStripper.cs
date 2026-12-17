using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.Extensions.Logging;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Roslyn.Services;

/// <summary>
/// Removes <see cref="UnresolvedAnalyzerReference"/> entries from every project in a loaded
/// workspace in memory without writing project files to disk. These entries are produced when an
/// analyzer file referenced by the project cannot be located (typical for analyzer projects
/// targeting netstandard2.0 whose build output is not yet on disk). Leaving them in place causes
/// Roslyn-internal switches over AnalyzerReference subtypes to throw
/// <c>InvalidOperationException("Unexpected value 'UnresolvedAnalyzerReference'")</c> from
/// SymbolFinder, Compilation.GetDiagnostics, and similar APIs. Each strip emits a
/// <c>WORKSPACE_UNRESOLVED_ANALYZER</c> warning (severity Warning, not Error) so callers can
/// still discover that something was filtered. Extracted from
/// <see cref="WorkspaceManager.LoadIntoSessionAsync"/> — workspace-manager-decompose-restore-and-
/// analyzer-subsystems — as a zero-external-caller, purely code-moved collaborator.
/// </summary>
/// <remarks>
/// Not sealed so a future test double can derive and override the virtual surface, mirroring
/// <see cref="WorkspaceSessionLoader"/>'s pattern.
/// </remarks>
internal class UnresolvedAnalyzerReferenceStripper
{
    internal static readonly Action<Workspace, ProjectId, AnalyzerReference>? DefaultRemoveAnalyzerReferenceInMemory =
        typeof(Workspace)
            .GetMethod(
                "OnAnalyzerReferenceRemoved",
                BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null,
                [typeof(ProjectId), typeof(AnalyzerReference)],
                modifiers: null)
            ?.CreateDelegate<Action<Workspace, ProjectId, AnalyzerReference>>();

    private readonly Action<Workspace, ProjectId, AnalyzerReference>? _removeAnalyzerReferenceInMemory;

    public UnresolvedAnalyzerReferenceStripper()
        : this(DefaultRemoveAnalyzerReferenceInMemory)
    {
    }

    internal UnresolvedAnalyzerReferenceStripper(
        Action<Workspace, ProjectId, AnalyzerReference>? removeAnalyzerReferenceInMemory)
    {
        _removeAnalyzerReferenceInMemory = removeAnalyzerReferenceInMemory;
    }

    public virtual Task StripAsync(
        string workspaceId,
        MSBuildWorkspace workspace,
        ConcurrentQueue<DiagnosticDto> diagnosticsQueue,
        int maxDiagnosticsPerWorkspace,
        ILogger logger,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (_removeAnalyzerReferenceInMemory is null)
        {
            throw InvalidOperationErrors.Internal(
                "Workspace.OnAnalyzerReferenceRemoved(ProjectId, AnalyzerReference) is unavailable on the loaded Microsoft.CodeAnalysis.Workspaces assembly.");
        }

        var originalSolution = workspace.CurrentSolution;
        var toStrip = new List<(ProjectId ProjectId, UnresolvedAnalyzerReference Reference)>();
        var newDiagnostics = new List<DiagnosticDto>();

        foreach (var project in originalSolution.Projects)
        {
            var unresolved = project.AnalyzerReferences
                .OfType<UnresolvedAnalyzerReference>()
                .Distinct()
                .ToList();

            if (unresolved.Count == 0) continue;

            foreach (var reference in unresolved)
            {
                toStrip.Add((project.Id, reference));

                var displayName = reference.Display ?? reference.FullPath ?? "<unknown>";
                newDiagnostics.Add(new DiagnosticDto(
                    Id: "WORKSPACE_UNRESOLVED_ANALYZER",
                    Message: $"Unresolved analyzer reference removed from project '{project.Name}': {displayName}. " +
                             "Run `dotnet build` on the analyzer project to produce the missing analyzer output, " +
                             "then run `workspace_reload`.",
                    Severity: WorkspaceDiagnosticSeverityClassifier.Classify(WorkspaceDiagnosticKind.Warning, ""),
                    Category: "Workspace",
                    FilePath: project.FilePath,
                    Location: null));
            }
        }

        if (toStrip.Count == 0) return Task.CompletedTask;

        foreach (var (projectId, reference) in toStrip)
        {
            if (workspace.CurrentSolution.GetProject(projectId)?.AnalyzerReferences.Contains(reference) == true)
            {
                _removeAnalyzerReferenceInMemory(workspace, projectId, reference);
            }
        }

        foreach (var dto in newDiagnostics)
        {
            diagnosticsQueue.Enqueue(dto);
            while (diagnosticsQueue.Count > maxDiagnosticsPerWorkspace)
            {
                diagnosticsQueue.TryDequeue(out _);
            }
        }

        logger.LogInformation(
            "Workspace {WorkspaceId}: stripped {Count} UnresolvedAnalyzerReference entries in memory to prevent downstream crashes.",
            workspaceId, toStrip.Count);

        return Task.CompletedTask;
    }
}
