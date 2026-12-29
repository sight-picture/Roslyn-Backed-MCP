namespace RoslynMcp.Roslyn.Services;

/// <summary>
/// The on-disk state of one path, absent or exact bytes. The one comparer behind failed-persistence
/// compensation and undo's refusal to overwrite content the apply did not leave.
/// </summary>
internal sealed record FileMutationSnapshot(bool Existed, byte[]? Bytes)
{
    public static FileMutationSnapshot Absent { get; } = new(Existed: false, Bytes: null);

    public bool SameAs(FileMutationSnapshot other) =>
        Existed == other.Existed
        && (!Existed || (Bytes ?? []).AsSpan().SequenceEqual(other.Bytes ?? []));

    /// <summary>The current state of <paramref name="path"/>, or null when it cannot be read.</summary>
    public static FileMutationSnapshot? TryRead(string path)
    {
        try
        {
            return new FileMutationSnapshot(Existed: true, File.ReadAllBytes(path));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Absent;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
