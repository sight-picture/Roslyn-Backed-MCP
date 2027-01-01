using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace RoslynMcp.Tests.Helpers;

/// <summary>
/// The OS handle behind a redirected process stream, whose <see cref="SafeHandle.IsClosed"/> proves
/// reclamation on every platform. <see cref="Stream.CanRead"/> does not: on Unix the streams are
/// pipe streams, which keep reporting their direction after disposal.
/// </summary>
internal static class RedirectedStreamHandle
{
    /// <summary>Call while the stream is open; a disposed pipe stream refuses to hand out its handle.</summary>
    public static SafeHandle Of(Stream stream) => stream switch
    {
        FileStream file => file.SafeFileHandle,
        PipeStream pipe => pipe.SafePipeHandle,
        _ => throw new NotSupportedException($"Unexpected redirected stream type {stream.GetType()}."),
    };
}
