using Microsoft.CodeAnalysis;
using RoslynMcp.Core.Services;

namespace RoslynMcp.Tests.Helpers;

/// <summary>Records an apply in production order: the files hold the applied content when undo is published.</summary>
internal static class UndoArrangements
{
    public static UndoCaptureId PublishApplied(this IUndoService undo, PreparedUndoCapture prepared) =>
        undo.Publish(prepared, prepared.FileSnapshots, UndoRecoveryMode.Full);

    /// <summary>For arrangements whose writes have already landed.</summary>
    public static UndoCaptureId PublishApplied(
        this IUndoService undo,
        string workspaceId,
        string description,
        Solution? preApplySolution,
        IReadOnlyList<FileSnapshotDto>? fileSnapshots) =>
        undo.PublishApplied(undo.Prepare(workspaceId, description, preApplySolution, fileSnapshots));
}
