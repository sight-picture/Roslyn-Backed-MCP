using RoslynMcp.Core.Models;

namespace RoslynMcp.Core.Services;

/// <summary>
/// Refusal error for <c>extract_type_preview</c> that carries the structured blocking-member
/// data the refusal was computed from, on top of the existing prose message.
/// </summary>
/// <remarks>
/// Derives from <see cref="InvalidOperationException"/> so the 5.x public envelope keeps
/// <c>category=InvalidOperation</c> and <c>exceptionType=ExtractTypeBlockingDependencyException</c>.
/// The throw-site prose is server-only: this type is not a public-message marker, so the
/// envelope <c>message</c> is the generic InvalidOperation fallback
/// ("The operation is not valid in the current state. Check the tool contract and retry.").
/// Callers read the per-member reasons from the structured <c>blockingDependencies</c> field
/// the error handler appends when the list is non-empty.
/// </remarks>
public sealed class ExtractTypeBlockingDependencyException : InvalidOperationException
{
    public ExtractTypeBlockingDependencyException(string message, IReadOnlyList<BlockingDependencyDto> blockingDependencies)
        : base(message)
    {
        BlockingDependencies = blockingDependencies;
    }

    public IReadOnlyList<BlockingDependencyDto> BlockingDependencies { get; }
}
