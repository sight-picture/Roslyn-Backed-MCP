using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Roslyn.Services;

/// <summary>
/// Writes through a same-directory temporary sibling before atomically publishing the target.
/// Cleanup failures are secret-safe warnings and never mask the primary write failure.
/// </summary>
internal static class AtomicFileWriter
{
    /// <summary>
    /// Stable category token for secret-safe temp-cleanup diagnostics.
    /// </summary>
    private const string TempCleanupCategory = "CompositeApplyTempCleanup";

    /// <summary>
    /// Atomically writes <paramref name="content"/> to <paramref name="path"/>.
    /// </summary>
    /// <param name="encoding">Existing source encoding, or null for UTF-8 without BOM.</param>
    public static async Task WriteAllTextAsync(
        string path,
        string content,
        CancellationToken ct,
        ILogger? logger = null,
        Encoding? encoding = null,
        IUnexpectedExceptionReporter? exceptionReporter = null)
        => await WriteAtomicAsync(
            path,
            (_, stream) => WriteTextAsync(stream, content, encoding, ct),
            ct,
            logger,
            exceptionReporter).ConfigureAwait(false);

    public static Task CreateAllTextAsync(
        string path,
        string content,
        CancellationToken ct,
        ILogger? logger,
        IUnexpectedExceptionReporter? exceptionReporter,
        Func<string, CancellationToken, Task>? beforePublish) =>
        CreateAtomicAsync(path, async (_, stream) =>
        {
            await WriteTextAsync(stream, content, encoding: null, ct).ConfigureAwait(false);
            if (beforePublish is not null)
                await beforePublish(path, ct).ConfigureAwait(false);
        }, ct, logger, exceptionReporter);

    private static async Task WriteTextAsync(FileStream stream, string content, Encoding? encoding, CancellationToken ct)
    {
        await using var writer = new StreamWriter(stream, encoding ?? new UTF8Encoding(false), leaveOpen: true);
        await writer.WriteAsync(content.AsMemory(), ct).ConfigureAwait(false);
    }

    public static async Task WriteAllBytesAsync(
        string path,
        byte[] content,
        CancellationToken ct,
        ILogger? logger = null,
        IUnexpectedExceptionReporter? exceptionReporter = null)
        => await WriteAtomicAsync(
            path,
            (_, stream) => stream.WriteAsync(content, ct).AsTask(),
            ct,
            logger,
            exceptionReporter).ConfigureAwait(false);

    internal static Task WriteAtomicAsync(
        string path,
        Func<string, FileStream, Task> writeTempAsync,
        CancellationToken ct,
        ILogger? logger,
        IUnexpectedExceptionReporter? exceptionReporter)
    {
        return WriteReplacementAsync(path, writeTempAsync, canReplace: null, access: null, Task.Delay, ct, logger, exceptionReporter);
    }

    internal static Task WriteGuardedReplacementAsync(
        string path,
        Func<string, FileStream, Task> writeTempAsync,
        Func<bool> canReplace,
        FileSecurity? access,
        Func<int, CancellationToken, Task> delayAsync,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(canReplace);
        return WriteReplacementAsync(path, writeTempAsync, canReplace, access, delayAsync, ct, logger: null, exceptionReporter: null);
    }

    private static Task WriteReplacementAsync(
        string path,
        Func<string, FileStream, Task> writeTempAsync,
        Func<bool>? canReplace,
        FileSecurity? access,
        Func<int, CancellationToken, Task> delayAsync,
        CancellationToken ct,
        ILogger? logger,
        IUnexpectedExceptionReporter? exceptionReporter)
    {
        ct.ThrowIfCancellationRequested();
        var (tmp, stream) = ReserveUniqueTempPath(path, access);
        return WriteReplacementAtTempPathAsync(path, tmp, stream, writeTempAsync, canReplace,
            delayAsync, ct, logger, exceptionReporter);
    }

    internal static Task CreateAtomicAsync(
        string path,
        Func<string, FileStream, Task> writeTempAsync,
        CancellationToken ct,
        ILogger? logger,
        IUnexpectedExceptionReporter? exceptionReporter)
    {
        ct.ThrowIfCancellationRequested();
        var (tmp, stream) = ReserveUniqueTempPath(path, access: null);
        return WriteAndPublishAsync(path, tmp, stream, writeTempAsync,
            () => PublishCreateAsync(tmp, path, stream, ct, logger, exceptionReporter),
            ct, logger, exceptionReporter);
    }

    private static (string Path, FileStream Stream) ReserveUniqueTempPath(string path, FileSecurity? access)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))
            ?? throw InvalidOperationErrors.Internal("The target has no containing directory.");
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var candidate = Path.Combine(directory, ".rmcp-" + Path.GetRandomFileName() + ".tmp");
            try
            {
                const FileShare share = FileShare.Read | FileShare.Delete;
                var reservation = OperatingSystem.IsWindows() && access is not null
                    ? new FileInfo(candidate).Create(FileMode.CreateNew, FileSystemRights.Write, share, 4096,
                        FileOptions.None, access)
                    : new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, share);
                return (candidate, reservation);
            }
            catch (IOException) when (File.Exists(candidate))
            {
                // The create-new operation is atomic; a collision gets another name.
            }
        }

        throw new IOException("Could not reserve a unique atomic-write temporary file.");
    }

    internal static async Task WriteAtomicAtTempPathAsync(
        string path,
        string tmp,
        FileStream stream,
        Func<string, FileStream, Task> writeTempAsync,
        Func<int, CancellationToken, Task> delayAsync,
        CancellationToken ct,
        ILogger? logger,
        IUnexpectedExceptionReporter? exceptionReporter) =>
        await WriteReplacementAtTempPathAsync(path, tmp, stream, writeTempAsync, canReplace: null,
            delayAsync, ct, logger, exceptionReporter).ConfigureAwait(false);

    private static Task WriteReplacementAtTempPathAsync(
        string path,
        string tmp,
        FileStream stream,
        Func<string, FileStream, Task> writeTempAsync,
        Func<bool>? canReplace,
        Func<int, CancellationToken, Task> delayAsync,
        CancellationToken ct,
        ILogger? logger,
        IUnexpectedExceptionReporter? exceptionReporter) =>
        WriteAndPublishAsync(path, tmp, stream, writeTempAsync,
            () => ReplaceAfterTransientReaderAsync(tmp, path, stream, canReplace, delayAsync, ct),
            ct, logger, exceptionReporter);

    private static async Task WriteAndPublishAsync(
        string path,
        string tmp,
        FileStream stream,
        Func<string, FileStream, Task> writeTempAsync,
        Func<Task> publishAsync,
        CancellationToken ct,
        ILogger? logger,
        IUnexpectedExceptionReporter? exceptionReporter)
    {
        using (stream)
        {
            try
            {
                await writeTempAsync(tmp, stream).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
                await publishAsync().ConfigureAwait(false);
            }
            catch
            {
                TryDeleteTemp(tmp, path, stream, logger, exceptionReporter);
                throw;
            }
        }
    }

    private static Task PublishCreateAsync(
        string tmp,
        string path,
        FileStream stream,
        CancellationToken ct,
        ILogger? logger,
        IUnexpectedExceptionReporter? exceptionReporter)
    {
        ct.ThrowIfCancellationRequested();
        if (!CompositeCreateDestination.IsPhysicalPath(path))
            throw new CompositeCreateConflictException();
        if (!TempHandleStillNamesPath(tmp, stream))
            throw new IOException("Atomic-write temporary file ownership changed before publication.");

        if (OperatingSystem.IsWindows())
        {
            try
            {
                File.Move(tmp, path, overwrite: false);
            }
            catch (Exception ex) when (IsWindowsCreateConflict(ex, path))
            {
                throw new CompositeCreateConflictException();
            }

            if (!TempHandleStillNamesPath(path, stream))
                throw new IOException("Atomic-write destination ownership changed after publication.");
            return Task.CompletedTask;
        }

        if (OperatingSystem.IsLinux())
        {
            // Link the held inode by descriptor. Linking the temp pathname would let a
            // concurrent rename substitute someone else's file after our ownership check.
            const int currentDirectory = -100; // AT_FDCWD
            const int followSymlink = 0x400; // AT_SYMLINK_FOLLOW
            CheckUnixCreateResult(LinkFileAt(currentDirectory, LinuxDescriptorPath(stream.SafeFileHandle),
                currentDirectory, path, followSymlink));

            // The destination is published once link succeeds. Removing the temporary name is
            // cleanup only; path-based handle verification cannot compare the two hardlink names.
            TryDeleteTemp(tmp, path, stream, logger, exceptionReporter);
            return Task.CompletedTask;
        }

        if (OperatingSystem.IsMacOS())
        {
            // The standard Unix File.Move may use a check followed by a replacing rename.
            const int currentDirectory = -2; // AT_FDCWD
            const uint exclusive = 0x4; // RENAME_EXCL
            CheckUnixCreateResult(RenameFileAtExclusive(currentDirectory, tmp, currentDirectory, path, exclusive));
            if (!TempHandleStillNamesPath(path, stream))
                throw new IOException("Atomic-write destination ownership changed after publication.");
            return Task.CompletedTask;
        }

        throw new IOException("Atomic new-file publication is unavailable on this platform.");
    }

    private static void CheckUnixCreateResult(int result)
    {
        if (result == 0)
            return;
        const int entryExists = 17; // EEXIST on Linux and macOS.
        if (Marshal.GetLastPInvokeError() == entryExists)
            throw new CompositeCreateConflictException();
        throw new IOException("The filesystem could not atomically publish a new file.");
    }

    private static bool IsWindowsCreateConflict(Exception exception, string path) =>
        exception is IOException { HResult: unchecked((int)0x80070050) or unchecked((int)0x800700B7) } ||
        exception is IOException or UnauthorizedAccessException && CompositeCreateDestination.EntryExists(path);

    private static async Task ReplaceAfterTransientReaderAsync(
        string tmp,
        string path,
        FileStream stream,
        Func<bool>? canReplace,
        Func<int, CancellationToken, Task> delayAsync,
        CancellationToken ct)
    {
        const int maxAttempts = 10;
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            // The check detects a temp name replaced while the callback ran or a reader held
            // the destination. An uncooperative process can still rename between this check
            // and the path-based move; the post-move check makes that conflict observable.
            if (!TempHandleStillNamesPath(tmp, stream))
                throw new IOException("Atomic-write temporary file ownership changed before replacement.");
            if (canReplace is not null && !canReplace())
                throw new IOException("Atomic-write destination changed before replacement.");
            try
            {
                File.Move(tmp, path, overwrite: true);
                if (!TempHandleStillNamesPath(path, stream))
                    throw new IOException("Atomic-write destination ownership changed after replacement.");
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts &&
                                       IsRetryableWindowsReplacementFailure(ex))
            {
                await delayAsync(Math.Min(25 << (attempt - 1), 400), ct).ConfigureAwait(false);
            }
        }
    }

    private static bool IsRetryableWindowsReplacementFailure(Exception exception)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (exception is IOException io && IsSharingViolation(io)) return true;
        // On Windows, File.Move(overwrite: true) reports access denied for a held
        // destination even when the reader shares writes and deletes. The retry is
        // bounded; a real ACL denial still surfaces after the last attempt.
        return exception is UnauthorizedAccessException { HResult: unchecked((int)0x80070005) };
    }

    internal static bool IsSharingViolation(IOException exception) =>
        exception.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021);

    private static bool TempHandleStillNamesPath(string path, FileStream stream)
    {
        if (stream.SafeFileHandle.IsClosed || stream.SafeFileHandle.IsInvalid) return false;
        try
        {
            // A rename or replacement changes the held handle's current name. A symlink at
            // the reserved name is never owned, even if it resolves to identical bytes.
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0) return false;
            var heldPath = GetHandlePath(stream.SafeFileHandle);
            using var named = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            return GetHandlePath(named.SafeFileHandle).Equals(heldPath, FileSystemPath.Comparison);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static string GetHandlePath(SafeFileHandle handle)
    {
        if (OperatingSystem.IsLinux())
        {
            return Path.GetFullPath(new FileInfo(LinuxDescriptorPath(handle)).LinkTarget
                ?? throw new IOException("Could not resolve atomic-write handle."));
        }

        if (OperatingSystem.IsWindows())
        {
            var buffer = new StringBuilder(32768);
            var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
            if (length == 0 || length >= buffer.Capacity)
                throw new IOException("Could not resolve atomic-write handle.");
            return NormalizeWindowsHandlePath(buffer.ToString());
        }

        if (OperatingSystem.IsMacOS())
        {
            const int fGetPath = 50;
            var buffer = new byte[1024];
            if (FcntlGetPath(handle.DangerousGetHandle().ToInt32(), fGetPath, buffer) != 0)
                throw new IOException("Could not resolve atomic-write handle.");
            var end = Array.IndexOf(buffer, (byte)0);
            return Path.GetFullPath(Encoding.UTF8.GetString(buffer, 0, end < 0 ? buffer.Length : end));
        }

        throw new NotSupportedException("Atomic-write handle identity is unavailable on this platform.");
    }

    private static string LinuxDescriptorPath(SafeFileHandle handle) =>
        "/proc/self/fd/" + handle.DangerousGetHandle().ToInt32();

    internal static string NormalizeWindowsHandlePath(string value)
    {
        if (value.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return @"\\" + value[8..];
        return value.StartsWith(@"\\?\", StringComparison.Ordinal) ? value[4..] : value;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode,
        SetLastError = true, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path,
        uint length, uint flags);

    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true, ExactSpelling = true)]
    private static extern int FcntlGetPath(int fd, int command, byte[] path);

    [DllImport("libc", EntryPoint = "linkat", SetLastError = true, ExactSpelling = true)]
    private static extern int LinkFileAt(
        int existingDirectory,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string existingPath,
        int newDirectory,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string newPath,
        int flags);

    [DllImport("libc", EntryPoint = "renameatx_np", SetLastError = true, ExactSpelling = true)]
    private static extern int RenameFileAtExclusive(
        int existingDirectory,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string existingPath,
        int newDirectory,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string newPath,
        uint flags);

    private static void TryDeleteTemp(
        string tmp,
        string path,
        FileStream stream,
        ILogger? logger,
        IUnexpectedExceptionReporter? exceptionReporter)
    {
        try
        {
            if (!TempHandleStillNamesPath(tmp, stream))
                throw new IOException("Atomic-write temporary file ownership changed before cleanup.");
            // File.Delete is a no-op when the name is absent; File.Exists misses dangling links.
            File.Delete(tmp);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cleanup diagnostics preserve the outcome of publication. Report a stray temp
            // after a failed write or a successful Unix hard-link publication.
            // The caught exception and the absolute temp/target paths are deliberately NOT logged
            // (atomic-file-cleanup-error-detail-redaction): only the stable cleanup category, the
            // target's file name, and the shared secret-safe projection reach the sinks.
            if (logger is not null)
            {
                var diagnostic = UnexpectedExceptionReporting.Report(
                    exceptionReporter,
                    ex,
                    UnexpectedExceptionCategory.CompositeApply).Server;
                logger.LogWarning(
                    "{CleanupCategory}: temporary artifact cleanup for {TargetFile} was incomplete; an artifact may remain on disk. correlationId={CorrelationId} exceptionTypes={ExceptionTypes} stackFrameCount={StackFrameCount}",
                    TempCleanupCategory,
                    Path.GetFileName(path),
                    diagnostic.CorrelationId,
                    string.Join(" -> ", diagnostic.ExceptionTypes),
                    diagnostic.StackFrameCount);
            }
        }
    }
}