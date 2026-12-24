namespace RoslynMcp.Roslyn.Services;

/// <summary>
/// Checks a path against the host's configured roots for the current request and returns its
/// canonical, link-resolved form. Supplied by the host, which owns the root policy (including the
/// fail-open opt-out and the per-workspace expansion grant). A path outside the roots throws
/// <see cref="ArgumentException"/>.
/// </summary>
public delegate Task<string> SanctionedPathValidator(string workspaceId, string path, CancellationToken ct);

internal static class SanctionedPathValidatorExtensions
{
    /// <summary>
    /// For <b>read</b> inputs only: returns the canonical path, or <see langword="null"/> when the
    /// path must not be touched. A server-side configuration fault still throws. A write destination
    /// must not use this: a swallowed fault would also skip its overwrite guard. A destination probe
    /// may use it only when apply re-checks the destination without this helper.
    /// </summary>
    public static async Task<string?> TryResolveAllowedAsync(
        this SanctionedPathValidator validator, string workspaceId, string path, CancellationToken ct)
    {
        try
        {
            return await validator(workspaceId, path, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException
            or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }
}
