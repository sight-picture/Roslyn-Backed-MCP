namespace RoslynMcp.Tests;

/// <summary>
/// Liveness backstop for tests that wait on a child process or an event: a lost signal must fail the test eventually.
/// It is never the assertion, because how long a spawn or a workspace copy takes depends on machine load.
/// </summary>
internal static class TestHangBackstop
{
    /// <summary>Value for <c>[Timeout]</c>: later than <see cref="Delay"/>, so the token cancels first and names the stuck await.</summary>
    public const int TestTimeoutMilliseconds = 360_000;

    public static readonly TimeSpan Delay = TimeSpan.FromMinutes(5);
}
