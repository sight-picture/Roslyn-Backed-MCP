using RoslynMcp.Core.Services;

namespace RoslynMcp.Tests.Helpers;

/// <summary>
/// Test-only gate that supports read dispatch and fails closed for every mutation or lifecycle
/// route. Use only where the subject under test must remain read-only.
/// </summary>
internal sealed class PassThroughWorkspaceExecutionGate : IWorkspaceExecutionGate
{
    public Task<T> RunReadAsync<T>(
        string workspaceId,
        Func<CancellationToken, Task<T>> action,
        CancellationToken ct) => action(ct);

    public Task<T> RunWriteAsync<T>(
        string workspaceId,
        Func<CancellationToken, Task<T>> action,
        CancellationToken ct,
        bool applyStalenessPolicy = true) => throw Unsupported(nameof(RunWriteAsync));

    public Task<T> RunLoadGateAsync<T>(
        Func<CancellationToken, Task<T>> action,
        CancellationToken ct) => throw Unsupported(nameof(RunLoadGateAsync));

    public void RemoveGate(string workspaceId) => throw Unsupported(nameof(RemoveGate));

    private static NotSupportedException Unsupported(string member) =>
        new($"{nameof(PassThroughWorkspaceExecutionGate)} does not support {member}.");
}

/// <summary>
/// Test-only gate that runs read and write actions immediately. Load-gate and RemoveGate still
/// fail closed so lifecycle routes cannot sneak through.
/// </summary>
internal sealed class WritePassthroughWorkspaceExecutionGate : IWorkspaceExecutionGate
{
    public int WriteCallCount { get; private set; }

    public Task<T> RunReadAsync<T>(
        string workspaceId,
        Func<CancellationToken, Task<T>> action,
        CancellationToken ct) => action(ct);

    public Task<T> RunWriteAsync<T>(
        string workspaceId,
        Func<CancellationToken, Task<T>> action,
        CancellationToken ct,
        bool applyStalenessPolicy = true)
    {
        WriteCallCount++;
        return action(ct);
    }

    public Task<T> RunLoadGateAsync<T>(
        Func<CancellationToken, Task<T>> action,
        CancellationToken ct) => throw Unsupported(nameof(RunLoadGateAsync));

    public void RemoveGate(string workspaceId) => throw Unsupported(nameof(RemoveGate));

    private static NotSupportedException Unsupported(string member) =>
        new($"{nameof(WritePassthroughWorkspaceExecutionGate)} does not support {member}.");
}
