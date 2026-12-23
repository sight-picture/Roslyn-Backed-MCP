using Microsoft.CodeAnalysis;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Contracts;

namespace RoslynMcp.Tests.Helpers;

/// <summary>
/// <see cref="DelegatingWorkspaceManager"/> with switchable faults on apply, solution read, reload and
/// version restore. A hook left null forwards to the wrapped manager.
/// </summary>
internal sealed class FaultingWorkspaceManager(IWorkspaceManager inner)
    : DelegatingWorkspaceManager(inner), IWorkspaceReloader
{
    public Func<string, Solution, bool>? Apply { get; set; }
    public Func<Solution, Solution>? NextSolutionRead { get; set; }
    public Func<string, Task<WorkspaceStatusDto>>? Reload { get; set; }
    public Action<string, int>? Restore { get; set; }

    /// <summary>Reload attempts made through this manager, including faulted ones.</summary>
    public int ReloadCount { get; private set; }

    public override bool TryApplyChanges(string workspaceId, Solution newSolution) =>
        Apply?.Invoke(workspaceId, newSolution) ?? base.TryApplyChanges(workspaceId, newSolution);

    public override Solution GetCurrentSolution(string workspaceId)
    {
        var solution = base.GetCurrentSolution(workspaceId);
        var transform = NextSolutionRead;
        NextSolutionRead = null;
        return transform?.Invoke(solution) ?? solution;
    }

    public override void RestoreVersion(string workspaceId, int version)
    {
        Restore?.Invoke(workspaceId, version);
        base.RestoreVersion(workspaceId, version);
    }

    Task<WorkspaceStatusDto> IWorkspaceReloader.ReloadAsync(string workspaceId, CancellationToken ct)
    {
        ReloadCount++;
        return Reload?.Invoke(workspaceId) ?? base.ReloadAsync(workspaceId, ct);
    }
}
