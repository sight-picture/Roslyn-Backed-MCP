using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Contracts;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Roslyn.Services;

/// <summary>
/// apply-undo-workflow-service-extraction: owns the domain decisions of the
/// <c>apply_with_verify</c> and <c>revert_apply_by_sequence</c> tools so the Host-layer
/// wrappers only map the returned outcomes onto their JSON wire shapes. Extracted from
/// <c>ApplyWithVerifyTool</c>/<c>UndoTools</c> so other Roslyn-layer consumers (e.g. the
/// dependent apply/verify workflow consolidation) can reuse the same apply → compile_check →
/// diff → rollback decision path without going through the MCP tool surface.
/// </summary>
public interface IApplyUndoWorkflowService
{
    /// <summary>
    /// Applies a previously previewed refactoring, verifies the workspace still compiles by
    /// comparing pre/post error IDENTITIES (id+file+line), and — when new errors appear and
    /// <paramref name="rollbackOnError"/> is <see langword="true"/> — reverts the apply. Returns
    /// one of the <see cref="ApplyVerifyOutcome"/> shapes describing what happened. An apply that
    /// could not be compiled is never reported as applied; with <paramref name="rollbackOnError"/>
    /// an uncompilable baseline refuses the apply and an uncompilable result reverts it. A caller
    /// cancellation observed after a successful apply triggers a bounded best-effort revert on a
    /// fresh token before the <see cref="OperationCanceledException"/> is surfaced. A truncated
    /// preview is refused unless <paramref name="force"/> is <see langword="true"/>.
    /// </summary>
    Task<ApplyVerifyOutcome> ApplyWithVerifyAsync(string previewToken, bool rollbackOnError, bool force, CancellationToken ct);

    /// <summary>
    /// Reverts the apply identified by <paramref name="sequenceNumber"/>, surfacing the underlying
    /// <see cref="IUndoService.RevertBySequenceAsync"/> result as a documented
    /// <see cref="SequenceRevertOutcome"/> instead of a raw <c>Reason</c>/<c>BlockingSequences</c>
    /// tuple.
    /// </summary>
    Task<SequenceRevertOutcome> RevertBySequenceAsync(string workspaceId, int sequenceNumber, CancellationToken ct);
}

/// <summary>
/// Outcome of <see cref="IApplyUndoWorkflowService.ApplyWithVerifyAsync"/>. Each variant maps onto
/// one JSON shape of the <c>apply_with_verify</c> tool (<c>apply_failed</c>, <c>applied</c>,
/// <c>applied_with_errors</c>, the <c>rolled_back</c>/<c>rollback_failed</c> pair of
/// <see cref="RolledBack"/>, and <see cref="Unverified"/>).
/// </summary>
public abstract record ApplyVerifyOutcome
{
    private ApplyVerifyOutcome() { }

    /// <summary>The apply itself failed; nothing was mutated (<c>status="apply_failed"</c>).</summary>
    public sealed record ApplyFailed(string? Error) : ApplyVerifyOutcome;

    /// <summary>The apply succeeded and introduced no new compile errors (<c>status="applied"</c>).</summary>
    public sealed record Applied(
        IReadOnlyList<string> AppliedFiles,
        int PreErrorCount,
        int PostErrorCount) : ApplyVerifyOutcome;

    /// <summary>
    /// The apply introduced new errors but <c>rollbackOnError</c> was <see langword="false"/>, so the
    /// broken state is preserved for inspection (<c>status="applied_with_errors"</c>).
    /// </summary>
    public sealed record AppliedWithErrors(
        IReadOnlyList<string> AppliedFiles,
        IReadOnlyList<DiagnosticDto> IntroducedErrors,
        int PreErrorCount,
        int PostErrorCount) : ApplyVerifyOutcome;

    /// <summary>
    /// The apply introduced new errors and a rollback was attempted. <see cref="Reverted"/> is
    /// <see langword="true"/> for <c>status="rolled_back"</c> and <see langword="false"/> for
    /// <c>status="rollback_failed"</c> (the revert itself also failed).
    /// </summary>
    public sealed record RolledBack(
        bool Reverted,
        IReadOnlyList<string> AppliedFiles,
        IReadOnlyList<DiagnosticDto> IntroducedErrors,
        int PreErrorCount,
        int PostErrorCount) : ApplyVerifyOutcome;

    /// <summary>
    /// The apply happened but could not be compiled, so nothing is known about new errors.
    /// <see cref="Reverted"/> is <see langword="null"/> when no rollback was requested
    /// (<c>status="applied_unverified"</c>), otherwise it selects <c>rolled_back</c> or
    /// <c>rollback_failed</c>.
    /// </summary>
    public sealed record Unverified(
        bool? Reverted,
        IReadOnlyList<string> AppliedFiles,
        int PreErrorCount,
        int PostErrorCount,
        string Message) : ApplyVerifyOutcome;
}

/// <summary>
/// Outcome of <see cref="IApplyUndoWorkflowService.RevertBySequenceAsync"/> — a documented Roslyn-layer
/// projection of <see cref="RevertBySequenceResult"/> (1:1 fields) so Host wrappers and other consumers
/// read named properties instead of inspecting <c>Reason</c>/<c>BlockingSequences</c> strings from the
/// undo service directly.
/// </summary>
/// <param name="Reverted">Whether the target apply was successfully reverted.</param>
/// <param name="RevertedOperation">Human-readable description of the reverted operation, or <see langword="null"/> on failure.</param>
/// <param name="AffectedFiles">The file set the target apply touched; empty when the revert failed before locating the target.</param>
/// <param name="Reason">Machine-readable failure code (<c>unknown-sequence</c>/<c>already-reverted</c>/<c>dependency-blocked</c>/<c>revert-failed</c>) or <see langword="null"/> on success.</param>
/// <param name="BlockingSequences">Later overlapping sequence numbers when <see cref="Reason"/> is <c>dependency-blocked</c>; otherwise <see langword="null"/>.</param>
public sealed record SequenceRevertOutcome(
    bool Reverted,
    string? RevertedOperation,
    IReadOnlyList<string> AffectedFiles,
    string? Reason,
    IReadOnlyList<int>? BlockingSequences)
{
    /// <summary>Same meaning as <see cref="UndoEntry.RefusedFile"/>.</summary>
    public string? RefusedFile { get; init; }
}

/// <inheritdoc cref="IApplyUndoWorkflowService"/>
public sealed class ApplyUndoWorkflowService : IApplyUndoWorkflowService
{
    private readonly IRefactoringService _refactoringService;
    private readonly ICompileCheckService _compileCheckService;
    private readonly IUndoService _undoService;
    private readonly IPreviewStore _previewStore;
    private readonly TimeSpan _revertBudget;
    private readonly ILogger? _logger;

    public ApplyUndoWorkflowService(
        IRefactoringService refactoringService,
        ICompileCheckService compileCheckService,
        IUndoService undoService,
        IPreviewStore previewStore,
        ILoggerFactory? loggerFactory = null,
        ValidationServiceOptions? options = null)
    {
        _refactoringService = refactoringService;
        _compileCheckService = compileCheckService;
        _undoService = undoService;
        _previewStore = previewStore;
        _revertBudget = ResolveRevertBudget(options);
        _logger = loggerFactory?.CreateLogger(typeof(ApplyUndoWorkflowService).FullName ?? nameof(ApplyUndoWorkflowService));
    }

    /// <summary>
    /// apply-with-verify-cancelled-result-compensation: best-effort revert issued when a
    /// cancellation is observed after a successful apply, on a fresh configuration-bounded
    /// token (the caller's own token is already cancelled and cannot drive the rollback). A revert
    /// failure — either a <see langword="false"/> result or a thrown exception — is logged at Error
    /// and never swallowed (Directive #3), and never masks the caller's cancellation, which the
    /// caller rethrows after this returns.
    /// </summary>
    private async Task BestEffortRevertAfterCancellationAsync(string workspaceId)
    {
        using var revertCts = new CancellationTokenSource(_revertBudget);
        try
        {
            var recovered = await _undoService.RevertAsync(workspaceId, revertCts.Token).ConfigureAwait(false);
            if (!recovered)
            {
                _logger?.LogError(
                    "apply_with_verify: best-effort revert after cancellation reported failure for workspace {WorkspaceId}; the applied edit may still be present.",
                    workspaceId);
            }
        }
        catch (Exception revertEx)
        {
            _logger?.LogError(
                revertEx,
                "apply_with_verify: best-effort revert after cancellation threw for workspace {WorkspaceId}; the applied edit may still be present.",
                workspaceId);
        }
    }

    /// <inheritdoc/>
    public async Task<ApplyVerifyOutcome> ApplyWithVerifyAsync(string previewToken, bool rollbackOnError, bool force, CancellationToken ct)
    {
        var workspaceId = _previewStore.PeekWorkspaceId(previewToken)
            ?? throw new PreviewTokenStaleException(
                previewToken,
                $"Preview token '{previewToken}' has expired or was invalidated: the workspace was reloaded after the preview was created, dropping the stored solution snapshot. Re-issue the paired *_preview call against the current workspace.");

        var projectFilter = ResolveProjectFilter(previewToken);
        var preBaseline = await CaptureCompleteSnapshotAsync(
            _compileCheckService,
            workspaceId,
            projectFilter,
            ct).ConfigureAwait(false);
        if (rollbackOnError && preBaseline.UnevaluatedReason is { } unverified)
        {
            return new ApplyVerifyOutcome.ApplyFailed($"{unverified} Nothing was applied.");
        }

        var applyResult = await _refactoringService.ApplyRefactoringAsync(previewToken, "apply_with_verify", force, ct).ConfigureAwait(false);
        if (!applyResult.Success)
        {
            return new ApplyVerifyOutcome.ApplyFailed(applyResult.Error);
        }

        return await VerifyAppliedEditAsync(
            workspaceId,
            projectFilter,
            preBaseline,
            applyResult,
            rollbackOnError,
            ct).ConfigureAwait(false);
    }

    private string? ResolveProjectFilter(string previewToken)
    {
        if (_previewStore.Retrieve(previewToken) is not { } previewEntry)
        {
            return null;
        }

        var originalSolution = previewEntry.OriginalSolution;
        var modifiedSolution = previewEntry.ModifiedSolution;
        var solutionChanges = modifiedSolution.GetChanges(originalSolution);
        if (solutionChanges.GetAddedProjects().Any() || solutionChanges.GetRemovedProjects().Any())
        {
            return null;
        }

        var projectChanges = solutionChanges.GetProjectChanges().ToList();
        if (projectChanges.Count == 0)
        {
            return null;
        }

        var changedPaths = new List<string?>();
        foreach (var projectChange in projectChanges)
        {
            CollectChangedFilePaths(projectChange, changedPaths);
        }

        return VerifyProjectScope.ResolveSingleProject(
            [modifiedSolution, originalSolution],
            projectChanges.Select(projectChange => projectChange.ProjectId),
            changedPaths);
    }

    private static void CollectChangedFilePaths(ProjectChanges projectChange, List<string?> changedPaths)
    {
        foreach (var docId in projectChange.GetChangedDocuments())
        {
            changedPaths.Add(projectChange.NewProject.GetDocument(docId)?.FilePath);
            changedPaths.Add(projectChange.OldProject.GetDocument(docId)?.FilePath);
        }

        foreach (var docId in projectChange.GetAddedDocuments())
        {
            changedPaths.Add(projectChange.NewProject.GetDocument(docId)?.FilePath);
        }

        foreach (var docId in projectChange.GetRemovedDocuments())
        {
            changedPaths.Add(projectChange.OldProject.GetDocument(docId)?.FilePath);
        }
    }

    /// <summary>
    /// Captures an error snapshot that covers the whole scope. A cancelled <c>compile_check</c>
    /// returns a partial result, which must never stand in for a verification: it is surfaced
    /// as cancellation instead.
    /// </summary>
    internal static async Task<CompilationErrorSnapshot> CaptureCompleteSnapshotAsync(
        ICompileCheckService compileCheckService,
        string workspaceId,
        string? projectFilter,
        CancellationToken ct)
    {
        var snapshot = await CompilationVerification.CaptureAsync(
            compileCheckService,
            workspaceId,
            projectFilter,
            ct).ConfigureAwait(false);
        if (!snapshot.Cancelled)
        {
            return snapshot;
        }

        ct.ThrowIfCancellationRequested();
        throw new OperationCanceledException(ct);
    }

    /// <summary>The configured budget for a revert that runs after the caller's token is cancelled.</summary>
    internal static TimeSpan ResolveRevertBudget(ValidationServiceOptions? options)
    {
        var configured = options?.ApplyRevertTimeout ?? TimeSpan.FromSeconds(30);
        return configured > TimeSpan.Zero ? configured : TimeSpan.FromSeconds(30);
    }

    private async Task<ApplyVerifyOutcome> VerifyAppliedEditAsync(
        string workspaceId,
        string? projectFilter,
        CompilationErrorSnapshot preBaseline,
        ApplyResultDto applyResult,
        bool rollbackOnError,
        CancellationToken ct)
    {
        try
        {
            var postCheck = await CaptureCompleteSnapshotAsync(
                _compileCheckService,
                workspaceId,
                projectFilter,
                ct).ConfigureAwait(false);

            IReadOnlyList<DiagnosticDto> newErrors = preBaseline.Evaluated
                ? CompilationVerification.FindIntroducedDiagnostics(preBaseline, postCheck)
                : [];

            if (newErrors.Count == 0)
            {
                if ((preBaseline.UnevaluatedReason ?? postCheck.UnevaluatedReason) is { } unverified)
                {
                    return await ResolveUnverifiedApplyAsync(
                        workspaceId, unverified, preBaseline, postCheck, applyResult, rollbackOnError, ct).ConfigureAwait(false);
                }

                return new ApplyVerifyOutcome.Applied(
                    applyResult.AppliedFiles, preBaseline.ErrorCount, postCheck.ErrorCount);
            }

            if (!rollbackOnError)
            {
                return new ApplyVerifyOutcome.AppliedWithErrors(
                    applyResult.AppliedFiles, newErrors, preBaseline.ErrorCount, postCheck.ErrorCount);
            }

            var reverted = await _undoService.RevertAsync(workspaceId, ct).ConfigureAwait(false);
            return new ApplyVerifyOutcome.RolledBack(
                reverted, applyResult.AppliedFiles, newErrors, preBaseline.ErrorCount, postCheck.ErrorCount);
        }
        catch (OperationCanceledException)
        {
            await BestEffortRevertAfterCancellationAsync(workspaceId).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<ApplyVerifyOutcome> ResolveUnverifiedApplyAsync(
        string workspaceId,
        string unverified,
        CompilationErrorSnapshot preBaseline,
        CompilationErrorSnapshot postCheck,
        ApplyResultDto applyResult,
        bool rollbackOnError,
        CancellationToken ct)
    {
        bool? reverted = rollbackOnError
            ? await _undoService.RevertAsync(workspaceId, ct).ConfigureAwait(false)
            : null;
        var consequence = reverted switch
        {
            true => "The apply was reverted. The workspace is back to the pre-apply state.",
            false => "The rollback failed and the workspace is in an inconsistent state. Inspect manually.",
            null => "The change is applied and was not verified. Call revert_last_apply to undo it.",
        };
        return new ApplyVerifyOutcome.Unverified(
            reverted, applyResult.AppliedFiles, preBaseline.ErrorCount, postCheck.ErrorCount, $"{unverified} {consequence}");
    }

    /// <inheritdoc/>
    public async Task<SequenceRevertOutcome> RevertBySequenceAsync(string workspaceId, int sequenceNumber, CancellationToken ct)
    {
        var result = await _undoService.RevertBySequenceAsync(workspaceId, sequenceNumber, ct).ConfigureAwait(false);
        return new SequenceRevertOutcome(
            result.Reverted,
            result.RevertedOperation,
            result.AffectedFiles,
            result.Reason,
            result.BlockingSequences)
        {
            RefusedFile = result.RefusedFile,
        };
    }
}
