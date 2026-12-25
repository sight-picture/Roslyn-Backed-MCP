using System.Runtime.InteropServices;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// Reads the file-system change time of a file or directory: the stamp that moves when its content or
/// metadata changes and, unlike the last-write time, cannot be set back through the ordinary file
/// APIs. It is compared for equality only, so each platform keeps its native unit.
/// </summary>
internal static class FileChangeStamp
{
    /// <returns>The change time, or <see langword="null"/> when the platform or file system has none.</returns>
    internal static long? Read(string path)
    {
        try
        {
            var stamp = OperatingSystem.IsWindows() ? ReadWindows(path)
                : OperatingSystem.IsLinux() ? ReadLinux(path)
                : OperatingSystem.IsMacOS() ? ReadMacOs(path)
                : 0;
            return stamp == 0 ? null : stamp;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    private const uint FileReadAttributes = 0x80;
    private const uint OpenExisting = 3;
    // Required to open a directory.
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const int FileBasicInfoClass = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInfo
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(
        string fileName, uint desiredAccess, FileShare shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(
        Microsoft.Win32.SafeHandles.SafeFileHandle file, int fileInformationClass,
        out FileBasicInfo information, uint bufferSize);

    private static long ReadWindows(string path)
    {
        // Attribute access is not subject to the holder's share mode.
        using var handle = CreateFileW(
            ToExtendedPath(path), FileReadAttributes, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
            OpenExisting, FileFlagBackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
            return 0;

        return GetFileInformationByHandleEx(
            handle, FileBasicInfoClass, out var information, (uint)Marshal.SizeOf<FileBasicInfo>())
            ? information.ChangeTime
            : 0;
    }

    // CreateFileW stops at MAX_PATH without the extended-length prefix, which the managed file APIs
    // add on their own.
    private static string ToExtendedPath(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.Length < 260 || full.StartsWith(@"\\?\", StringComparison.Ordinal))
            return full;

        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    private const int AtCurrentDirectory = -100;
    private const uint StatxChangeTime = 0x80;
    private const int StatxSize = 256;
    private const int StatxChangeTimeOffset = 96;

    [DllImport("libc", SetLastError = true)]
    private static extern int statx(
        int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, byte[] buffer);

    private static long ReadLinux(string path)
    {
        var buffer = new byte[StatxSize];
        if (statx(AtCurrentDirectory, path, 0, StatxChangeTime, buffer) != 0 ||
            (BitConverter.ToUInt32(buffer, 0) & StatxChangeTime) == 0)
        {
            return 0;
        }

        return ToNanoseconds(
            BitConverter.ToInt64(buffer, StatxChangeTimeOffset),
            BitConverter.ToUInt32(buffer, StatxChangeTimeOffset + 8));
    }

    // struct stat with 64-bit inodes: st_ctimespec follows the access and modification times.
    private const int DarwinStatSize = 144;
    private const int DarwinChangeTimeOffset = 64;

    [DllImport("libc", SetLastError = true, EntryPoint = "stat")]
    private static extern int DarwinStat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte[] buffer);

    // The x64 symbol for the 64-bit-inode layout carries a suffix; arm64 has only that layout.
    [DllImport("libc", SetLastError = true, EntryPoint = "stat$INODE64")]
    private static extern int DarwinStatInode64([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte[] buffer);

    private static long ReadMacOs(string path)
    {
        var buffer = new byte[DarwinStatSize];
        var result = RuntimeInformation.ProcessArchitecture == Architecture.X64
            ? DarwinStatInode64(path, buffer)
            : DarwinStat(path, buffer);
        return result != 0
            ? 0
            : ToNanoseconds(
                BitConverter.ToInt64(buffer, DarwinChangeTimeOffset),
                BitConverter.ToInt64(buffer, DarwinChangeTimeOffset + 8));
    }

    private static long ToNanoseconds(long seconds, long nanoseconds) =>
        unchecked(seconds * 1_000_000_000 + nanoseconds);
}
