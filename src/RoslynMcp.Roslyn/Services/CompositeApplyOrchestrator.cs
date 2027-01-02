using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Roslyn.Services;

public sealed class CompositeApplyOrchestrator : ICompositeApplyOrchestrator
{
    private readonly IWorkspaceManager _workspace;
    private readonly ICompositePreviewStore _compositePreviewStore;
    private readonly IChangeTracker? _changeTracker;
    private readonly ILogger<CompositeApplyOrchestrator>? _logger;
    private readonly IUnexpectedExceptionReporter? _exceptionReporter;
    private readonly IUndoService? _undoService;
    private readonly Func<string, CancellationToken, Task>? _beforeCreatePublish;

    public CompositeApplyOrchestrator(
        IWorkspaceManager workspace,
        ICompositePreviewStore compositePreviewStore,
        IChangeTracker? changeTracker = null,
        ILogger<CompositeApplyOrchestrator>? logger = null,
        IUnexpectedExceptionReporter? exceptionReporter = null,
        IUndoService? undoService = null)
    {
        _workspace = workspace;
        _compositePreviewStore = compositePreviewStore;
        _changeTracker = changeTracker;
        _logger = logger;
        _exceptionReporter = exceptionReporter;
        _undoService = undoService;
    }

    internal CompositeApplyOrchestrator(
        IWorkspaceManager workspace,
        ICompositePreviewStore compositePreviewStore,
        IChangeTracker changeTracker,
        IUndoService undoService,
        Func<string, CancellationToken, Task> beforeCreatePublish)
        : this(workspace, compositePreviewStore, changeTracker, undoService: undoService)
    {
        _beforeCreatePublish = beforeCreatePublish;
    }

    public async Task<ApplyResultDto> ApplyCompositeAsync(
        string previewToken,
        CompositeRedemptionAdmission admission,
        CancellationToken ct)
    {
        var entry = _compositePreviewStore.Retrieve(previewToken, admission.GatedWorkspaceId);
        if (entry is null)
        {
            return new ApplyResultDto(false, [], "Preview token is invalid, expired, or stale because the workspace changed since the preview was generated. Please create a new preview.");
        }

        var (workspaceId, _, _, mutations) = entry.Value;
        // composite-redemption-admission-boundary: a token bound to a session this host never
        // admitted (a persisted record redeemed by a different host, or a closed session) is refused
        // BEFORE undo capture or the first write. The reload in CompleteApplyAsync used to be the
        // first place the missing session surfaced, after every file had already been written.
        if (!_workspace.ContainsWorkspace(workspaceId))
        {
            throw _workspace.CreateWorkspaceNotFoundException(workspaceId);
        }

        // Lifecycle invalidation, not unrelated workspace-version changes, governs token validity.
        if (mutations.Count == 0)
        {
            return new ApplyResultDto(
                false,
                [],
                "Preview token yielded no file mutations — the composite preview produced no file-level changes. Re-issue the preview with a different operation set.");
        }

        // The caller's admission runs on the CLAIMED entry — the mutations about to be written — not on
        // an earlier peek: a persisted record can be swapped between the two. A refusal throws here,
        // before undo capture or any write, and propagates (it is not an I/O failure).
        await admission.AdmitWriteSet(workspaceId, mutations.Select(m => m.FilePath).ToArray(), ct).ConfigureAwait(false);

        // Read before the first write: the reload afterwards is compared against it.
        var loadedProjectFiles = WorkspaceProjectLoss.LoadedProjectFiles(_workspace.GetStatus(workspaceId));
        var appliedFiles = new List<string>();
        var publishingCreates = false;
        IReadOnlyList<FileSnapshotDto> snapshots = [];
        var capture = UndoCaptureId.None;
        var completed = false;
        try
        {
            // Validate the complete set before capturing undo or writing any file. Imported
            // documents may be readable through an alias but must not become write targets.
            foreach (var mutation in mutations)
            {
                if (mutation.Mode == CompositeFileMutationMode.Create)
                {
                    if (!CompositeCreateDestination.IsAvailable(mutation.FilePath))
                        throw new CompositeCreateConflictException();
                }
                else
                {
                    WorkspacePhysicalPathGuard.EnsurePhysicalPath(mutation.FilePath);
                    if (mutation.Mode == CompositeFileMutationMode.Edit && File.Exists(mutation.FilePath))
                    {
                        var existingBytes = await File.ReadAllBytesAsync(mutation.FilePath, ct).ConfigureAwait(false);
                        if (!SourceFileEncoding.IsLosslessUnicode(existingBytes))
                        {
                            return new ApplyResultDto(
                                false,
                                [],
                                $"Cannot apply changes: '{mutation.FilePath}' is not valid UTF-8 and has no byte-order mark, so rewriting it would corrupt its text. Convert it to UTF-8 first.");
                        }
                    }
                }
            }

            snapshots = await BuildUndoSnapshotsAsync(mutations, ct).ConfigureAwait(false);
            var preparedUndo = _undoService?.Prepare(
                workspaceId,
                $"Composite operation ({snapshots.Count} files)",
                preApplySolution: null,
                snapshots);
            // Publish undo only once every Create has landed. An incomplete create phase publishes
            // no undo, so the previous target stays; its outputs are left on disk and listed in the ledger.
            publishingCreates = true;
            foreach (var mutation in mutations.Where(mutation => mutation.Mode == CompositeFileMutationMode.Create))
            {
                await ApplyMutationAsync(mutation, ct).ConfigureAwait(false);
                appliedFiles.Add(mutation.FilePath);
            }

            publishingCreates = false;
            try
            {
                foreach (var mutation in mutations.Where(mutation => mutation.Mode != CompositeFileMutationMode.Create))
                {
                    await ApplyMutationAsync(mutation, ct).ConfigureAwait(false);
                    appliedFiles.Add(mutation.FilePath);
                }
            }
            finally
            {
                capture = PublishWrittenUndoSnapshots(preparedUndo, appliedFiles);
            }

            var result = await CompleteApplyAsync(
                previewToken,
                workspaceId,
                appliedFiles,
                capture,
                loadedProjectFiles,
                ct).ConfigureAwait(false);
            completed = true;
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return ProjectFailure(ex, previewToken, appliedFiles, mutations.Count, publishingCreates);
        }
        finally
        {
            // A canceled caller may never see a result, so the ledger carries what was left changed.
            if (!completed)
            {
                RecordFailedApply(workspaceId, snapshots, appliedFiles, capture);
            }
        }
    }

    private void RecordFailedApply(
        string workspaceId,
        IReadOnlyList<FileSnapshotDto> snapshots,
        IReadOnlyCollection<string> appliedFiles,
        UndoCaptureId capture)
    {
        var written = appliedFiles.Select(Path.GetFullPath).ToHashSet(FileSystemPath.Comparer);
        var changed = snapshots
            .Where(snapshot => written.Contains(snapshot.FilePath) && UndoService.DiffersFromPreImage(snapshot))
            .Select(snapshot => snapshot.FilePath)
            .ToList();
        if (changed.Count > 0)
        {
            _changeTracker?.RecordChange(
                workspaceId,
                $"Failed composite operation ({changed.Count} files)",
                changed,
                "apply_composite",
                capture);
        }
    }

    /// <summary>
    /// Reads preimages before the first write. Create preimages are always absent; deleted
    /// and edited files keep their original bytes.
    /// </summary>
    private async Task<IReadOnlyList<FileSnapshotDto>> BuildUndoSnapshotsAsync(
        IReadOnlyList<CompositeFileMutation> mutations,
        CancellationToken ct)
    {
        if (_undoService is null && _changeTracker is null)
        {
            return [];
        }

        var seen = new HashSet<string>(FileSystemPath.Comparer);
        var fileSnapshots = new List<FileSnapshotDto>(mutations.Count);
        foreach (var mutation in mutations)
        {
            // First occurrence wins: a later mutation of the same path must not re-snapshot state
            // that an earlier mutation in this composite would already have changed.
            var normalizedPath = Path.GetFullPath(mutation.FilePath);
            if (seen.Add(normalizedPath))
            {
                fileSnapshots.Add(mutation.Mode == CompositeFileMutationMode.Create
                    ? FileSnapshotCapture.FromBytesOrFallback(normalizedPath, bytes: null, fallbackText: null)
                    : await FileSnapshotCapture.CaptureAsync(normalizedPath, fallbackTextFactory: null, ct)
                        .ConfigureAwait(false));
            }
        }

        return fileSnapshots;
    }

    /// <summary>
    /// Publishes undo for the files actually written. A composite that wrote nothing leaves the
    /// previous undo target in place.
    /// </summary>
    private UndoCaptureId PublishWrittenUndoSnapshots(
        PreparedUndoCapture? prepared,
        IReadOnlyCollection<string> appliedFiles)
    {
        if (prepared?.FileSnapshots is not { } snapshots)
        {
            return UndoCaptureId.None;
        }

        var written = appliedFiles.Select(Path.GetFullPath).ToHashSet(FileSystemPath.Comparer);
        var owned = snapshots.Where(snapshot => written.Contains(snapshot.FilePath)).ToArray();
        return owned.Length == 0
            ? UndoCaptureId.None
            : _undoService!.Publish(prepared, owned, UndoRecoveryMode.Full);
    }

    private async Task ApplyMutationAsync(CompositeFileMutation mutation, CancellationToken ct)
    {
        if (mutation.Mode == CompositeFileMutationMode.Delete)
        {
            if (File.Exists(mutation.FilePath))
            {
                File.Delete(mutation.FilePath);
            }

            return;
        }

        var directory = Path.GetDirectoryName(mutation.FilePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        if (mutation.Mode == CompositeFileMutationMode.Create)
        {
            await AtomicFileWriter.CreateAllTextAsync(
                mutation.FilePath, mutation.UpdatedContent ?? string.Empty, ct, _logger, _exceptionReporter, _beforeCreatePublish)
                .ConfigureAwait(false);
            return;
        }

        // Existing source files retain their on-disk encoding.
        var preApplyBytes = File.Exists(mutation.FilePath)
            ? await File.ReadAllBytesAsync(mutation.FilePath, ct).ConfigureAwait(false)
            : null;
        await AtomicFileWriter.WriteAllTextAsync(
            mutation.FilePath,
            mutation.UpdatedContent ?? string.Empty,
            ct,
            _logger,
            encoding: SourceFileEncoding.FromBytes(preApplyBytes),
            exceptionReporter: _exceptionReporter).ConfigureAwait(false);
    }

    private async Task<ApplyResultDto> CompleteApplyAsync(
        string previewToken,
        string workspaceId,
        IReadOnlyCollection<string> appliedFiles,
        UndoCaptureId capture,
        IReadOnlyList<string> loadedProjectFiles,
        CancellationToken ct)
    {
        var status = await _workspace.ReloadAsync(workspaceId, ct).ConfigureAwait(false);
        _compositePreviewStore.Invalidate(previewToken);
        var distinctFiles = appliedFiles.Distinct(FileSystemPath.Comparer).ToList();
        _changeTracker?.RecordChange(
            workspaceId,
            $"Composite operation ({distinctFiles.Count} files)",
            distinctFiles,
            "apply_composite",
            capture);
        if (WorkspaceProjectLoss.FindLostProject(status, loadedProjectFiles) is { } lostProject)
        {
            _logger?.LogWarning("Composite apply reload for {WorkspaceId} did not load project {ProjectFile}.",
                workspaceId, lostProject);
            return new ApplyResultDto(false, distinctFiles, WorkspaceProjectLoss.ForwardApplyError);
        }

        return new ApplyResultDto(true, distinctFiles, null);
    }

    private ApplyResultDto ProjectFailure(
        Exception failure,
        string previewToken,
        IReadOnlyCollection<string> appliedFiles,
        int mutationCount,
        bool publishingCreates)
    {
        // Completed mutations are not rolled back.
        var applied = appliedFiles.Distinct(FileSystemPath.Comparer).ToList();
        var detail = UnexpectedExceptionReporting.Report(
            _exceptionReporter,
            failure,
            UnexpectedExceptionCategory.CompositeApply).Public;
        var failingTarget = $"mutation[{appliedFiles.Count}]";
        _logger?.LogWarning(
            "Composite apply failed after {AppliedCount} of {TotalCount} mutation(s); failing target: {FailingTarget}. " +
            "Prior writes are left in place (no rollback); correlationId={CorrelationId}.",
            appliedFiles.Count,
            mutationCount,
            failingTarget,
            detail.CorrelationId);
        if (failure is CompositeCreateConflictException)
        {
            var prefix = appliedFiles.Count > 0
                ? $"Partial composite apply: {applied.Count} file(s) were written before a new-file destination became unavailable. Inspect appliedFiles. "
                : "Composite apply stopped before any files were written because a new-file destination became unavailable. ";
            return new ApplyResultDto(false, applied,
                prefix + $"Choose an unused physical destination and re-preview. correlationId={detail.CorrelationId}");
        }

        if (publishingCreates && applied.Count == 0)
        {
            return new ApplyResultDto(false, applied,
                $"Composite apply failed before any new file was published. Resolve the filesystem failure and re-preview. correlationId={detail.CorrelationId}");
        }

        if (appliedFiles.Count > 0)
        {
            return new ApplyResultDto(false, applied,
                $"Partial composite apply: {applied.Count} file(s) were written before the failure at {failingTarget}. " +
                $"Inspect appliedFiles, resolve the filesystem failure, and re-preview. correlationId={detail.CorrelationId}");
        }

        // A disk-persisted token is consumed when the apply claims it; a memory token survives.
        var nextStep = _compositePreviewStore.PeekChangedPaths(previewToken) is not null
            ? "Resolve the filesystem failure and retry with the same token."
            : "The preview token was consumed; resolve the filesystem failure and re-preview.";
        return new ApplyResultDto(false, applied,
            $"Composite apply failed before any files were written. {nextStep} correlationId={detail.CorrelationId}");
    }
}
