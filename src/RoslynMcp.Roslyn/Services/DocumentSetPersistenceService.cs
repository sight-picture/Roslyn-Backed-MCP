using System.Security.AccessControl;
using System.Text;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Roslyn.Services;

/// <summary>
/// Persists Roslyn document-set and project-reference changes while preserving
/// semantically unchanged project-file bytes.
/// </summary>
internal sealed class DocumentSetPersistenceService
{
    private readonly IWorkspaceManager _workspace;
    private readonly ILogger _logger;
    private readonly IDocumentSetFileSystem _fileSystem;

    public DocumentSetPersistenceService(IWorkspaceManager workspace, ILogger logger)
        : this(workspace, logger, PhysicalDocumentSetFileSystem.Instance)
    {
    }

    internal DocumentSetPersistenceService(
        IWorkspaceManager workspace,
        ILogger logger,
        IDocumentSetFileSystem fileSystem)
    {
        _workspace = workspace;
        _logger = logger;
        _fileSystem = fileSystem;
    }

    public async Task<(bool Success, IReadOnlyList<string> AppliedFiles)> PersistAsync(
        string workspaceId,
        Solution currentSolution,
        Solution modifiedSolution,
        SolutionChanges solutionChanges,
        CancellationToken ct,
        Action<RollbackRecovery>? reportRecovery)
    {
        DocumentSetPersistenceState? persistenceState = null;

        try
        {
            if (!TryValidateDocumentFilePaths(currentSolution, modifiedSolution, solutionChanges, out var invalidPathReason))
            {
                _logger.LogWarning(
                    "Refusing to persist changes for workspace {WorkspaceId}: {Reason}",
                    workspaceId,
                    invalidPathReason);
                return (false, []);
            }

            // PersistCoreAsync writes document bytes before TryApplyChanges. Reject linked
            // document paths before the first snapshot or write, including imported files.
            WorkspacePhysicalPathGuard.EnsureChangedDocumentPathsArePhysical(currentSolution, modifiedSolution);
            persistenceState = await CreatePersistenceStateAsync(
                workspaceId,
                currentSolution,
                modifiedSolution,
                solutionChanges,
                ct).ConfigureAwait(false);
            if (!TryValidateLosslessDocumentEncodings(modifiedSolution, solutionChanges, persistenceState, out var nonUnicodePath))
            {
                _logger.LogWarning(
                    "Refusing to persist changes for workspace {WorkspaceId}: '{Path}' is not valid UTF-8 and has no byte-order mark.",
                    workspaceId,
                    nonUnicodePath);
                return (false, []);
            }

            await PersistCoreAsync(
                workspaceId,
                currentSolution,
                modifiedSolution,
                solutionChanges,
                persistenceState,
                ct).ConfigureAwait(false);

            return (true, persistenceState.GetDistinctAppliedFiles());
        }
        catch (Exception ex)
        {
            if (persistenceState is not null)
            {
                await RollBackAsync(
                    workspaceId,
                    persistenceState,
                    ex,
                    reportRecovery).ConfigureAwait(false);
            }

            if (ex is OperationCanceledException)
            {
                throw;
            }

            if (ex is not IOException
                && ex is not UnauthorizedAccessException
                && ex is not InvalidOperationException)
            {
                throw;
            }

            _logger.LogWarning(ex, "Failed to persist document set changes for workspace {WorkspaceId}", workspaceId);
            return (false, []);
        }
    }

    private async Task<DocumentSetPersistenceState> CreatePersistenceStateAsync(
        string workspaceId,
        Solution currentSolution,
        Solution modifiedSolution,
        SolutionChanges solutionChanges,
        CancellationToken ct)
    {
        var allCsprojSnapshots = await CsprojSemanticEquality.SnapshotProjectsAsync(
            currentSolution.Projects
                .Select(project => project.FilePath)
                .Where(path => !string.IsNullOrWhiteSpace(path))!,
            _logger,
            ct).ConfigureAwait(false);
        // Resolve every physical project-file intent against the original snapshots before
        // document writes or MSBuildWorkspace effects can change the XML being planned.
        var projectFileMutations = ProjectReferenceMutationRenderer.Plan(
            currentSolution,
            modifiedSolution,
            allCsprojSnapshots,
            ct);
        var sdkProjectCsprojSnapshots = SnapshotSdkProjectCsprojs(solutionChanges, allCsprojSnapshots);
        var fileSnapshots = await SnapshotPotentiallyMutatedFilesAsync(
            currentSolution,
            modifiedSolution,
            solutionChanges,
            allCsprojSnapshots.Keys,
            ct).ConfigureAwait(false);

        return new DocumentSetPersistenceState(
            sdkProjectCsprojSnapshots,
            projectFileMutations.Select(mutation => mutation.Path).ToList(),
            allCsprojSnapshots,
            fileSnapshots,
            projectFileMutations,
            // A removed document frees its own path, so re-adding it is a replacement.
            solutionChanges.GetProjectChanges()
                .SelectMany(change => change.GetRemovedDocuments())
                .Select(id => currentSolution.GetDocument(id)?.FilePath)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => Path.GetFullPath(path!)),
            WorkspaceProjectLoss.LoadedProjectFiles(_workspace.GetStatus(workspaceId)));
    }

    private async Task PersistCoreAsync(
        string workspaceId,
        Solution currentSolution,
        Solution modifiedSolution,
        SolutionChanges solutionChanges,
        DocumentSetPersistenceState persistenceState,
        CancellationToken ct)
    {
        foreach (var projectChange in solutionChanges.GetProjectChanges())
        {
            await PersistProjectDocumentChangesAsync(
                currentSolution,
                modifiedSolution,
                projectChange,
                persistenceState,
                ct).ConfigureAwait(false);
        }

        var syncedSolution = await SyncLinkedSiblingDocumentsAsync(
            modifiedSolution,
            solutionChanges,
            ct).ConfigureAwait(false);

        await ApplyChangesAsync(
            workspaceId,
            syncedSolution,
            persistenceState,
            ct).ConfigureAwait(false);
    }

    private static async Task<Solution> SyncLinkedSiblingDocumentsAsync(
        Solution modifiedSolution,
        SolutionChanges solutionChanges,
        CancellationToken ct)
    {
        var changedDocIds = new HashSet<DocumentId>();
        var excludedDocIds = new HashSet<DocumentId>();
        foreach (var projectChange in solutionChanges.GetProjectChanges())
        {
            foreach (var id in projectChange.GetChangedDocuments())
            {
                changedDocIds.Add(id);
                excludedDocIds.Add(id);
            }

            foreach (var id in projectChange.GetAddedDocuments())
            {
                excludedDocIds.Add(id);
            }

            foreach (var id in projectChange.GetRemovedDocuments())
            {
                excludedDocIds.Add(id);
            }
        }

        if (changedDocIds.Count == 0)
        {
            return modifiedSolution;
        }

        var updatedTextsByPath = new Dictionary<string, Microsoft.CodeAnalysis.Text.SourceText>(FileSystemPath.Comparer);
        foreach (var docId in changedDocIds)
        {
            var doc = modifiedSolution.GetDocument(docId);
            if (doc is null || string.IsNullOrWhiteSpace(doc.FilePath))
            {
                continue;
            }

            var resolvedPath = PhysicalPathResolver.Resolve(doc.FilePath);
            if (!updatedTextsByPath.ContainsKey(resolvedPath))
            {
                updatedTextsByPath[resolvedPath] = await doc.GetTextAsync(ct).ConfigureAwait(false);
            }
        }

        if (updatedTextsByPath.Count == 0)
        {
            return modifiedSolution;
        }

        var syncedSolution = modifiedSolution;
        foreach (var project in modifiedSolution.Projects)
        {
            foreach (var doc in project.Documents)
            {
                if (excludedDocIds.Contains(doc.Id) || string.IsNullOrWhiteSpace(doc.FilePath))
                {
                    continue;
                }

                if (!updatedTextsByPath.TryGetValue(PhysicalPathResolver.Resolve(doc.FilePath), out var newText))
                {
                    continue;
                }

                var currentText = await doc.GetTextAsync(ct).ConfigureAwait(false);
                if (!currentText.ContentEquals(newText))
                {
                    syncedSolution = syncedSolution.WithDocumentText(doc.Id, newText);
                }
            }
        }

        return syncedSolution;
    }

    private async Task PersistProjectDocumentChangesAsync(
        Solution currentSolution,
        Solution modifiedSolution,
        ProjectChanges projectChange,
        DocumentSetPersistenceState persistenceState,
        CancellationToken ct)
    {
        var addedDocuments = projectChange.GetAddedDocuments().ToList();
        await PersistAddedDocumentsAsync(
            modifiedSolution,
            addedDocuments,
            persistenceState,
            ct).ConfigureAwait(false);
        await PersistChangedDocumentsAsync(
            modifiedSolution,
            projectChange.GetChangedDocuments(),
            persistenceState,
            ct).ConfigureAwait(false);
        await PersistRemovedDocumentsAsync(
            currentSolution,
            projectChange.GetRemovedDocuments(),
            persistenceState).ConfigureAwait(false);
    }

    private static Dictionary<string, CsprojSemanticEquality.ProjectFileSnapshot> SnapshotSdkProjectCsprojs(
        SolutionChanges solutionChanges,
        IReadOnlyDictionary<string, CsprojSemanticEquality.ProjectFileSnapshot> allCsprojSnapshots)
    {
        var sdkProjectCsprojSnapshots =
            new Dictionary<string, CsprojSemanticEquality.ProjectFileSnapshot>(FileSystemPath.Comparer);
        foreach (var projectChange in solutionChanges.GetProjectChanges())
        {
            if (!projectChange.GetAddedDocuments().Any()
                || projectChange.NewProject.FilePath is not { } projectPath
                || sdkProjectCsprojSnapshots.ContainsKey(projectPath))
            {
                continue;
            }

            if (!allCsprojSnapshots.TryGetValue(projectPath, out var snapshot))
            {
                throw new IOException(
                    $"Could not snapshot project file '{projectPath}' before persistence.");
            }

            var document = XDocument.Parse(snapshot.Content, LoadOptions.PreserveWhitespace);
            if (ProjectMetadataParser.IsSdkStyleWithDefaultCompileItems(document))
            {
                sdkProjectCsprojSnapshots[projectPath] = snapshot;
            }
        }

        return sdkProjectCsprojSnapshots;
    }

    private async Task PersistAddedDocumentsAsync(
        Solution modifiedSolution,
        IReadOnlyCollection<DocumentId> addedDocuments,
        DocumentSetPersistenceState persistenceState,
        CancellationToken ct)
    {
        foreach (var documentId in addedDocuments)
        {
            var document = modifiedSolution.GetDocument(documentId);
            var filePath = RequireDocumentFilePath(document, documentId, "added");

            var directory = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                _fileSystem.CreateDirectory(directory);
            }

            var text = (await document!.GetTextAsync(ct).ConfigureAwait(false)).ToString();
            var fullPath = Path.GetFullPath(filePath);
            if (persistenceState.MayOverwriteAddedDocument(fullPath))
            {
                await WriteOwnedTextAsync(persistenceState, filePath, text, ct).ConfigureAwait(false);
            }
            else
            {
                await CreateOwnedTextAsync(persistenceState, filePath, text, ct).ConfigureAwait(false);
                persistenceState.AllowOverwrite(fullPath);
            }

            persistenceState.AppliedFiles.Add(filePath);
        }
    }

    private async Task PersistChangedDocumentsAsync(
        Solution modifiedSolution,
        IEnumerable<DocumentId> changedDocuments,
        DocumentSetPersistenceState persistenceState,
        CancellationToken ct)
    {
        foreach (var documentId in changedDocuments)
        {
            var document = modifiedSolution.GetDocument(documentId);
            var filePath = RequireDocumentFilePath(document, documentId, "changed");

            var text = (await document!.GetTextAsync(ct).ConfigureAwait(false)).ToString();
            await WriteOwnedTextAsync(persistenceState, filePath, text, ct).ConfigureAwait(false);
            persistenceState.AppliedFiles.Add(filePath);
        }
    }

    private async Task PersistRemovedDocumentsAsync(
        Solution currentSolution,
        IEnumerable<DocumentId> removedDocuments,
        DocumentSetPersistenceState persistenceState)
    {
        foreach (var documentId in removedDocuments)
        {
            var document = currentSolution.GetDocument(documentId);
            var filePath = RequireDocumentFilePath(document, documentId, "removed");

            if (_fileSystem.FileExists(filePath))
            {
                await DeleteOwnedFileAsync(persistenceState, filePath).ConfigureAwait(false);
            }

            persistenceState.AppliedFiles.Add(filePath);
        }
    }

    private static bool TryValidateDocumentFilePaths(
        Solution currentSolution,
        Solution modifiedSolution,
        SolutionChanges solutionChanges,
        out string? reason)
    {
        foreach (var addedProject in solutionChanges.GetAddedProjects())
        {
            foreach (var document in addedProject.Documents)
            {
                if (string.IsNullOrWhiteSpace(document.FilePath))
                {
                    reason = $"Added project '{addedProject.Name}' contains document '{document.Name}' with a null or empty file path.";
                    return false;
                }
            }
        }

        foreach (var removedProject in solutionChanges.GetRemovedProjects())
        {
            foreach (var document in removedProject.Documents)
            {
                if (string.IsNullOrWhiteSpace(document.FilePath))
                {
                    reason = $"Removed project '{removedProject.Name}' contains document '{document.Name}' with a null or empty file path.";
                    return false;
                }
            }
        }

        foreach (var projectChange in solutionChanges.GetProjectChanges())
        {
            foreach (var documentId in projectChange.GetAddedDocuments())
            {
                var document = modifiedSolution.GetDocument(documentId);
                if (document is null || string.IsNullOrWhiteSpace(document.FilePath))
                {
                    reason = $"Added document '{document?.Name ?? documentId.Id.ToString()}' has a null or empty file path.";
                    return false;
                }
            }

            foreach (var documentId in projectChange.GetChangedDocuments())
            {
                var currentDocument = currentSolution.GetDocument(documentId);
                var modifiedDocument = modifiedSolution.GetDocument(documentId);
                if (currentDocument is null
                    || modifiedDocument is null
                    || string.IsNullOrWhiteSpace(currentDocument.FilePath)
                    || string.IsNullOrWhiteSpace(modifiedDocument.FilePath))
                {
                    reason = $"Changed document '{modifiedDocument?.Name ?? currentDocument?.Name ?? documentId.Id.ToString()}' has a null or empty file path.";
                    return false;
                }
            }

            foreach (var documentId in projectChange.GetRemovedDocuments())
            {
                var document = currentSolution.GetDocument(documentId);
                if (document is null || string.IsNullOrWhiteSpace(document.FilePath))
                {
                    reason = $"Removed document '{document?.Name ?? documentId.Id.ToString()}' has a null or empty file path.";
                    return false;
                }
            }
        }

        reason = null;
        return true;
    }

    private static string RequireDocumentFilePath(Document? document, DocumentId documentId, string operation)
    {
        if (document is null || string.IsNullOrWhiteSpace(document.FilePath))
        {
            throw InvalidOperationErrors.Internal(
                $"Cannot persist {operation} document '{document?.Name ?? documentId.Id.ToString()}' without a file path.");
        }

        return document.FilePath;
    }

    private async Task ApplyChangesAsync(
        string workspaceId,
        Solution modifiedSolution,
        DocumentSetPersistenceState persistenceState,
        CancellationToken ct)
    {
        // MSBuildWorkspace must see the original references while it applies its change set.
        // It rewrites project files (and may rewrite document files) itself. Before every effect
        // group each captured path is verified against the last state this operation recorded for
        // it; a mismatch marks the path foreign, and the read-back after the effect then never
        // adopts it. A change landing inside an effect's own window cannot be told apart from
        // the effect's output (best-effort ownership).
        await VerifyRecordedStateAsync(persistenceState).ConfigureAwait(false);
        bool applied;
        try
        {
            applied = _workspace.TryApplyChanges(workspaceId, modifiedSolution);
            persistenceState.WorkspaceApplied = applied;
        }
        finally
        {
            await ObserveSnapshotPathsAsync(persistenceState).ConfigureAwait(false);
        }

        var plannedPaths = persistenceState.ProjectFileMutations.Select(mutation => mutation.Path)
            .ToHashSet(FileSystemPath.Comparer);

        await RunVerifiedEffectAsync(
            persistenceState,
            () => RestoreSdkProjectSnapshotsAsync(
                persistenceState.SdkProjectCsprojSnapshots, plannedPaths, ct)).ConfigureAwait(false);

        var skipTriviaPaths = persistenceState.SdkProjectCsprojSnapshots.Keys.ToHashSet(FileSystemPath.Comparer);
        skipTriviaPaths.UnionWith(plannedPaths);
        await RunVerifiedEffectAsync(
            persistenceState,
            () => CsprojSemanticEquality.RestoreTriviaOnlyDriftAsync(
                persistenceState.AllCsprojSnapshots,
                skipTriviaPaths,
                _logger,
                operationTag: "csproj-reserialization-msbuildworkspace",
                ct: ct,
                throwOnFailure: true)).ConfigureAwait(false);

        await RunVerifiedEffectAsync(
            persistenceState,
            () => PersistProjectFileMutationsAsync(persistenceState.ProjectFileMutations, ct)).ConfigureAwait(false);

        if (!applied)
        {
            throw InvalidOperationErrors.Internal(
                $"TryApplyChanges rejected persisted document-set changes for workspace '{workspaceId}'.");
        }
    }

    private static bool TryValidateLosslessDocumentEncodings(
        Solution modifiedSolution,
        SolutionChanges solutionChanges,
        DocumentSetPersistenceState persistenceState,
        out string? nonUnicodePath)
    {
        foreach (var projectChange in solutionChanges.GetProjectChanges())
        {
            foreach (var documentId in projectChange.GetAddedDocuments().Concat(projectChange.GetChangedDocuments()))
            {
                var filePath = modifiedSolution.GetDocument(documentId)?.FilePath;
                if (string.IsNullOrWhiteSpace(filePath))
                {
                    continue;
                }

                var fullPath = Path.GetFullPath(filePath);
                if (persistenceState.FileSnapshots.TryGetValue(fullPath, out var snapshot)
                    && snapshot.Existed
                    && !SourceFileEncoding.IsLosslessUnicode(snapshot.Bytes))
                {
                    nonUnicodePath = filePath;
                    return false;
                }
            }
        }

        nonUnicodePath = null;
        return true;
    }

    private async Task WriteOwnedTextAsync(
        DocumentSetPersistenceState persistenceState,
        string path,
        string text,
        CancellationToken ct)
    {
        var fullPath = Path.GetFullPath(path);
        var (encoding, postBytes) = EncodeForPath(persistenceState, fullPath, text);
        // Record the intended post-state before the effect: a write that throws can still have
        // left bytes behind, and those must stay compensable.
        persistenceState.RecordOwnedPostState(
            fullPath,
            new FileMutationSnapshot(Existed: true, Bytes: postBytes));
        try
        {
            if (ReferenceEquals(encoding, SourceFileEncoding.Utf8NoBom))
            {
                await _fileSystem.WriteAllTextAsync(path, text, ct).ConfigureAwait(false);
            }
            else
            {
                await _fileSystem.WriteAllBytesAsync(path, postBytes, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            await ObservePathAsync(persistenceState, fullPath).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Writes a document this operation adds. The exclusive create is what claims the path: another
    /// writer's file is never overwritten, adopted or compensated, whatever the earlier checks saw.
    /// </summary>
    private async Task CreateOwnedTextAsync(
        DocumentSetPersistenceState persistenceState,
        string path,
        string text,
        CancellationToken ct)
    {
        var fullPath = Path.GetFullPath(path);
        var postBytes = EncodeForPath(persistenceState, fullPath, text).Bytes;
        persistenceState.RecordOwnedPostState(
            fullPath,
            new FileMutationSnapshot(Existed: true, Bytes: postBytes));
        try
        {
            await _fileSystem.CreateNewBytesAsync(
                path,
                postBytes,
                () => persistenceState.DisownRefusedPath(fullPath),
                ct).ConfigureAwait(false);
        }
        finally
        {
            await ObservePathAsync(persistenceState, fullPath).ConfigureAwait(false);
        }
    }

    /// <summary>Encodes text the way the path's captured file was encoded (UTF-8 without BOM when it was absent).</summary>
    private static (Encoding Encoding, byte[] Bytes) EncodeForPath(
        DocumentSetPersistenceState persistenceState,
        string fullPath,
        string text)
    {
        var preBytes = persistenceState.FileSnapshots.TryGetValue(fullPath, out var preSnapshot) && preSnapshot.Existed
            ? preSnapshot.Bytes
            : null;
        var encoding = SourceFileEncoding.FromBytes(preBytes);
        return (encoding, SourceFileEncoding.EncodeWithPreamble(encoding, text));
    }

    private async Task DeleteOwnedFileAsync(DocumentSetPersistenceState persistenceState, string path)
    {
        var fullPath = Path.GetFullPath(path);
        persistenceState.RecordOwnedPostState(fullPath, FileMutationSnapshot.Absent);
        try
        {
            _fileSystem.DeleteFile(path);
        }
        finally
        {
            await ObservePathAsync(persistenceState, fullPath).ConfigureAwait(false);
        }
    }

    private async Task ObserveSnapshotPathsAsync(DocumentSetPersistenceState persistenceState)
    {
        foreach (var path in persistenceState.FileSnapshots.Keys)
        {
            await ObservePathAsync(persistenceState, path).ConfigureAwait(false);
        }
    }

    private async Task RunVerifiedEffectAsync(
        DocumentSetPersistenceState persistenceState,
        Func<Task> effect)
    {
        await VerifyRecordedStateAsync(persistenceState).ConfigureAwait(false);
        try
        {
            await effect().ConfigureAwait(false);
        }
        finally
        {
            await ObserveSnapshotPathsAsync(persistenceState).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Compares every captured path with the last state this operation recorded for it (the
    /// original snapshot for a path it has not touched). A mismatch, or a path that cannot be
    /// read, means something else changed it: the path is marked foreign and is never adopted
    /// into the ownership ledger again.
    /// </summary>
    private async Task VerifyRecordedStateAsync(DocumentSetPersistenceState persistenceState)
    {
        foreach (var path in persistenceState.FileSnapshots.Keys)
        {
            if (persistenceState.IsForeign(path))
            {
                continue;
            }

            try
            {
                var current = await ReadFileStateAsync(path, CancellationToken.None).ConfigureAwait(false);
                if (current.SameAs(persistenceState.GetLastKnownState(path)))
                {
                    continue;
                }

                _logger.LogWarning(
                    "'{Path}' changed outside the persistence operation; rollback will not overwrite it.",
                    path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(
                    ex,
                    "Could not verify '{Path}' before the next persistence effect; treating it as foreign.",
                    path);
            }

            persistenceState.MarkForeign(path);
        }
    }

    /// <summary>
    /// Reads <paramref name="path"/> back after an effect and records the on-disk state as
    /// owned by this operation unless the path is foreign. Runs inside <c>finally</c> blocks:
    /// it must not throw over the primary failure. An unreadable path keeps its previous
    /// recorded state, so the next verification marks it foreign.
    /// </summary>
    private async Task ObservePathAsync(DocumentSetPersistenceState persistenceState, string path)
    {
        try
        {
            var observed = await ReadFileStateAsync(path, CancellationToken.None).ConfigureAwait(false);
            persistenceState.RecordObservedState(path, observed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(
                ex,
                "Could not read back '{Path}' to record its post-persistence state; rollback treats only recorded states as owned.",
                path);
        }
    }

    private async Task<FileMutationSnapshot> ReadFileStateAsync(string path, CancellationToken ct)
    {
        if (!_fileSystem.FileExists(path))
        {
            return FileMutationSnapshot.Absent;
        }

        try
        {
            return new FileMutationSnapshot(
                Existed: true,
                Bytes: await _fileSystem.ReadAllBytesAsync(path, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return FileMutationSnapshot.Absent;
        }
    }

    private async Task PersistProjectFileMutationsAsync(
        IReadOnlyList<ProjectReferenceMutationRenderer.Mutation> projectFileMutations,
        CancellationToken ct)
    {
        foreach (var mutation in projectFileMutations)
        {
            var currentBytes = await _fileSystem.ReadAllBytesAsync(mutation.Path, ct).ConfigureAwait(false);
            if (!currentBytes.AsSpan().SequenceEqual(mutation.Modified))
            {
                await _fileSystem.WriteAllBytesAsync(mutation.Path, mutation.Modified, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task RestoreSdkProjectSnapshotsAsync(
        Dictionary<string, CsprojSemanticEquality.ProjectFileSnapshot> sdkProjectCsprojSnapshots,
        IReadOnlySet<string> plannedPaths,
        CancellationToken ct)
    {
        foreach (var (csprojPath, original) in sdkProjectCsprojSnapshots)
        {
            if (plannedPaths.Contains(csprojPath))
            {
                continue;
            }

            var currentBytes = await _fileSystem.ReadAllBytesAsync(csprojPath, ct).ConfigureAwait(false);
            if (!currentBytes.AsSpan().SequenceEqual(original.Bytes))
            {
                await _fileSystem.WriteAllBytesAsync(csprojPath, original.Bytes, ct).ConfigureAwait(false);
                _logger.LogDebug(
                    "Restored SDK-style csproj {Path} after TryApplyChanges injected an explicit Compile item.",
                    csprojPath);
            }
        }
    }

    private async Task<IReadOnlyDictionary<string, FileMutationSnapshot>> SnapshotPotentiallyMutatedFilesAsync(
        Solution currentSolution,
        Solution modifiedSolution,
        SolutionChanges solutionChanges,
        IEnumerable<string> allCsprojPaths,
        CancellationToken ct)
    {
        var paths = new HashSet<string>(allCsprojPaths, FileSystemPath.Comparer);

        foreach (var projectChange in solutionChanges.GetProjectChanges())
        {
            AddPath(paths, currentSolution.GetProject(projectChange.ProjectId)?.FilePath);
            AddPath(paths, modifiedSolution.GetProject(projectChange.ProjectId)?.FilePath);

            foreach (var documentId in projectChange.GetAddedDocuments())
            {
                AddPath(paths, modifiedSolution.GetDocument(documentId)?.FilePath);
            }

            foreach (var documentId in projectChange.GetChangedDocuments())
            {
                AddPath(paths, currentSolution.GetDocument(documentId)?.FilePath);
                AddPath(paths, modifiedSolution.GetDocument(documentId)?.FilePath);
            }

            foreach (var documentId in projectChange.GetRemovedDocuments())
            {
                AddPath(paths, currentSolution.GetDocument(documentId)?.FilePath);
            }
        }

        var snapshots = new Dictionary<string, FileMutationSnapshot>(FileSystemPath.Comparer);
        foreach (var path in paths.OrderBy(static path => path, FileSystemPath.Comparer))
        {
            if (_fileSystem.FileExists(path))
            {
                var bytes = await _fileSystem.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
                snapshots[path] = new FileMutationSnapshot(Existed: true, Bytes: bytes);
            }
            else
            {
                snapshots[path] = new FileMutationSnapshot(Existed: false, Bytes: null);
            }
        }

        return snapshots;
    }

    private static void AddPath(ISet<string> paths, string? path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            paths.Add(Path.GetFullPath(path));
        }
    }

    /// <summary>
    /// Compensates only paths this operation provably left in a recorded post-state. A path whose
    /// current bytes match neither the original snapshot nor a recorded post-state was changed
    /// outside this operation; it is preserved and reported as an ownership conflict. This is
    /// best-effort ownership, not atomic protection: another writer can still change a path
    /// between the ownership check and the restore or delete that follows it.
    /// </summary>
    private async Task RollBackAsync(
        string workspaceId,
        DocumentSetPersistenceState persistenceState,
        Exception persistenceFailure,
        Action<RollbackRecovery>? reportRecovery)
    {
        var rollbackFailures = new List<Exception>();
        var residualCandidates = new List<string>();
        var ownedResiduals = new List<FileSnapshotDto>();
        foreach (var (path, snapshot) in persistenceState.FileSnapshots)
        {
            var observedCurrent = false;
            var restoreAttempted = false;
            try
            {
                var ownedPostStates = persistenceState.GetOwnedPostStates(path);
                if (ownedPostStates.Count == 0)
                {
                    continue;
                }

                WorkspacePhysicalPathGuard.EnsurePhysicalPath(path);
                var current = await ReadFileStateAsync(path, CancellationToken.None).ConfigureAwait(false);
                observedCurrent = true;
                if (current.SameAs(snapshot))
                {
                    continue;
                }

                if (persistenceState.IsForeign(path) || !ownedPostStates.Any(current.SameAs))
                {
                    persistenceState.MarkForeign(path);
                    rollbackFailures.Add(new IOException(
                        $"Rollback preserved '{path}': its content changed outside this operation after the operation wrote it."));
                    continue;
                }

                restoreAttempted = true;
                // Deletion has no intervening await. Replacement rechecks the destination
                // after the temp write/flush and before each move attempt.
                if (snapshot.Existed)
                {
                    var directory = Path.GetDirectoryName(path);
                    if (!string.IsNullOrWhiteSpace(directory))
                    {
                        _fileSystem.CreateDirectory(directory);
                    }

                    await _fileSystem.RestoreBytesAtomicallyAsync(
                        path,
                        snapshot.Bytes
                            ?? throw InvalidOperationErrors.Internal(
                                $"Snapshot for existing file '{path}' did not contain bytes."),
                        current.Existed,
                        current.Bytes,
                        () => persistenceState.MarkForeign(path),
                        CancellationToken.None).ConfigureAwait(false);
                }
                else
                {
                    _fileSystem.DeleteFile(path);
                }
            }
            catch (Exception ex)
            {
                rollbackFailures.Add(ex);
                if (!observedCurrent)
                    persistenceState.MarkForeign(path);
                if (restoreAttempted && reportRecovery is not null)
                    residualCandidates.Add(path);
            }
        }

        var reloadFailed = false;
        var lostProject = false;
        try
        {
            var status = await _workspace.ReloadAsync(workspaceId, CancellationToken.None).ConfigureAwait(false);
            if (WorkspaceProjectLoss.FindLostProject(status, persistenceState.LoadedProjectFiles) is { } projectFile)
            {
                lostProject = true;
                _logger.LogWarning("Rollback reload for {WorkspaceId} did not load project {ProjectFile}.",
                    workspaceId, projectFile);
            }
        }
        catch (Exception ex)
        {
            reloadFailed = true;
            rollbackFailures.Add(ex);
        }

        // Observe after reload, which may take long enough for another process to change
        // the destination. Unknown or foreign bytes cannot authorize a later restore.
        foreach (var path in residualCandidates)
        {
            if (persistenceState.IsForeign(path))
                continue;
            var snapshot = persistenceState.FileSnapshots[path];
            try
            {
                WorkspacePhysicalPathGuard.EnsurePhysicalPath(path);
                var remaining = await ReadFileStateAsync(path, CancellationToken.None).ConfigureAwait(false);
                if (!remaining.SameAs(snapshot))
                {
                    if (persistenceState.GetOwnedPostStates(path).Any(remaining.SameAs))
                    {
                        ownedResiduals.Add(snapshot.Existed
                            ? FileSnapshotDto.FromExistingBytes(path, snapshot.Bytes!)
                            : new FileSnapshotDto(path, null));
                    }
                    else
                    {
                        persistenceState.MarkForeign(path);
                    }
                }
            }
            catch (Exception observationFailure)
            {
                persistenceState.MarkForeign(path);
                rollbackFailures.Add(observationFailure);
            }
        }

        reportRecovery?.Invoke(new RollbackRecovery(ownedResiduals, persistenceState.HasForeignPaths,
            persistenceState.WorkspaceApplied && (reloadFailed || lostProject)));

        if (rollbackFailures.Count == 0)
        {
            return;
        }

        rollbackFailures.Insert(0, persistenceFailure);
        throw new AggregateException(
            $"Document-set persistence failed and rollback could not fully restore workspace '{workspaceId}'.",
            rollbackFailures);
    }

    internal static bool ProjectReferenceTargetsPath(
        string? include,
        string projectDirectory,
        string targetProjectPath)
    {
        if (string.IsNullOrWhiteSpace(include))
        {
            return false;
        }

        try
        {
            var includedProjectPath = Path.GetFullPath(include, projectDirectory);
            var normalizedTargetPath = Path.GetFullPath(targetProjectPath);
            return string.Equals(includedProjectPath, normalizedTargetPath, FileSystemPath.Comparison);
        }
        catch (Exception ex) when (
            ex is ArgumentException
            or NotSupportedException
            or PathTooLongException)
        {
            // MSBuild expressions such as $(SomeRoot) cannot be resolved safely without
            // evaluating the project. Treat them as non-matches rather than deleting a
            // similarly named reference.
            return false;
        }
    }

    private sealed class DocumentSetPersistenceState(
        Dictionary<string, CsprojSemanticEquality.ProjectFileSnapshot> sdkProjectCsprojSnapshots,
        List<string> appliedFiles,
        IReadOnlyDictionary<string, CsprojSemanticEquality.ProjectFileSnapshot> allCsprojSnapshots,
        IReadOnlyDictionary<string, FileMutationSnapshot> fileSnapshots,
        IReadOnlyList<ProjectReferenceMutationRenderer.Mutation> projectFileMutations,
        IEnumerable<string> removedDocumentPaths,
        IReadOnlyList<string> loadedProjectFiles)
    {
        public IReadOnlyList<string> LoadedProjectFiles { get; } = loadedProjectFiles;
        private readonly HashSet<string> _overwritablePaths = new(removedDocumentPaths, FileSystemPath.Comparer);
        private readonly Dictionary<string, List<FileMutationSnapshot>> _ownedPostStates =
            new(FileSystemPath.Comparer);
        private readonly Dictionary<string, FileMutationSnapshot> _lastKnownStates =
            new(FileSystemPath.Comparer);
        private readonly HashSet<string> _foreignPaths = new(FileSystemPath.Comparer);

        public Dictionary<string, CsprojSemanticEquality.ProjectFileSnapshot> SdkProjectCsprojSnapshots { get; } =
            sdkProjectCsprojSnapshots;
        public List<string> AppliedFiles { get; } = appliedFiles;
        public IReadOnlyDictionary<string, CsprojSemanticEquality.ProjectFileSnapshot> AllCsprojSnapshots { get; } =
            allCsprojSnapshots;
        public IReadOnlyDictionary<string, FileMutationSnapshot> FileSnapshots { get; } = fileSnapshots;
        public IReadOnlyList<ProjectReferenceMutationRenderer.Mutation> ProjectFileMutations { get; } =
            projectFileMutations;

        public IReadOnlyList<string> GetDistinctAppliedFiles() =>
            AppliedFiles.Distinct(FileSystemPath.Comparer).ToList();

        /// <summary>Ownership ledger: every on-disk state this operation produced for a path.</summary>
        public void RecordOwnedPostState(string path, FileMutationSnapshot postState)
        {
            if (!_ownedPostStates.TryGetValue(path, out var states))
            {
                states = [];
                _ownedPostStates[path] = states;
            }

            if (!states.Any(postState.SameAs))
            {
                states.Add(postState);
            }
        }

        /// <summary>
        /// An added document may overwrite only a path this change set removes or this operation
        /// created, and only while a file is recorded there; anything else must be created.
        /// </summary>
        public bool MayOverwriteAddedDocument(string path) =>
            _overwritablePaths.Contains(path) && GetLastKnownState(path).Existed;

        public void AllowOverwrite(string path) => _overwritablePaths.Add(path);

        /// <summary>A refused create published nothing: drop the intent and never adopt what is there.</summary>
        public void DisownRefusedPath(string path)
        {
            _ownedPostStates.Remove(path);
            MarkForeign(path);
        }

        public bool WorkspaceApplied { get; set; }
        public bool HasForeignPaths => _foreignPaths.Count != 0;
        public bool IsForeign(string path) => _foreignPaths.Contains(path);

        public void MarkForeign(string path) => _foreignPaths.Add(path);

        /// <summary>The last state recorded for the path; the original snapshot until the operation touches it.</summary>
        public FileMutationSnapshot GetLastKnownState(string path) =>
            _lastKnownStates.TryGetValue(path, out var state) ? state : FileSnapshots[path];

        /// <summary>
        /// Adopts a read-back state for a path that has not been marked foreign. It joins the
        /// ledger when the operation already owns the path or the state differs from the original.
        /// </summary>
        public void RecordObservedState(string path, FileMutationSnapshot observed)
        {
            if (IsForeign(path))
            {
                return;
            }

            _lastKnownStates[path] = observed;
            if (_ownedPostStates.ContainsKey(path)
                || !FileSnapshots.TryGetValue(path, out var original)
                || !observed.SameAs(original))
            {
                RecordOwnedPostState(path, observed);
            }
        }

        public IReadOnlyList<FileMutationSnapshot> GetOwnedPostStates(string path) =>
            _ownedPostStates.TryGetValue(path, out var states) ? states : [];
    }

    internal sealed record RollbackRecovery(IReadOnlyList<FileSnapshotDto> OwnedSnapshots,
        bool ForeignPathsPreserved, bool RequiresReload);

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private sealed record FileMutationSnapshot(bool Existed, byte[]? Bytes)
    {
        public static FileMutationSnapshot Absent { get; } = new(Existed: false, Bytes: null);

        public bool SameAs(FileMutationSnapshot other) =>
            Existed == other.Existed
            && (!Existed || (Bytes ?? []).AsSpan().SequenceEqual(other.Bytes ?? []));
    }
}

internal interface IDocumentSetFileSystem
{
    bool FileExists(string path);
    void CreateDirectory(string path);
    void DeleteFile(string path);

    /// <summary>
    /// Creates <paramref name="path"/> with <paramref name="bytes"/> only if nothing is there.
    /// <paramref name="refused"/> runs before the failure propagates when no file was created.
    /// </summary>
    Task CreateNewBytesAsync(string path, byte[] bytes, Action refused, CancellationToken ct);
    Task<byte[]> ReadAllBytesAsync(string path, CancellationToken ct);
    Task<string> ReadAllTextAsync(string path, CancellationToken ct);
    Task WriteAllBytesAsync(string path, byte[] bytes, CancellationToken ct);
    Task RestoreBytesAtomicallyAsync(string path, byte[] bytes, bool expectedExists, byte[]? expectedBytes,
        Action ownershipLost, CancellationToken ct);
    Task WriteAllTextAsync(string path, string content, CancellationToken ct);
}

internal sealed class PhysicalDocumentSetFileSystem : IDocumentSetFileSystem
{
    public static PhysicalDocumentSetFileSystem Instance { get; } = new();

    private PhysicalDocumentSetFileSystem()
    {
    }

    public bool FileExists(string path) => File.Exists(path);
    public void CreateDirectory(string path) => Directory.CreateDirectory(path);
    public void DeleteFile(string path) => File.Delete(path);

    public async Task CreateNewBytesAsync(string path, byte[] bytes, Action refused, CancellationToken ct)
    {
        FileStream stream;
        try
        {
            stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 4096, FileOptions.Asynchronous);
        }
        catch
        {
            refused();
            throw;
        }

        await using (stream.ConfigureAwait(false))
        {
            await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        }
    }

    public Task<byte[]> ReadAllBytesAsync(string path, CancellationToken ct) =>
        File.ReadAllBytesAsync(path, ct);
    public Task<string> ReadAllTextAsync(string path, CancellationToken ct) =>
        File.ReadAllTextAsync(path, ct);
    public Task WriteAllBytesAsync(string path, byte[] bytes, CancellationToken ct) =>
        File.WriteAllBytesAsync(path, bytes, ct);

    public Task RestoreBytesAtomicallyAsync(string path, byte[] bytes, bool expectedExists, byte[]? expectedBytes,
        Action ownershipLost, CancellationToken ct)
    {
        FileSecurity? access = null;
        string? expectedDacl = null;
        UnixFileMode? expectedMode = null;
        try
        {
            WorkspacePhysicalPathGuard.EnsurePhysicalPath(path);
            if (expectedExists)
            {
                if (OperatingSystem.IsWindows())
                {
                    access = new FileInfo(path).GetAccessControl(AccessControlSections.Access);
                    expectedDacl = access.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
                }
                else
                {
                    expectedMode = File.GetUnixFileMode(path);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ownershipLost();
            throw;
        }

        return AtomicFileWriter.WriteGuardedReplacementAsync(path, (_, stream) =>
        {
            if (!OperatingSystem.IsWindows() && expectedMode is { } mode)
                File.SetUnixFileMode(stream.SafeFileHandle, mode);
            return stream.WriteAsync(bytes, ct).AsTask();
        }, () =>
        {
            try
            {
                if (MatchesDestination(path, expectedExists, expectedBytes, expectedDacl, expectedMode))
                    return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                ownershipLost();
                throw;
            }
            ownershipLost();
            return false;
        }, access, Task.Delay, ct);
    }

    internal static bool MatchesDestination(string path, bool expectedExists, byte[]? expectedBytes,
        string? expectedDacl, UnixFileMode? expectedMode)
    {
        WorkspacePhysicalPathGuard.EnsurePhysicalPath(path);
        try
        {
            var current = File.ReadAllBytes(path);
            if (!expectedExists || !current.AsSpan().SequenceEqual(expectedBytes))
                return false;
            if (OperatingSystem.IsWindows())
            {
                return new FileInfo(path).GetAccessControl(AccessControlSections.Access)
                    .GetSecurityDescriptorSddlForm(AccessControlSections.Access) == expectedDacl;
            }
            return File.GetUnixFileMode(path) == expectedMode;
        }
        catch (FileNotFoundException)
        {
            return !expectedExists;
        }
    }
    public Task WriteAllTextAsync(string path, string content, CancellationToken ct) =>
        File.WriteAllTextAsync(path, content, ct);
}
