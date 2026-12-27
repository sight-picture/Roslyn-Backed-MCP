namespace RoslynMcp.Core.Services;

/// <summary>
/// Thrown when an <c>*_apply</c> call redeems a preview token that is no longer valid
/// (workspace version bump dropped the snapshot, or the token TTL expired).
/// <c>ToolErrorHandler</c> maps this to the <c>PreviewTokenStale</c> envelope category
/// so callers re-issue the paired <c>*_preview</c> instead of treating it as a missing
/// workspace or symbol.
/// </summary>
/// <remarks>
/// Derives from <see cref="System.InvalidOperationException"/>: the failure is
/// "prerequisite no longer valid," not a lookup miss, and no production catch site
/// depends on <see cref="System.Collections.Generic.KeyNotFoundException"/> here.
/// </remarks>
public class PreviewTokenStaleException : System.InvalidOperationException
{
    /// <summary>
    /// The opaque preview token that was rejected. Carried separately from
    /// <see cref="System.Exception.Message"/> so consumers can branch without
    /// parsing the message string. Public error envelopes omit the token.
    /// </summary>
    public string PreviewToken { get; }

    public PreviewTokenStaleException(string previewToken, string message, System.Exception? inner = null)
        : base(message, inner)
    {
        PreviewToken = previewToken;
    }
}
