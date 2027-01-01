using RoslynMcp.Core.Models;

namespace RoslynMcp.Core.Services;

/// <summary>
/// Refusal for <c>extract_type_preview</c> when a late-bound use (reflection, <c>dynamic</c> or
/// <c>[UnsafeAccessor]</c>) may name a member the extraction moves, so preservation cannot be shown.
/// </summary>
/// <remarks>
/// Distinct from <see cref="ExtractTypeBlockingDependencyException"/>, which reports proven loss.
/// Not a public-message marker: the envelope <c>message</c> is the generic InvalidOperation fallback
/// and callers read <c>blockingDependencies</c>.
/// </remarks>
public sealed class ExtractionPreservationUnverifiedException : InvalidOperationException
{
    public ExtractionPreservationUnverifiedException(IReadOnlyList<BlockingDependencyDto> blockingDependencies)
        : base("Refusing to extract the type: late-bound member access may not survive the move.")
    {
        BlockingDependencies = blockingDependencies;
    }

    public IReadOnlyList<BlockingDependencyDto> BlockingDependencies { get; }
}
