namespace RoslynMcp.Tests.Helpers;

/// <summary>
/// Startup wait and teardown join for a test that holds a real call open. The test owns the call
/// until it is terminal, on every exit path, before it disposes the transport under it.
/// </summary>
internal static class HeldCall
{
    internal static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    internal static Task AwaitEntryAsync(Task entered) => entered.WaitAsync(Bound);

    /// <summary>Fails the startup wait while the real operation is held, to exercise teardown.</summary>
    internal static async Task FailAfterEntryAsync(Task entered)
    {
        await entered.WaitAsync(Bound);
        throw new TimeoutException("Injected startup timeout.");
    }

    /// <summary>Observes the call's outcome. Cancellation of the call is a normal settlement.</summary>
    internal static async ValueTask JoinAsync(Task call)
    {
        try
        {
            await call.WaitAsync(Bound);
        }
        catch (OperationCanceledException) when (call.IsCanceled)
        {
        }
    }
}
